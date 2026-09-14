using System.Buffers.Binary;
using Iced.Intel;
using RipperStudio.Core.Pe;
using RipperStudio.Core.Ripping;

namespace RipperStudio.Core.Tests;

public sealed class LogicRegressionTests
{
    private const ulong Start = SyntheticPe.ImageBase + 0x1000;
    private static RipResult Trace(SyntheticPe image, RipRequest? request = null) =>
        new RipEngine(image.Pe, ImportTable.Parse(image.Pe)).Trace(request ?? new() { StartVa = Start });
    private static string Export(SyntheticPe image, RipResult rip) =>
        new AsmExporter(image.Pe, ImportTable.Parse(image.Pe)).Export(rip, "fixture.exe");

    [Fact]
    public void SourcePatchDoesNotChangeCapturedCodeDataOrHeaders()
    {
        using var image = SyntheticPe.Create([0xC3, 1, 2, 3, 4], declaredRawSize: 5);
        var rip = Trace(image);
        byte[] original = image.Pe.ReadBytes(0, image.Pe.Length);
        byte[] changed = (byte[])original.Clone();
        changed[0x200] = 0x90;
        changed[0x201] = 0xFF;
        changed[0x98 + 28] = 0xFF;
        File.WriteAllBytes(image.SourcePath, changed);
        Assert.Equal(original, image.Pe.ReadBytes(0, image.Pe.Length));
        Assert.Equal(new byte[] { 0xC3 }, ByteExporter.RawBytes(rip));
        Assert.True(RoundTripVerifier.Verify(rip, 32).AllIdentical);
        File.Delete(image.SourcePath);
        Assert.Equal(original, image.Pe.ReadBytes(0, image.Pe.Length));
    }

    [Fact]
    public void DecoderCannotBorrowBytesFromAnotherFileRegion()
    {
        using var image = SyntheticPe.Create([0xB8, 0x11, 0x22, 0x33, 0x44], declaredRawSize: 1);
        var rip = Trace(image);
        Assert.Empty(rip.Instructions);
        Assert.Contains(rip.Warnings, w => w.Contains("Could not decode"));
    }

    [Theory]
    [InlineData(true, 0xAA64)]
    [InlineData(true, 0x14C)]
    [InlineData(false, 0x8664)]
    [InlineData(false, 0)]
    public void UnsupportedOrMismatchedMachinesAreRejected(bool x64, int machine) =>
        Assert.Throws<PeException>(() => SyntheticPe.Create([0xC3], declaredRawSize: 1, x64: x64, machine: (ushort)machine));

    [Fact]
    public void CallerCannotMutateAnEarlierTraceRequest()
    {
        using var image = SyntheticPe.Create([0xC3], declaredRawSize: 1);
        var request = new RipRequest { StartVa = Start, Identifier = "Original" };
        request.Endpoints.Add(new(Start + 0x20));
        request.FollowedCallSites.Add(Start + 1);
        request.SymbolRenames[Start + 0x20] = "Other";
        var rip = Trace(image, request);
        request.StartVa += 8;
        request.Identifier = "Changed";
        request.Endpoints.Clear();
        request.FollowedCallSites.Clear();
        request.SymbolRenames.Clear();
        Assert.Equal(Start, rip.StartVa);
        Assert.Equal("Original", rip.Request.Identifier);
        Assert.Single(rip.Request.Endpoints);
        Assert.Contains(Start + 1, rip.Request.FollowedCallSites);
        Assert.Equal("Other", rip.Request.SymbolRenames[Start + 0x20]);
        Assert.Equal(0, ByteExporter.EntryOffset(rip));
        Assert.Contains("public Original", Export(image, rip));
    }

    [Theory]
    [InlineData("endpoint")]
    [InlineData("cap")]
    [InlineData("stop-after")]
    public void TruncatedSequentialPathEmitsAnExplicitExternalExit(string boundary)
    {
        using var image = SyntheticPe.Create([0x90, 0xC3], declaredRawSize: 2);
        var request = new RipRequest { StartVa = Start };
        if (boundary == "endpoint") request.Endpoints.Add(new(Start + 1, "ContinueHere"));
        if (boundary == "cap") request.MaxInstructions = 1;
        if (boundary == "stop-after") request.StopAfter.Add(Start);
        var rip = Trace(image, request);
        Assert.Single(rip.Instructions);
        var exit = rip.Symbols[Start + 1];
        Assert.Contains($"externdef {exit.Name}:proc", Export(image, rip));
        Assert.Contains($"jmp {exit.Name}", Export(image, rip));
        Assert.Contains(rip.Warnings, w => w.Contains("Fall-through"));
    }

    [Fact]
    public void OverlappingPathsDoNotFallIntoTheOtherInstructionStream()
    {
        using var image = SyntheticPe.Create([0x74, 1, 0xB8, 0x40, 0x40, 0x40, 0x40, 0xC3], declaredRawSize: 8);
        var rip = Trace(image);
        string asm = Export(image, rip);
        string next = rip.Symbols[Start + 7].Name;
        int mov = asm.IndexOf("mov eax,40404040h", StringComparison.Ordinal);
        int jump = asm.IndexOf($"jmp {next}", mov, StringComparison.Ordinal);
        int increment = asm.IndexOf("inc eax", mov, StringComparison.Ordinal);
        Assert.True(mov >= 0 && jump > mov && jump < increment, asm);
        Assert.Contains(next + ":", asm);
        Assert.Equal(7, rip.InstructionCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EveryDirectCallHasALabelEvenWhenNotFollowed(bool external)
    {
        byte[] code = external ? [0xE8, 0xFB, 0xEF, 0x0F, 0, 0xC3] : [0xE8, 0, 0, 0, 0, 0xC3];
        using var image = SyntheticPe.Create(code, declaredRawSize: 6);
        var rip = Trace(image, new() { StartVa = Start, CallMode = CallFollowMode.NonRecursive });
        ulong target = external ? 0x500000 : Start + 5;
        var symbol = rip.Symbols[target];
        Assert.Equal(external ? SymbolKind.UnfollowedCall : SymbolKind.Sub, symbol.Kind);
        Assert.Contains("call " + symbol.Name, Export(image, rip));
    }

    [Fact]
    public void XbeginFollowsSuccessAndAbortPaths()
    {
        using var image = SyntheticPe.Create([0xC7, 0xF8, 2, 0, 0, 0, 0x90, 0xC3, 0xC3], declaredRawSize: 9);
        var rip = Trace(image);
        Assert.Equal(new ulong[] { Start, Start + 6, Start + 7, Start + 8 }, rip.Instructions.Select(i => i.Va));
        Assert.Contains(Start + 8, rip.Symbols.Keys);
        Assert.Contains("xbegin " + rip.Symbols[Start + 8].Name, Export(image, rip));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnresolvedJumpsAndTransactionAbortsAreReported(bool abort)
    {
        byte[] code = abort ? [0xC6, 0xF8, 1] : [0xFF, 0xE0];
        using var image = SyntheticPe.Create(code, declaredRawSize: (uint)code.Length);
        var rip = Trace(image);
        Assert.Single(rip.Instructions);
        Assert.NotEmpty(rip.Warnings);
    }

    [Fact]
    public void XendPreservesSequentialExecution()
    {
        using var image = SyntheticPe.Create([0x0F, 0x01, 0xD5, 0xC3], declaredRawSize: 4);
        Assert.Equal(2, Trace(image).InstructionCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ImportLoadsAndCallsRetainPointerIndirection(bool x64)
    {
        byte[] raw = new byte[0x100];
        byte[] code = x64 ? [0x48, 0x8B, 5, 0x69, 0, 0, 0, 0xFF, 0xD0, 0xC3]
            : [0xA1, 0x70, 0x10, 0x40, 0, 0xFF, 0xD0, 0xC3];
        code.CopyTo(raw, 0);
        W(raw, 0x20, 0x1060); W(raw, 0x2C, 0x1050); W(raw, 0x30, 0x1070);
        "x.dll\0"u8.CopyTo(raw.AsSpan(0x50));
        W(raw, 0x60, 0x1080); W(raw, 0x70, 0x1080);
        "Foo\0"u8.CopyTo(raw.AsSpan(0x82));
        using var image = SyntheticPe.Create(raw, declaredRawSize: 0x100, importDirectoryRva: 0x1020, importDirectorySize: 40, x64: x64);
        string asm = Export(image, Trace(image));
        Assert.Contains("externdef Foo:proc", asm);
        Assert.Contains($"iat_401070 {(x64 ? "dq" : "dd")} offset Foo", asm);
        Assert.Contains($"mov {(x64 ? "rax,qword" : "eax,dword")} ptr [iat_401070]", asm);
        Assert.DoesNotContain("ptr [Foo]", asm);
    }

    [Fact]
    public void OverlappingDataLabelsKeepTheirOriginalByteDistance()
    {
        byte[] raw = new byte[0x80];
        new byte[] { 0xA3, 0x40, 0x10, 0x40, 0, 0x88, 0x1D, 0x41, 0x10, 0x40, 0, 0xC3 }.CopyTo(raw, 0);
        new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }.CopyTo(raw, 0x40);
        using var image = SyntheticPe.Create(raw, declaredRawSize: 0x80);
        string asm = Export(image, Trace(image)).Replace("\r", "");
        Assert.Contains("dword_401040 label byte\n    db 001h\ndword_401041 label byte\n    db 002h,003h,004h,005h", asm);
        Assert.DoesNotContain("dd 004030201h", asm);
    }

    [Fact]
    public void WideAccessGetsEnoughStorageAndSmallerOverridesAreRejected()
    {
        byte[] raw = new byte[0x80];
        new byte[] { 0xDD, 5, 0x40, 0x10, 0x40, 0, 0xC3 }.CopyTo(raw, 0);
        new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }.CopyTo(raw, 0x40);
        using var image = SyntheticPe.Create(raw, declaredRawSize: 0x80);
        var rip = Trace(image);
        var data = Assert.Single(rip.DataReferences);
        Assert.Equal(8, data.MinimumByteCount);
        Assert.Equal(DataRefKind.Qword, data.Kind);
        Assert.Contains("dq 00807060504030201h", Export(image, rip));
        data.Kind = DataRefKind.Dword;
        Assert.Throws<InvalidDataException>(() => Export(image, rip));
    }

    [Fact]
    public void RendererConfigurationsAndReclassificationRemainIndependent()
    {
        byte[] raw = new byte[0x80];
        new byte[] { 0xA1, 0x40, 0x10, 0x40, 0, 0xC3 }.CopyTo(raw, 0);
        "Hello\0"u8.CopyTo(raw.AsSpan(0x40));
        using var image = SyntheticPe.Create(raw, declaredRawSize: 0x80);
        var rip = Trace(image);
        var previous = new DisasmRenderer(rip);
        Assert.Contains("aHello", previous.FormatText(rip.Instructions[0]));
        rip.DataReferences[0].Kind = DataRefKind.Dword;
        var current = new DisasmRenderer(rip);
        _ = Export(image, rip);
        Assert.Contains("dword_401040", current.FormatText(rip.Instructions[0]));
        Assert.Contains("aHello", previous.FormatText(rip.Instructions[0]));
    }

    private static void W(byte[] bytes, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset), value);
}
