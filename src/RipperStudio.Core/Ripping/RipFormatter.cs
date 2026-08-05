using System.Text;
using Iced.Intel;

namespace RipperStudio.Core.Ripping;

/// <summary>
/// One line of the disassembly view (a label or an instruction). Instruction-line <see cref="Text"/>
/// is formatted lazily on first access and cached — so a huge rip only materialises the strings for
/// the lines actually scrolled into view; the rest stay just cheap metadata (Va / TargetVa / kind).
/// </summary>
public sealed class DisasmLine
{
    private readonly DisasmRenderer? _renderer;
    private readonly RippedInstruction? _instr;
    private string? _text;

    private DisasmLine(ulong va, string text, SymbolKind kind)
    {
        Va = va;
        _text = text;
        IsLabel = true;
        LabelKind = kind;
    }

    private DisasmLine(ulong va, ulong? targetVa, DisasmRenderer renderer, RippedInstruction instr)
    {
        Va = va;
        TargetVa = targetVa;
        _renderer = renderer;
        _instr = instr;
    }

    public ulong Va { get; }
    public bool IsLabel { get; }
    public SymbolKind? LabelKind { get; }

    /// <summary>For a direct jmp/jcc/call, the branch target VA (lets the UI follow it); else null.</summary>
    public ulong? TargetVa { get; }

    /// <summary>Display text — formatted on first read and cached (instruction lines only).</summary>
    public string Text => _text ??= _renderer!.FormatLine(_instr!);

    internal static DisasmLine ForLabel(ulong va, string name, SymbolKind kind) => new(va, name + ":", kind);
    internal static DisasmLine ForInstruction(ulong va, ulong? targetVa, DisasmRenderer r, RippedInstruction insn)
        => new(va, targetVa, r, insn);
}

/// <summary>
/// Shared Iced/MASM formatting used by both the live disassembly view and the
/// .asm export, so symbol substitution stays identical between them.
/// </summary>
public static class RipFormatter
{
    /// <summary>Build the VA → label map from symbols plus classified data refs.</summary>
    /// <param name="kinds">Optional VA → kind snapshot; see <see cref="BuildDataLabels"/>.</param>
    public static Dictionary<ulong, string> BuildNameMap(
        RipResult rip, IReadOnlyDictionary<ulong, DataRefKind>? kinds = null)
    {
        var names = new Dictionary<ulong, string>();
        foreach (var (va, sym) in rip.Symbols) names[va] = sym.Name;
        foreach (var (va, label) in BuildDataLabels(rip, kinds)) names[va] = label;
        return names;
    }

    /// <summary>
    /// Assign each data reference a unique label. Auto labels (e.g. "aStr" for two
    /// different short strings) can collide; collisions get a "_VA" suffix so the
    /// disassembly and the .data definitions never disagree or define a dup label.
    /// </summary>
    /// <param name="kinds">Optional VA → kind snapshot. The live view passes null and reads each
    /// reference's current <see cref="DataReference.Kind"/>; a background export passes a snapshot
    /// so a concurrent reclassification on the UI thread can't desync labels from definitions.</param>
    public static Dictionary<ulong, string> BuildDataLabels(
        RipResult rip, IReadOnlyDictionary<ulong, DataRefKind>? kinds = null)
    {
        var result = new Dictionary<ulong, string>();
        // MASM is case-INSENSITIVE for symbols (ml64 has no `option casemap:none`), so the
        // dedup must be too: otherwise "aType" and "atype" both pass as distinct here yet
        // collide in the assembler (A2005). Seed it with the reserved words (register names
        // etc.) so an auto-label that happens to be one — e.g. the string "%x" -> "ax" — also
        // gets a _VA suffix instead of clashing with the AX register (A2008/A2031).
        var used = new HashSet<string>(MasmReserved.Words, StringComparer.OrdinalIgnoreCase);
        foreach (var s in rip.Symbols.Values) used.Add(s.Name);
        foreach (var d in rip.DataReferences.OrderBy(x => x.Va))
        {
            string baseLabel = RipEngine.MasmIdentifier(
                kinds is not null && kinds.TryGetValue(d.Va, out var k) ? d.LabelFor(k) : d.Label);
            string label = baseLabel;
            for (int suffix = 0; !used.Add(label); suffix++)
                label = $"{baseLabel}_{d.Va:X}_{suffix}";
            result[d.Va] = label;
        }
        return result;
    }

    public static MasmFormatter Create(IReadOnlyDictionary<ulong, string> names, bool signedImmediates = false)
    {
        var f = new MasmFormatter(new RipSymbolResolver(names));
        f.Options.SpaceAfterOperandSeparator = false;
        f.Options.ShowSymbolAddress = false;
        f.Options.UppercaseHex = true;
        // Render immediates as signed for the .asm export. MASM treats an instruction's imm32
        // slot as signed, so a high-bit-set constant printed unsigned overflows it: e.g.
        // `imul eax,ecx,85EBCA77h` is A2070, and a sign-extended `cmp rcx,0FFFFFFFF80000000h`
        // is A2084. The signed forms (`-7A143589h`, `-80000000h`) encode identically and
        // assemble. Left off for the live view, where unsigned hash constants read better.
        f.Options.SignedImmediateOperands = signedImmediates;
        // Always show the operand size (byte/word/dword/qword ptr). A data ref carries a
        // declared type from its .data line (dd/dq/db); without an explicit size override
        // MASM infers the operand size from that type and rejects, e.g., a byte access of a
        // dword-declared label ("cmp [dword_X],cl" -> A2022 operands must be the same size).
        f.Options.MemorySizeOptions = MemorySizeOptions.Always;
        // Don't print the "short"/"near" branch hint. A "je short loc" whose target is an
        // out-of-rip external stub can't take an 8-bit displacement (MASM A2004); dropping
        // the size lets MASM pick a valid encoding. We only need it to assemble, not match
        // the original byte length.
        f.Options.ShowBranchSize = false;
        return f;
    }

    /// <summary>The target VA of a direct jmp/jcc/call, or null for indirect/non-branch flow.</summary>
    internal static ulong? DirectBranchTarget(in Instruction instr) =>
        instr.FlowControl is FlowControl.Call or FlowControl.ConditionalBranch or FlowControl.UnconditionalBranch
            && instr.Op0Kind is OpKind.NearBranch16 or OpKind.NearBranch32 or OpKind.NearBranch64
            ? instr.NearBranchTarget
            : null;

    /// <summary>
    /// Format one instruction, caching the text on the instruction. Indirect
    /// call/jmp through an import IAT slot is rewritten from
    /// <c>call qword ptr [Name]</c> to a direct <c>call Name</c> so it reassembles
    /// cleanly against the <c>externdef Name:proc</c> stubs.
    /// </summary>
    public static string FormatInstruction(
        MasmFormatter formatter, RippedInstruction insn, RipResult rip, StringOutput output)
    {
        string text;
        if (TryGetImportThunk(insn.Instruction, rip, out string name, out bool isJmp))
            text = $"{(isJmp ? "jmp" : "call")} {name}";
        else
        {
            formatter.Format(insn.Instruction, output);
            text = output.ToStringAndReset();
        }
        insn.Text = text;
        return text;
    }

    /// <summary>True if the instruction is an indirect call/jmp through an import slot.</summary>
    private static bool TryGetImportThunk(in Instruction instr, RipResult rip, out string name, out bool isJmp)
    {
        name = "";
        isJmp = false;
        if (instr.Mnemonic != Mnemonic.Call && instr.Mnemonic != Mnemonic.Jmp) return false;
        if (instr.FlowControl != FlowControl.IndirectCall && instr.FlowControl != FlowControl.IndirectBranch)
            return false;
        if (instr.OpCount != 1 || instr.Op0Kind != OpKind.Memory) return false;

        ulong addr;
        if (instr.IsIPRelativeMemoryOperand)
            addr = instr.IPRelativeMemoryAddress;
        else if (instr.MemoryBase == Register.None && instr.MemoryIndex == Register.None)
            addr = instr.MemoryDisplacement64;
        else
            return false;

        if (rip.Symbols.TryGetValue(addr, out var sym) && sym.Kind == SymbolKind.Import)
        {
            name = sym.Name;
            isJmp = instr.Mnemonic == Mnemonic.Jmp;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Map each instruction VA to the literal text of the string(s) it points at, so a
    /// referencing instruction can carry the content inline -- like IDA's <c>; "Hello"</c>.
    /// Shared by the live view and the .asm export so both annotate identically. The
    /// operand already shows the (sanitised, truncated) data label; this restores the
    /// full, readable string next to the instruction that loads it.
    /// </summary>
    public static Dictionary<ulong, string> BuildStringComments(RipResult rip)
    {
        var map = new Dictionary<ulong, string>();
        foreach (var d in rip.DataReferences)
        {
            string note = d.Kind switch
            {
                DataRefKind.String => StringComment(d.PreviewString(81), ""),
                DataRefKind.WideString => StringComment(d.PreviewWideString(81), "L"),
                _ => "",
            };
            if (note.Length == 0) continue;
            foreach (var va in d.ReferencedFrom)
                map[va] = map.TryGetValue(va, out var prev) ? $"{prev}, {note}" : note;
        }
        return map;
    }

    /// <summary>One-line, ASCII-safe rendering of a string's content for a comment (prefix "L" for wide).</summary>
    private static string StringComment(string raw, string prefix)
    {
        const int max = 80;
        if (raw.Length == 0) return "";
        bool truncated = raw.Length > max;
        if (truncated) raw = raw[..max];

        var sb = new StringBuilder(raw.Length + 6);
        sb.Append(prefix);
        sb.Append('"');
        foreach (char c in raw)
        {
            switch (c)
            {
                case '\r': break;
                case '\n': sb.Append("\\n"); break;
                case '\t': sb.Append("\\t"); break;
                default: sb.Append(c < 0x20 || c > 0x7E ? '.' : c); break;
            }
        }
        if (truncated) sb.Append("...");
        sb.Append('"');
        return sb.ToString();
    }
}

/// <summary>
/// Per-trace context that renders disassembly lines lazily. Build it once from a
/// <see cref="RipResult"/>; <see cref="BuildLines"/> returns one <see cref="DisasmLine"/> per
/// instruction (plus a label line at named targets) WITHOUT formatting any text up front —
/// each instruction line formats itself on first access. The setup cost is O(symbols+datarefs),
/// not O(instructions), so it's cheap even for a million-instruction rip. Single-threaded use
/// (the WPF UI thread): the shared formatter/output are not thread-safe.
/// </summary>
public sealed class DisasmRenderer
{
    private readonly RipResult _rip;
    private readonly MasmFormatter _formatter;
    private readonly StringOutput _output = new();
    private readonly Dictionary<ulong, string> _stringComments;

    public DisasmRenderer(RipResult rip)
    {
        _rip = rip;
        _formatter = RipFormatter.Create(RipFormatter.BuildNameMap(rip));
        _stringComments = RipFormatter.BuildStringComments(rip);
    }

    /// <summary>One line per instruction (preceded by a label line at named targets); text unformatted.</summary>
    public List<DisasmLine> BuildLines()
    {
        var lines = new List<DisasmLine>(_rip.InstructionCount + 64);
        foreach (var insn in _rip.InstructionsInFlowOrder())
        {
            if (_rip.Symbols.TryGetValue(insn.Va, out var sym) &&
                sym.Kind is SymbolKind.Start or SymbolKind.Loc or SymbolKind.Sub)
            {
                lines.Add(DisasmLine.ForLabel(insn.Va, sym.Name, sym.Kind));
            }
            lines.Add(DisasmLine.ForInstruction(insn.Va, RipFormatter.DirectBranchTarget(insn.Instruction), this, insn));
        }
        return lines;
    }

    /// <summary>Full instruction line: "VA  hex  text [; comment]". Called on demand per line.</summary>
    public string FormatLine(RippedInstruction insn)
    {
        string text = FormatText(insn);
        string line = $"{insn.Va:X8}  {insn.HexBytes,-20}  {text}";
        if (_stringComments.TryGetValue(insn.Va, out var note)) line += $"   ; {note}";
        return line;
    }

    /// <summary>Just the mnemonic+operands of one instruction (for the file-view "referenced from").</summary>
    public string FormatText(RippedInstruction insn) => RipFormatter.FormatInstruction(_formatter, insn, _rip, _output);
}

/// <summary>
/// MASM reserved identifiers that an auto-generated data label must not collide with —
/// chiefly register names. A label that equals a register (e.g. the string "%x" sanitises
/// to "ax") is rejected by the assembler: as a data definition it's a syntax error (A2008),
/// and inside a memory operand it's read as the register (A2031). Seeding the label dedup
/// with these forces a _VA suffix instead. Matched case-insensitively.
/// </summary>
internal static class MasmReserved
{
    private static readonly HashSet<string> WordSet = BuildWords();
    public static IReadOnlyCollection<string> Words => WordSet;
    public static bool IsReserved(string value) => WordSet.Contains(value);

    private static HashSet<string> BuildWords()
    {
        var w = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            // 8/16-bit GPRs and segment/flags/ip names
            "al","cl","dl","bl","ah","ch","dh","bh","spl","bpl","sil","dil",
            "ax","cx","dx","bx","sp","bp","si","di",
            "es","cs","ss","ds","fs","gs",
            "ip","eip","rip","flags","eflags","rflags","st",
            // MASM declarations, operators, and control words
            "alias","align","assume","at","byte","code","comm","common","const",
            "data","db","dd","df","dosseg","dq","dt","dup","dw","dword","else",
            "elseif","end","endif","endm","endp","ends","equ","even","externdef",
            "far","for","forc","if","ifdef","ifndef","include","includelib","label",
            "local","macro","model","near","nothing","offset","option","org","proc",
            "proto","ptr","public","purge","qword","record","repeat","segment",
            "sizeof","stdcall","struc","struct","textequ","this","typedef","union",
            "until","while","word",
        };
        foreach (string mnemonic in Enum.GetNames<Mnemonic>()) w.Add(mnemonic);
        // 32/64-bit GPRs
        foreach (var r in new[] { "ax","cx","dx","bx","sp","bp","si","di" })
        {
            w.Add("e" + r);
            w.Add("r" + r);
        }
        // r8..r15 and their b/w/d sub-registers
        for (int i = 8; i <= 15; i++)
        {
            w.Add($"r{i}");
            w.Add($"r{i}b"); w.Add($"r{i}w"); w.Add($"r{i}d");
        }
        // x87 / SIMD / mask / control / debug registers
        for (int i = 0; i < 8; i++) { w.Add($"st{i}"); w.Add($"mm{i}"); w.Add($"k{i}"); }
        for (int i = 0; i < 32; i++) { w.Add($"xmm{i}"); w.Add($"ymm{i}"); w.Add($"zmm{i}"); }
        for (int i = 0; i < 16; i++) { w.Add($"cr{i}"); w.Add($"dr{i}"); }
        return w;
    }
}
