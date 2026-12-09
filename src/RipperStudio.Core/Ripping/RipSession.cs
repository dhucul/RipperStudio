using RipperStudio.Core.Pe;

namespace RipperStudio.Core.Ripping;

/// <summary>
/// Top-level entry point: load a target, report on it, run rips, export asm.
/// One instance per loaded file — the WPF UI and the smoke tool both drive this.
/// </summary>
public sealed class RipSession : IDisposable
{
    public PeFile Pe { get; }
    public ImportTable Imports { get; }
    public string SourcePath { get; }

    private readonly RipEngine _engine;

    private RipSession(string path, PeFile pe, ImportTable imports)
    {
        SourcePath = path;
        Pe = pe;
        Imports = imports;
        _engine = new RipEngine(pe, imports);
    }

    public static RipSession Load(string path) => Load(path, default);

    public static RipSession Load(string path, CancellationToken token)
    {
        var pe = PeFile.Load(path, token);
        try
        {
            var imports = ImportTable.Parse(pe, token);
            return new RipSession(path, pe, imports);
        }
        catch
        {
            pe.Dispose();
            throw;
        }
    }

    public int SectionCount => Pe.NumberOfSections;
    public int ImportCount => Imports.Count;
    public bool Is64Bit => Pe.Is64Bit;
    public bool IsDll => Pe.IsDll;
    public string ArchName => Pe.ArchName;
    public string KindName => $"{ArchName} {(IsDll ? "DLL" : "EXE")}";
    public ulong EntryPointVa => Pe.RvaToVa(Pe.AddressOfEntryPoint);

    /// <summary>True if the file has an entry point (DLLs may legitimately have none).</summary>
    public bool HasEntryPoint => Pe.AddressOfEntryPoint != 0;

    /// <summary>The status banner the original Ripper Studio printed (hex counts) + the image kind.</summary>
    public string LoadReport() =>
        $"Reading {SectionCount:X2}h sections from file.\n" +
        $"Found {ImportCount:X}h imported functions.\n" +
        $"Image is a {KindName} ({(Is64Bit ? "PE32+" : "PE32")}).";

    public RipResult Trace(RipRequest request, System.Threading.CancellationToken token = default) =>
        _engine.Trace(request, token);

    public string ExportAsm(RipResult rip) => new AsmExporter(Pe, Imports).Export(rip, SourcePath);

    /// <summary>Assemble the generated .asm with MASM to verify the rip reassembles.</summary>
    public ReassemblyResult CheckReassembly(RipResult rip, string? assemblerOverride = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        string asm = ExportAsm(rip);
        token.ThrowIfCancellationRequested();
        return Reassembler.Check(asm, Is64Bit, assemblerOverride, token: token);
    }

    /// <summary>The ripped instruction bytes, concatenated in VA order (for a .bin dump).</summary>
    public byte[] ExportBytes(RipResult rip) => ByteExporter.RawBytes(rip);

    /// <summary>The ripped bytes as a C unsigned-char array.</summary>
    public string ExportCArray(RipResult rip) => ByteExporter.CArray(rip, SourcePath);

    /// <summary>Re-encode every ripped instruction and verify it reproduces the original bytes.</summary>
    public RoundTripResult VerifyRoundTrip(RipResult rip, CancellationToken token = default) =>
        RoundTripVerifier.Verify(rip, Pe.Bitness, token);

    public void Dispose() => Pe.Dispose();
}
