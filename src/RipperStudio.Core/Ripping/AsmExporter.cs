using System.Text;
using Iced.Intel;
using RipperStudio.Core.Pe;

namespace RipperStudio.Core.Ripping;

/// <summary>
/// Turns a <see cref="RipResult"/> into a MASM listing: external declarations for
/// endpoints/imports, a .data block with the classified data references, and the
/// ripped code with every target symbolicated. This is the "Save to .asm" step —
/// the CAPITALISED, machine-generated half of the keygen described in the tutorial.
/// </summary>
public sealed class AsmExporter
{
    private readonly PeFile _pe;
    private readonly ImportTable _imports;

    public AsmExporter(PeFile pe, ImportTable imports)
    {
        _pe = pe;
        _imports = imports;
    }

    public string Export(RipResult rip, string sourcePath)
    {
        if (rip.InstructionCount == 0)
            throw new InvalidOperationException("Cannot export an empty rip.");

        // Snapshot the user-mutable classifications up front. The export can run on a background
        // thread (the reassembly check) while the UI thread reclassifies a reference; without a
        // snapshot the labels built here and the definitions written later read Kind at different
        // instants, emitting e.g. a string-derived label "aFormat" on a "dd 0…h" directive.
        var kinds = new Dictionary<ulong, DataRefKind>(rip.DataReferences.Count);
        foreach (var d in rip.DataReferences) kinds[d.Va] = d.Kind;

        var dataLabels = RipFormatter.BuildDataLabels(rip, kinds);
        var slots = RipFormatter.AllocateImportSlots(rip, dataLabels);
        var names = RipFormatter.CombineNames(rip, dataLabels, slots);
        var formatter = RipFormatter.Create(names, signedImmediates: true);
        var sb = new StringBuilder();

        WriteHeader(sb, rip, sourcePath);
        WriteLinkerDirectives(sb, rip);
        WriteIncludeLibs(sb, rip);
        WriteExterns(sb, rip);
        WriteData(sb, rip, dataLabels, kinds, slots);
        WriteCode(sb, rip, formatter, kinds, names);

        sb.AppendLine();
        // 32-bit ml also records the entry in the COFF obj via `end <label>` (idiomatic, and
        // a belt-and-suspenders alongside the .drectve directive). ml64 forbids an operand on
        // END (error A2008), so a 64-bit rip keeps a bare END and relies on the .drectve
        // section above to carry the entry point.
        sb.AppendLine(_pe.Is64Bit ? "end" : $"end {EntryName(rip)}");
        return sb.ToString();
    }

    /// <summary>The (sanitised) label of the ripped entry; matches the emitted <c>public</c> line.</summary>
    private static string EntryName(RipResult rip) =>
        rip.Symbols.TryGetValue(rip.StartVa, out var startSym) ? startSym.Name : rip.Request.Identifier;

    /// <summary>The /subsystem the linker should target, taken from the source image
    /// (Windows GUI vs console), defaulting to console for anything unusual.</summary>
    private string SubsystemName() => _pe.Subsystem == 2 ? "windows" : "console";

    /// <summary>
    /// Emit a <c>.drectve</c> section carrying <c>-entry</c> and <c>-subsystem</c> — the same
    /// mechanism the C compiler uses for <c>#pragma comment(linker, …)</c>. The linker reads
    /// these as if passed on its command line, so the object self-links to an EXE with no flags.
    /// This is the only way to set the entry point for a 64-bit rip (ml64's END takes no
    /// operand); without it a plain <c>ml64 file.asm</c> fails with LINK error LNK1561.
    /// </summary>
    private void WriteLinkerDirectives(StringBuilder sb, RipResult rip)
    {
        sb.AppendLine("; ---- linker directives: make the object self-link to a standalone EXE ----");
        sb.AppendLine("drectve segment info alias(\".drectve\") read");
        sb.AppendLine($"    byte \"-entry:{EntryName(rip)} \"");
        sb.AppendLine($"    byte \"-subsystem:{SubsystemName()} \"");
        sb.AppendLine("drectve ends");
        sb.AppendLine();
    }

    private static string CommentText(string text) =>
        new(text.Select(c => c is >= ' ' and <= '~' ? c : ' ').ToArray());

    private void WriteHeader(StringBuilder sb, RipResult rip, string sourcePath)
    {
        string kind = $"{_pe.ArchName} {(_pe.IsDll ? "DLL" : "EXE")} ({(_pe.Is64Bit ? "PE32+" : "PE32")})";
        sb.AppendLine(";==============================================================================");
        sb.AppendLine("; Ripped by RipperStudioModern");
        sb.AppendLine($"; Source     : {CommentText(sourcePath)}");
        sb.AppendLine($"; Entry      : 0x{rip.StartVa:X}  ({CommentText(rip.Request.Identifier)})");
        sb.AppendLine($"; Image      : {kind}, ImageBase 0x{_pe.ImageBase:X}");
        sb.AppendLine($"; Ripped     : {rip.InstructionCount} instructions, {rip.DataReferences.Count} data refs");
        sb.AppendLine("; Note       : endpoints/imports below are stubs -- repoint them at your own");
        sb.AppendLine(";              code (e.g. the original sprintf -> wsprintfA) before assembling.");
        sb.AppendLine("; Assembly success checks syntax, not runtime equivalence. Review unresolved");
        sb.AppendLine("; indirect transfers, pointer data and relocation dependencies before use.");
        foreach (string warning in rip.Warnings) sb.AppendLine("; Trace warning: " + CommentText(warning));
        sb.AppendLine(";==============================================================================");
        sb.AppendLine();

        // The object embeds its entry point and subsystem (the .drectve section below), so it
        // links to a standalone EXE with no /entry or /subsystem flags needed.
        if (_pe.Is64Bit)
        {
            sb.AppendLine("; 64-bit rip: assemble with ml64 (flat model, no .model line).");
            sb.AppendLine("; Build to a standalone EXE (entry + subsystem are embedded, see .drectve below):");
            sb.AppendLine(";     ml64 <file>.asm                       ; assembles AND links to <file>.exe");
            sb.AppendLine(";     (reassembly check only: ml64 /c <file>.asm)");
        }
        else
        {
            // .686p + .xmm so ripped SSE/SSE2 code (xorps, movdqa, …) assembles;
            // plain .386 rejects it with MASM error A2085.
            sb.AppendLine("; Build to a standalone EXE (entry + subsystem are embedded, see .drectve below):");
            sb.AppendLine(";     ml <file>.asm                         ; assembles AND links to <file>.exe");
            sb.AppendLine(";     (reassembly check only: ml /c /coff <file>.asm)");
        }
        sb.AppendLine("; Provide or repoint the externdef stubs below before linking, or they link as");
        sb.AppendLine("; unresolved externals; referenced imports are matched to import libraries via");
        sb.AppendLine("; the includelib lines below (edit them if a DLL has no same-named .lib).");
        sb.AppendLine();

        if (!_pe.Is64Bit)
        {
            sb.AppendLine(".686p");
            sb.AppendLine(".xmm");
            sb.AppendLine(".model flat, stdcall");
            sb.AppendLine("option casemap:none");
            sb.AppendLine();
        }
    }

    private void WriteIncludeLibs(StringBuilder sb, RipResult rip)
    {
        if (_imports.Count == 0) return;

        // Names the rip references that an import library can satisfy: genuine IAT imports,
        // plus any endpoint / unfollowed-call / out-of-rip-branch stub the user repointed onto
        // a real import name (tutorial step 7: sub_467AB4 -> wsprintfA). Both would otherwise
        // link as unresolved externals.
        var sources = new Dictionary<string, ImportedFunction>(StringComparer.OrdinalIgnoreCase);
        void Use(string label, ImportedFunction function)
        {
            if (sources.TryGetValue(label, out var other) &&
                (!string.Equals(other.Dll, function.Dll, StringComparison.OrdinalIgnoreCase) ||
                 !string.Equals(other.Name, function.Name, StringComparison.Ordinal)))
                throw new InvalidDataException($"External {label} has multiple import identities " +
                    $"({other.Dll}!{other.Name}, {function.Dll}!{function.Name}). Explicit bindings are required.");
            sources[label] = function;
        }

        var repoints = new HashSet<string>(StringComparer.Ordinal);
        foreach (var symbol in rip.Symbols.Values)
        {
            if (symbol.Kind == SymbolKind.Import)
            {
                Use(symbol.Name, _imports.ByIatVa[symbol.Va]);
            }
            else if (symbol.Kind is SymbolKind.Endpoint or SymbolKind.UnfollowedCall or SymbolKind.ExternBranch)
            {
                if (rip.Request.SymbolRenames.ContainsKey(symbol.Va)) repoints.Add(symbol.Name);
            }
        }
        foreach (var function in _imports.Functions)
            if (repoints.Contains(function.Symbol)) Use(function.Symbol, function);

        var libs = sources.Values
            .Select(f => LibName(f.Dll))
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(l => l, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (libs.Count == 0) return;

        sb.AppendLine("; ---- import libraries (link resolves the imports below against these) ----");
        foreach (var lib in libs)
            sb.AppendLine($"includelib {lib}");
        sb.AppendLine();
    }

    /// <summary>The import library backing a DLL via the SDK naming convention, e.g.
    /// "USER32.dll" -> "user32.lib". Null for an unknown/blank module name.</summary>
    private static string? LibName(string dll)
    {
        if (string.IsNullOrWhiteSpace(dll) || dll == "?") return null;
        string baseName = dll.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? dll[..^4] : dll;
        if (baseName.Length == 0) return null;
        if (!char.IsAsciiLetterOrDigit(baseName[0]) ||
            baseName.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_')))
            throw new InvalidDataException("Import module requires an explicit library mapping.");
        return baseName.ToLowerInvariant() + ".lib";
    }

    private void WriteExterns(StringBuilder sb, RipResult rip)
    {
        var endpoints = rip.Symbols.Values.Where(s => s.Kind == SymbolKind.Endpoint)
                                          .OrderBy(s => s.Va).ToList();
        var unfollowed = rip.Symbols.Values.Where(s => s.Kind == SymbolKind.UnfollowedCall)
                                           .OrderBy(s => s.Va).ToList();
        var externBranches = rip.Symbols.Values.Where(s => s.Kind == SymbolKind.ExternBranch)
                                               .OrderBy(s => s.Va).ToList();
        var imports = rip.Symbols.Values.Where(s => s.Kind == SymbolKind.Import)
                                        .OrderBy(s => s.Name).ToList();

        // A repointed stub can share a name with a real import (or another stub); externdef
        // is idempotent but emit each name once for a clean listing.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Section(string header, IEnumerable<RipSymbol> syms, Func<RipSymbol, string> comment)
        {
            var items = syms.Where(s => seen.Add(s.Name)).ToList();
            if (items.Count == 0) return;
            sb.AppendLine(header);
            foreach (var s in items)
                sb.AppendLine($"externdef {s.Name}:proc{comment(s)}");
            sb.AppendLine();
        }

        Section("; ---- endpoints (trace boundaries) -- repoint these ----",
            endpoints, e => $"          ; endpoint @ 0x{e.Va:X}");
        Section("; ---- internal calls not followed (provide these, or re-rip recursively) ----",
            unfollowed, u => $"          ; call target @ 0x{u.Va:X}");
        Section("; ---- branch targets outside the rip (raise the cap / add endpoints to resolve) ----",
            externBranches, b => $"          ; jump target @ 0x{b.Va:X}");
        Section("; ---- imported functions referenced by the rip ----",
            imports, _ => "");
    }

    private void WriteData(
        StringBuilder sb, RipResult rip,
        IReadOnlyDictionary<ulong, string> labels,
        IReadOnlyDictionary<ulong, DataRefKind> kinds, IReadOnlyDictionary<ulong, string> slots)
    {
        if (rip.DataReferences.Count == 0 && slots.Count == 0) return;
        sb.AppendLine(".data");
        foreach (var (va, label) in slots)
            sb.AppendLine($"{label} {(_pe.Is64Bit ? "dq" : "dd")} offset {rip.Symbols[va].Name}");
        DataLayout.Write(sb, rip, labels, kinds);
        sb.AppendLine();
    }

    private void WriteCode(StringBuilder sb, RipResult rip, MasmFormatter formatter,
        IReadOnlyDictionary<ulong, DataRefKind> kinds, IReadOnlyDictionary<ulong, string> names)
    {
        var used = new HashSet<string>(names.Values, StringComparer.OrdinalIgnoreCase);
        used.UnionWith(rip.Symbols.Values.Select(s => s.Name));
        sb.AppendLine(".code");
        // 32-bit flat model assumes fs/gs to ERROR, so fs:/gs: overrides (TEB/PEB access)
        // need this (MASM A2108). ml64 handles the x64 overrides natively and rejects the
        // directive ("assume fs" -> A2008), so emit it only for 32-bit.
        if (!_pe.Is64Bit)
            sb.AppendLine("assume fs:nothing, gs:nothing");
        // Export the entry as a public label the keygen can CALL. It is a plain label
        // (the code below is emitted in control-flow order, the entry first) rather than
        // wrapped in a proc: a code label inside a proc is scope-local and cannot be made
        // PUBLIC (MASM error A2203), and the entry need not be the proc's first line anyway.
        // Use the start symbol's (sanitised) name so `public` matches the emitted label
        // (and the `end <label>` / `/entry:` the header points at).
        string entryName = EntryName(rip);
        sb.AppendLine($"public {entryName}");
        sb.AppendLine();

        var stringComments = RipFormatter.BuildStringComments(rip, kinds);
        var output = new StringOutput();
        var ordered = rip.InstructionsInFlowOrder();
        for (int i = 0; i < ordered.Count; i++)
        {
            var insn = ordered[i];
            if (rip.Symbols.TryGetValue(insn.Va, out var sym) &&
                sym.Kind is SymbolKind.Start or SymbolKind.Loc or SymbolKind.Sub)
            {
                sb.AppendLine();
                sb.AppendLine($"{sym.Name}:");
            }

            string text = RipFormatter.FormatInstruction(formatter, insn, rip, output);
            string line = $"        {text,-32} ; {insn.Va:X8}  {insn.HexBytes}";
            if (stringComments.TryGetValue(insn.Va, out var note)) line += "  " + note;
            var instruction = insn.Instruction;
            if (instruction.IsLoop || instruction.IsLoopcc || instruction.IsJcxShort)
            {
                string resume = $"resume_{insn.Va:X}";
                while (!used.Add(resume)) resume += "_";
                formatter.FormatMnemonic(instruction, output);
                sb.AppendLine($"        {output.ToStringAndReset()} @F ; {insn.Va:X8}  {insn.HexBytes}");
                sb.AppendLine($"        jmp short {resume}");
                sb.AppendLine($"@@:     jmp {rip.Symbols[instruction.NearBranchTarget].Name}");
                sb.AppendLine($"{resume}:");
            }
            else sb.AppendLine(line);
            if (InstructionFlow.HasFallThrough(insn.Instruction) &&
                (i + 1 == ordered.Count || ordered[i + 1].Va != insn.Instruction.NextIP))
            {
                ulong next = insn.Instruction.NextIP;
                if (!rip.Symbols.TryGetValue(next, out var successor))
                    throw new InvalidOperationException($"Missing fall-through symbol at 0x{next:X}.");
                sb.AppendLine($"        jmp {successor.Name} ; preserve fall-through to 0x{next:X}");
            }
        }
    }
}
