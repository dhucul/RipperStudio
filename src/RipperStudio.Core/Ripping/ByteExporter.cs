using System.Text;

namespace RipperStudio.Core.Ripping;

/// <summary>
/// Dumps the ripped code as raw bytes — a C <c>unsigned char[]</c> or a flat <c>.bin</c> —
/// for embedding / shellcode use. The bytes are the decoded instructions concatenated in
/// VA order (exactly what was ripped); gaps between non-adjacent regions are packed out, so
/// for a single contiguous routine this is the routine's bytes verbatim. Imports and
/// relocations are NOT resolved, and overlapping instructions (code that jumps into the
/// middle of another instruction) emit their shared bytes twice — so a multi-region or
/// obfuscated rip isn't a runnable blob on its own.
/// </summary>
public static class ByteExporter
{
    /// <summary>The ripped instruction bytes concatenated in VA order.</summary>
    public static byte[] RawBytes(RipResult rip)
    {
        EnsureExportable(rip);
        var bytes = new List<byte>();
        foreach (var insn in rip.Instructions) bytes.AddRange(insn.Bytes);
        return bytes.ToArray();
    }

    /// <summary>Offset of the start instruction within <see cref="RawBytes"/> (bytes packed before it).</summary>
    public static int EntryOffset(RipResult rip)
    {
        EnsureExportable(rip);
        int off = 0;
        bool found = false;
        foreach (var insn in rip.Instructions)
        {
            if (insn.Va == rip.StartVa)
            {
                found = true;
                break;
            }
            off = checked(off + insn.Bytes.Length);
        }
        if (!found)
            throw new InvalidOperationException("The rip does not contain its requested entry instruction.");
        return off;
    }

    /// <summary>Render the ripped bytes as a C <c>unsigned char[]</c> with an entry-offset define.</summary>
    public static string CArray(RipResult rip, string sourcePath)
    {
        var bytes = RawBytes(rip);
        int entry = EntryOffset(rip);
        string name = "rip_" + CIdent(rip.Request.Identifier);
        ulong lo = rip.Instructions.Count > 0 ? rip.Instructions[0].Va : rip.StartVa;

        var sb = new StringBuilder();
        sb.AppendLine("/* Ripped by RipperStudioModern */");
        string sourceComment = sourcePath.Replace("*/", "* /").ReplaceLineEndings(" ");
        sb.AppendLine($"/* Source : {sourceComment} */");
        sb.AppendLine($"/* Entry  : 0x{rip.StartVa:X} ({name}) at offset +0x{entry:X} in the array */");
        sb.AppendLine($"/* Bytes  : {bytes.Length} decoded instruction bytes from 0x{lo:X}, in VA order.   */");
        sb.AppendLine("/* NOTE   : gaps between non-adjacent regions are packed out; imports and        */");
        sb.AppendLine("/*          relocations are NOT resolved; overlapping instructions emit their     */");
        sb.AppendLine("/*          shared bytes twice. Best used for a single contiguous routine.        */");
        sb.AppendLine();
        sb.AppendLine($"unsigned char {name}[{bytes.Length}] = {{");
        // Indexed, not Skip/Take: LINQ's Skip re-walks the array from the start on every row,
        // making a large rip quadratic (and freezing the UI thread that calls this).
        for (int i = 0; i < bytes.Length; i += 16)
        {
            sb.Append("    ");
            int end = Math.Min(i + 16, bytes.Length);
            for (int j = i; j < end; j++)
            {
                if (j > i) sb.Append(", ");
                sb.Append("0x").Append(bytes[j].ToString("X2"));
            }
            sb.AppendLine(",");
        }
        sb.AppendLine("};");
        sb.AppendLine($"#define {name.ToUpperInvariant()}_ENTRY 0x{entry:X}");
        return sb.ToString();
    }

    /// <summary>Turn an identifier into a valid, portable (ASCII) C identifier: letters/digits/_,
    /// no leading digit. ASCII-only so a Unicode name (e.g. "café") can't yield a non-portable
    /// identifier.</summary>
    private static string CIdent(string s)
    {
        var sb = new StringBuilder();
        foreach (char c in s)
            sb.Append(c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' ? c : '_');
        if (sb.Length == 0) return "rip";
        if (sb[0] is >= '0' and <= '9') sb.Insert(0, '_');
        return sb.ToString();
    }

    private static void EnsureExportable(RipResult rip)
    {
        if (rip.InstructionCount == 0)
            throw new InvalidOperationException("Cannot export an empty rip.");
    }
}
