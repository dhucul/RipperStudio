using Iced.Intel;
using RipperStudio.Core.Pe;
using RipperStudio.Core.Ripping;

namespace RipperStudio.Core.Tests;

public sealed class ExportAndProjectTests
{
    [Fact]
    public void EmptyRipCannotBeExported()
    {
        using var image = SyntheticPe.Create([0xC3], declaredRawSize: 1);
        var empty = EmptyRip(SyntheticPe.ImageBase + 0x1000);

        Assert.Throws<InvalidOperationException>(() => ByteExporter.RawBytes(empty));
        Assert.Throws<InvalidOperationException>(() =>
            new AsmExporter(image.Pe, ImportTable.Empty).Export(empty, "test.exe"));
    }

    [Fact]
    public void ExtendedAsciiByteIsPreservedInAssembly()
    {
        using var image = SyntheticPe.Create([0xE9, 0], declaredRawSize: 2);
        var reference = new DataReference(
            image.Pe, SyntheticPe.ImageBase + 0x1000, DataRefKind.String, false);

        string asm = reference.ToAsm("text");

        Assert.Contains("0E9h", asm);
        Assert.DoesNotContain("03Fh", asm);
    }

    [Fact]
    public void IncompleteFixedWidthDataAndUnterminatedStringsFail()
    {
        var bytes = Enumerable.Repeat((byte)'A', 0x20).ToArray();
        using var image = SyntheticPe.Create(bytes, virtualSize: (uint)bytes.Length);
        var dword = new DataReference(
            image.Pe, SyntheticPe.ImageBase + 0x101F, DataRefKind.Dword, false);
        var text = new DataReference(
            image.Pe, SyntheticPe.ImageBase + 0x1000, DataRefKind.String, false);

        Assert.Throws<InvalidDataException>(() => dword.ToAsm());
        Assert.Throws<InvalidDataException>(() => text.ToAsm());
    }

    [Fact]
    public void CArrayAlwaysUsesAKeywordSafePrefix()
    {
        using var image = SyntheticPe.Create([0xC3], declaredRawSize: 1);
        var result = new RipEngine(image.Pe, ImportTable.Empty).Trace(new RipRequest
        {
            StartVa = SyntheticPe.ImageBase + 0x1000,
            Identifier = "int",
        });

        string c = ByteExporter.CArray(result, "test.exe");

        Assert.Contains("unsigned char rip_int[", c);
    }

    [Theory]
    [InlineData("eax", "_eax")]
    [InlineData("public", "_public")]
    [InlineData("123go", "_123go")]
    [InlineData("my func!", "my_func_")]
    public void MasmIdentifiersAreSanitized(string input, string expected) =>
        Assert.Equal(expected, RipEngine.MasmIdentifier(input));

    [Theory]
    [InlineData("eax")]
    [InlineData("bad name")]
    [InlineData("123go")]
    [InlineData("")]
    public void InvalidRepointIdentifiersAreRejected(string input) =>
        Assert.False(RipEngine.IsValidMasmIdentifier(input));

    [Fact]
    public void ProjectValidationRejectsMalformedState()
    {
        RipProject Valid() => new()
        {
            SourcePath = "target.exe",
            Start = "401000",
            Identifier = "Keygen",
        };

        var unsupported = Valid();
        unsupported.Version = RipProjectStore.CurrentVersion + 1;
        Assert.Throws<InvalidDataException>(() => RipProjectStore.Validate(unsupported));

        var nullCollection = Valid();
        nullCollection.Endpoints = null!;
        Assert.Throws<InvalidDataException>(() => RipProjectStore.Validate(nullCollection));

        var duplicate = Valid();
        duplicate.Endpoints = ["401000", "0x401000"];
        Assert.Throws<InvalidDataException>(() => RipProjectStore.Validate(duplicate));

        var malformed = Valid();
        malformed.Start = "not-hex";
        Assert.Throws<InvalidDataException>(() => RipProjectStore.Validate(malformed));

        var invalidRename = Valid();
        invalidRename.Renames = [new SymbolRename { Va = "401000", Name = "bad name" }];
        Assert.Throws<InvalidDataException>(() => RipProjectStore.Validate(invalidRename));
    }

    [Fact]
    public void ByteSpanCanExceedInt32()
    {
        using var image = SyntheticPe.Create([0xC3], declaredRawSize: 1);
        var first = DecodeAt(image.Pe, 0x1000);
        var last = DecodeAt(image.Pe, (ulong)int.MaxValue + 0x2000);
        var result = new RipResult
        {
            Request = new RipRequest { StartVa = first.Va },
            Instructions = [first, last],
            Symbols = new Dictionary<ulong, RipSymbol>(),
            DataReferences = [],
            CallSites = [],
            Warnings = [],
        };

        Assert.True(result.ByteSpan > int.MaxValue);
    }

    private static RippedInstruction DecodeAt(PeFile pe, ulong ip)
    {
        var decoder = Decoder.Create(32, new ByteArrayCodeReader([0xC3]));
        decoder.IP = ip;
        decoder.Decode(out Instruction instruction);
        return new RippedInstruction(pe, instruction);
    }

    private static RipResult EmptyRip(ulong start) => new()
    {
        Request = new RipRequest { StartVa = start },
        Instructions = [],
        Symbols = new Dictionary<ulong, RipSymbol>(),
        DataReferences = [],
        CallSites = [],
        Warnings = [],
    };
}
