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

    public AsmExporter(PeFile pe) => _pe = pe;

    public string Export(RipResult rip, string sourcePath)
    {
        var dataLabels = RipFormatter.BuildDataLabels(rip);
        var names = RipFormatter.BuildNameMap(rip);
        var formatter = RipFormatter.Create(names, signedImmediates: true);
        var sb = new StringBuilder();

        WriteHeader(sb, rip, sourcePath);
        WriteExterns(sb, rip);
        WriteData(sb, rip, dataLabels);
        WriteCode(sb, rip, formatter);

        sb.AppendLine();
        sb.AppendLine("end");
        return sb.ToString();
    }

    private void WriteHeader(StringBuilder sb, RipResult rip, string sourcePath)
    {
        string kind = $"{_pe.ArchName} {(_pe.IsDll ? "DLL" : "EXE")} ({(_pe.Is64Bit ? "PE32+" : "PE32")})";
        sb.AppendLine(";==============================================================================");
        sb.AppendLine("; Ripped by RipperStudioModern");
        sb.AppendLine($"; Source     : {sourcePath}");
        sb.AppendLine($"; Entry      : 0x{rip.StartVa:X}  ({rip.Request.Identifier})");
        sb.AppendLine($"; Image      : {kind}, ImageBase 0x{_pe.ImageBase:X}");
        sb.AppendLine($"; Ripped     : {rip.InstructionCount} instructions, {rip.DataReferences.Count} data refs");
        sb.AppendLine("; Note       : endpoints/imports below are stubs -- repoint them at your own");
        sb.AppendLine(";              code (e.g. the original sprintf -> wsprintfA) before assembling.");
        sb.AppendLine(";==============================================================================");
        sb.AppendLine();

        if (_pe.Is64Bit)
        {
            sb.AppendLine("; 64-bit rip: assemble with ml64 (no .model line).");
        }
        else
        {
            // .686p + .xmm so ripped SSE/SSE2 code (xorps, movdqa, …) assembles;
            // plain .386 rejects it with MASM error A2085.
            sb.AppendLine(".686p");
            sb.AppendLine(".xmm");
            sb.AppendLine(".model flat, stdcall");
            sb.AppendLine("option casemap:none");
        }
        sb.AppendLine();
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

    private void WriteData(StringBuilder sb, RipResult rip, IReadOnlyDictionary<ulong, string> labels)
    {
        if (rip.DataReferences.Count == 0) return;
        sb.AppendLine(".data");
        const int maxRefs = 8; // a hot datum can be referenced hundreds of times; cap the
                               // comment so the line stays under MASM's 512-char limit (A2039).
        foreach (var d in rip.DataReferences)
        {
            var refs = d.ReferencedFrom;
            string from = string.Join(", ", refs.Take(maxRefs).Select(v => $"0x{v:X}"));
            if (refs.Count > maxRefs) from += $", +{refs.Count - maxRefs} more";
            string label = labels.TryGetValue(d.Va, out var l) ? l : d.Label;
            sb.AppendLine($"{d.ToAsm(label)}   ; ref'd from {from}");
        }
        sb.AppendLine();
    }

    private void WriteCode(StringBuilder sb, RipResult rip, MasmFormatter formatter)
    {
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
        // Use the start symbol's (sanitised) name so `public` matches the emitted label.
        string entryName = rip.Symbols.TryGetValue(rip.StartVa, out var startSym)
            ? startSym.Name : rip.Request.Identifier;
        sb.AppendLine($"public {entryName}");
        sb.AppendLine();

        var stringComments = RipFormatter.BuildStringComments(rip);
        var output = new StringOutput();
        foreach (var insn in rip.InstructionsInFlowOrder())
        {
            if (rip.Symbols.TryGetValue(insn.Va, out var sym) &&
                sym.Kind is SymbolKind.Start or SymbolKind.Loc or SymbolKind.Sub)
            {
                sb.AppendLine();
                sb.AppendLine($"{sym.Name}:");
            }

            string text = RipFormatter.FormatInstruction(formatter, insn, rip, output);
            string line = $"        {text,-32} ; {insn.Va:X8}  {insn.HexBytes}";
            if (stringComments.TryGetValue(insn.Va, out var note)) line += "  " + note;
            sb.AppendLine(line);
        }
    }
}
