using Iced.Intel;
using RipperStudio.Core.Pe;
using RipperStudio.Core.Ripping;

namespace RipperStudio.Core.Tests;

public sealed class PeAndTraceTests
{
    [Fact]
    public void VirtualSectionTailIsNotTreatedAsFileBacked()
    {
        using var image = SyntheticPe.Create(new byte[0x40], virtualSize: 0x100, declaredRawSize: 0x20);

        Assert.Equal(0x21F, image.Pe.RvaToOffset(0x101F));
        Assert.Equal(-1, image.Pe.RvaToOffset(0x1020));
        Assert.False(image.Pe.IsMappedVa(SyntheticPe.ImageBase + 0x1020));
        Assert.Single(image.Pe.ReadBytesAtVa(SyntheticPe.ImageBase + 0x101F, 4));
    }

    [Fact]
    public void TruncatedSectionTableIsRejectedAsPeError()
    {
        string path = SyntheticPe.WriteInvalidSectionTable();
        try
        {
            Assert.Throws<PeException>(() => PeFile.Load(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void SectionRawDataPastFileEndIsRejected()
    {
        string path = SyntheticPe.WriteRawSectionPastEnd();
        try
        {
            Assert.Throws<PeException>(() => PeFile.Load(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void TruncatedOptionalHeaderIsRejected()
    {
        string path = SyntheticPe.WriteTruncatedOptionalHeader();
        try
        {
            Assert.Throws<PeException>(() => PeFile.Load(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void SectionRangeNearUIntMaxDoesNotWrap()
    {
        using var image = SyntheticPe.Create(
            [0xC3], virtualSize: 0x40, declaredRawSize: 1, sectionRva: 0xFFFF_FFF0);

        Assert.NotNull(image.Pe.FindSectionByRva(0xFFFF_FFF0));
        Assert.NotNull(image.Pe.FindSectionByRva(0xFFFF_FFFF));
        Assert.Null(image.Pe.FindSectionByRva(0x10));
    }

    [Fact]
    public void ImportDescriptorsAreBoundedByDirectorySize()
    {
        var raw = new byte[0x80];
        WriteU32(raw, 0x00, 0x1040); // OriginalFirstThunk
        WriteU32(raw, 0x0C, 0x1030); // DLL name
        WriteU32(raw, 0x10, 0x1050); // FirstThunk
        "x.dll\0"u8.CopyTo(raw.AsSpan(0x30));
        WriteU32(raw, 0x40, 0x1060);
        "Foo\0"u8.CopyTo(raw.AsSpan(0x62)); // two-byte hint precedes name
        using var image = SyntheticPe.Create(
            raw, declaredRawSize: 0x80, importDirectoryRva: 0x1000, importDirectorySize: 19);

        Assert.Empty(ImportTable.Parse(image.Pe).Functions);
    }

    [Fact]
    public void DuplicateEndpointsDoNotCrashTrace()
    {
        using var image = SyntheticPe.Create([0xC3, 0, 0, 0], declaredRawSize: 4);
        var request = new RipRequest { StartVa = SyntheticPe.ImageBase + 0x1000 };
        request.Endpoints.Add(new Endpoint(SyntheticPe.ImageBase + 0x1100, "first"));
        request.Endpoints.Add(new Endpoint(SyntheticPe.ImageBase + 0x1100, "second"));

        var result = new RipEngine(image.Pe, ImportTable.Empty).Trace(request);

        Assert.Single(result.Instructions);
    }

    [Fact]
    public void FollowedCallMeansTargetWasActuallyDecoded()
    {
        var code = new byte[0x20];
        code[0] = 0xE8; // call RVA 0x1010
        code[1] = 0x0B;
        code[5] = 0xC3;
        code[0x10] = 0xC3;
        using var image = SyntheticPe.Create(code);
        var request = new RipRequest
        {
            StartVa = SyntheticPe.ImageBase + 0x1000,
            MaxInstructions = 1,
            CallMode = CallFollowMode.Recursive,
        };

        var result = new RipEngine(image.Pe, ImportTable.Empty).Trace(request);

        var call = Assert.Single(result.CallSites);
        Assert.True(call.IsInternal);
        Assert.False(call.Followed);
    }

    [Fact]
    public void VirtualZeroFilledDataGetsALabelWithoutReadingUnrelatedFileBytes()
    {
        var code = new byte[0x20];
        code[0] = 0xA1; // mov eax,[00401020h]
        code[1] = 0x20;
        code[2] = 0x10;
        code[3] = 0x40;
        code[5] = 0xC3;
        using var image = SyntheticPe.Create(code, virtualSize: 0x100, declaredRawSize: 0x20);

        var result = new RipEngine(image.Pe, ImportTable.Empty).Trace(new RipRequest
        {
            StartVa = SyntheticPe.ImageBase + 0x1000,
        });

        DataReference data = Assert.Single(result.DataReferences);
        Assert.Equal(SyntheticPe.ImageBase + 0x1020, data.Va);
        Assert.Contains("dd 000000000h", data.ToAsm());
        Assert.Contains(data.Label, new AsmExporter(image.Pe, ImportTable.Empty).Export(result, "test.exe"));
    }

    [Fact]
    public void FarBranchDoesNotProduceAPhantomVaZeroStub()
    {
        // EA 78563412 3412 = jmp far 1234h:12345678h. Iced classifies it as an unconditional
        // branch, but Op0Kind is FarBranch32, so NearBranchTarget yields 0 rather than a target.
        // Following it blindly used to queue VA 0 and emit an unresolvable "extern loc_0:proc".
        byte[] code = [0xEA, 0x78, 0x56, 0x34, 0x12, 0x34, 0x12];
        using var image = SyntheticPe.Create(code, declaredRawSize: (uint)code.Length);

        var result = new RipEngine(image.Pe, ImportTable.Empty).Trace(new RipRequest
        {
            StartVa = SyntheticPe.ImageBase + 0x1000,
        });

        var insn = Assert.Single(result.Instructions);
        Assert.Equal(FlowControl.UnconditionalBranch, insn.Instruction.FlowControl);
        Assert.Equal(OpKind.FarBranch32, insn.Instruction.Op0Kind);

        Assert.False(result.Symbols.ContainsKey(0));
        Assert.DoesNotContain(result.Symbols.Values, s => s.Kind == SymbolKind.ExternBranch);
        Assert.DoesNotContain(result.Warnings, w => w.Contains("0x0:"));
    }

    [Fact]
    public void FarCallStillFallsThroughToTheNextInstruction()
    {
        // 9A ... = call far ptr16:32. Unfollowable, but it returns, so the trace must continue.
        byte[] code = [0x9A, 0x78, 0x56, 0x34, 0x12, 0x34, 0x12, 0xC3];
        using var image = SyntheticPe.Create(code, declaredRawSize: (uint)code.Length);

        var result = new RipEngine(image.Pe, ImportTable.Empty).Trace(new RipRequest
        {
            StartVa = SyntheticPe.ImageBase + 0x1000,
        });

        Assert.Equal(2, result.InstructionCount);
        Assert.False(result.Symbols.ContainsKey(0));
    }

    [Fact]
    public void UnterminatedImportNameTableIsCapped()
    {
        // An INT with no NUL terminator used to be walked one pointer at a time to end-of-file,
        // materialising an ImportedFunction per slot. Here ~82k slots are reachable; the parser
        // must stop at its 65536 cap instead of enumerating the rest of the image into memory.
        var raw = new byte[0x50000];
        raw.AsSpan(0x40).Fill(0xFF);        // INT + trailing bytes: never zero, so never terminated
        WriteU32(raw, 0x00, 0x1040);        // OriginalFirstThunk
        WriteU32(raw, 0x0C, 0x1030);        // DLL name
        WriteU32(raw, 0x10, 0x1040);        // FirstThunk
        "x.dll\0"u8.CopyTo(raw.AsSpan(0x30));
        using var image = SyntheticPe.Create(
            raw, virtualSize: 0x50000, declaredRawSize: 0x50000,
            importDirectoryRva: 0x1000, importDirectorySize: 20);

        Assert.Equal(65536, ImportTable.Parse(image.Pe).Count);
    }

    [Fact]
    public void DisposedPeRejectsFurtherReads()
    {
        var image = SyntheticPe.Create([0xC3], declaredRawSize: 1);
        image.Pe.Dispose();

        Assert.Throws<ObjectDisposedException>(() => image.Pe.ReadBytes(0, 1));
        image.Dispose();
    }

    private static void WriteU32(byte[] bytes, int offset, uint value)
    {
        bytes[offset] = (byte)value;
        bytes[offset + 1] = (byte)(value >> 8);
        bytes[offset + 2] = (byte)(value >> 16);
        bytes[offset + 3] = (byte)(value >> 24);
    }
}
