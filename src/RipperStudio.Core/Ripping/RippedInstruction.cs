using Iced.Intel;
using RipperStudio.Core.Pe;

namespace RipperStudio.Core.Ripping;

/// <summary>One decoded instruction captured by the trace, in image order.</summary>
public sealed class RippedInstruction
{
    private readonly PeFile _pe;

    public RippedInstruction(PeFile pe, Instruction instruction)
    {
        _pe = pe;
        Instruction = instruction;
    }

    public Instruction Instruction { get; }
    public ulong Va => Instruction.IP;
    public int Length => Instruction.Length;

    /// <summary>The instruction's raw bytes, read on demand from the (immutable) image so a
    /// large no-cap rip doesn't keep one small array allocated per instruction.</summary>
    public byte[] Bytes => _pe.ReadBytesAtVa(Va, Length);

    /// <summary>Formatted mnemonic+operands, filled in by the exporter after symbols are known.</summary>
    public string Text { get; set; } = "";

    public string HexBytes => Convert.ToHexString(Bytes);
}

/// <summary>What a label at a given VA represents.</summary>
public enum SymbolKind
{
    Start, Loc, Sub, Import, Endpoint, Data, UnfollowedCall,
    /// <summary>A jump/branch target that fell outside the ripped set (beyond the
    /// instruction cap or an unmapped path) — emitted as an external label stub.</summary>
    ExternBranch,
}

/// <summary>A named address used to symbolicate the disassembly.</summary>
public sealed record RipSymbol(ulong Va, string Name, SymbolKind Kind);
