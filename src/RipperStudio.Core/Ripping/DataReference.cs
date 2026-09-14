using System.Text;
using RipperStudio.Core.Pe;

namespace RipperStudio.Core.Ripping;

/// <summary>How a data reference should be dumped into the generated assembly.</summary>
public enum DataRefKind
{
    /// <summary>NUL-terminated ASCII string (db "...",0).</summary>
    String,
    /// <summary>NUL-terminated UTF-16LE (wide) string (dw 'H','i',...,0).</summary>
    WideString,
    /// <summary>Single 32-bit value (dd).</summary>
    Dword,
    /// <summary>Single 64-bit value (dq).</summary>
    Qword,
    /// <summary>Raw bytes (db 00,01,...).</summary>
    Bytes,
}

/// <summary>
/// A location in the image's data that the ripped code points at. The user
/// classifies each one (String / Dword / ...) and it is dumped after the code so
/// the rip reassembles standalone. Mirrors Ripper Studio's "datareference" list.
/// </summary>
public sealed class DataReference
{
    private readonly PeFile _pe;

    public DataReference(PeFile pe, ulong va, DataRefKind kind, bool viaMemoryAccess)
    {
        _pe = pe;
        Va = va;
        Kind = kind;
        ViaMemoryAccess = viaMemoryAccess;
    }

    /// <summary>VA of the referenced datum.</summary>
    public ulong Va { get; }

    /// <summary>True if reached through a memory operand ([addr]); false if a pushed/loaded offset.</summary>
    public bool ViaMemoryAccess { get; }

    /// <summary>Instruction VAs that reference this datum.</summary>
    public List<ulong> ReferencedFrom { get; } = [];

    private DataRefKind _kind;

    /// <summary>User-selectable interpretation. Drives the label prefix and dump.</summary>
    public DataRefKind Kind
    {
        get => _kind;
        set => _kind = value;
    }

    /// <summary>How many bytes <see cref="Bytes"/> mode dumps (default 16).</summary>
    public int ByteCount { get; set; } = 16;

    /// <summary>Largest statically known memory access starting at this address (LEA is not a read).</summary>
    public int MinimumByteCount { get; internal set; }

    /// <summary>Explicit label override; when null an auto label is derived from <see cref="Kind"/>.</summary>
    public string? CustomLabel { get; set; }

    public string Label => LabelFor(Kind);

    /// <summary>The label this reference would carry under <paramref name="kind"/>. Lets a
    /// consumer that snapshotted <see cref="Kind"/> keep its label and its data definition in
    /// agreement even if the UI reclassifies the reference meanwhile.</summary>
    public string LabelFor(DataRefKind kind) => CustomLabel ?? AutoLabel(kind);

    private string AutoLabel(DataRefKind kind) => kind switch
    {
        DataRefKind.String => "a" + SanitizeString(PreviewString(24)),
        DataRefKind.WideString => "w" + SanitizeString(PreviewWideString(24)),
        DataRefKind.Dword => $"dword_{Va:X}",
        DataRefKind.Qword => $"qword_{Va:X}",
        DataRefKind.Bytes => $"byte_{Va:X}",
        _ => $"unk_{Va:X}",
    };

    /// <summary>Read the ASCIIZ string at this VA (for String mode / previews).</summary>
    public string PreviewString(int max = 64) =>
        Encoding.Latin1.GetString(ReadAsciiBytes(max, out _));

    /// <summary>Read the NUL-terminated UTF-16LE string at this VA (for Wide mode / previews).</summary>
    public string PreviewWideString(int maxChars = 64)
    {
        var sb = new StringBuilder();
        foreach (ushort c in ReadWideChars(maxChars, out _)) sb.Append((char)c);
        return sb.ToString();
    }

    /// <summary>The UTF-16LE code units up to the wide NUL (capped at <paramref name="maxChars"/>).</summary>
    private List<ushort> ReadWideChars(int maxChars, out bool terminated)
    {
        if (maxChars < 0) throw new ArgumentOutOfRangeException(nameof(maxChars));
        if (IsVirtualZeroFill())
        {
            terminated = true;
            return [];
        }
        int unitsToRead = checked(maxChars + 1);
        var bytes = _pe.ReadBytesAtVa(Va, checked(unitsToRead * 2));
        var chars = new List<ushort>();
        terminated = false;
        for (int i = 0; i + 1 < bytes.Length; i += 2)
        {
            ushort c = (ushort)(bytes[i] | (bytes[i + 1] << 8));
            if (c == 0)
            {
                terminated = true;
                break;
            }
            if (chars.Count == maxChars) break;
            chars.Add(c);
        }
        return chars;
    }

    /// <summary>Hex dump of the first <paramref name="count"/> bytes for the file view.</summary>
    public string HexPreview(int count = 32)
    {
        var b = _pe.ReadBytesAtVa(Va, count);
        var sb = new StringBuilder();
        for (int i = 0; i < b.Length; i++)
        {
            if (i > 0 && i % 16 == 0) sb.Append('\n');
            sb.Append(b[i].ToString("X2")).Append(' ');
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>Render this reference as an assembly data definition line.</summary>
    public string ToAsm() => ToAsm(Label);

    /// <summary>Render with an externally-resolved (deduplicated) label.</summary>
    public string ToAsm(string label) => ToAsm(label, Kind);

    /// <summary>Render under an explicitly supplied <paramref name="kind"/> rather than the live
    /// <see cref="Kind"/>, so an export can't emit a label derived from one classification
    /// alongside a directive derived from another.</summary>
    public string ToAsm(string label, DataRefKind kind)
    {
        // Validate before emitting: operand-size overrides must not hide undersized storage.
        _ = ExportBytes(kind);
        return kind switch
        {
            DataRefKind.String => StringToAsm(label, 4096),
            DataRefKind.WideString => WideToAsm(label, 1024),
            DataRefKind.Dword => $"{label,-16} dd 0{ReadDword():X8}h",
            DataRefKind.Qword => $"{label,-16} dq 0{ReadQword():X16}h",
            DataRefKind.Bytes => $"{label,-16} db {BytesList(ByteCount)}",
            _ => $"{label,-16} dd 0",
        };
    }

    /// <summary>The exact storage selected by the classification, including string terminators.</summary>
    internal byte[] ExportBytes(DataRefKind kind)
    {
        byte[] bytes;
        switch (kind)
        {
            case DataRefKind.String:
                var ascii = ReadAsciiBytes(4096, out bool asciiTerminated);
                if (!asciiTerminated) throw new InvalidDataException($"String at 0x{Va:X} is unterminated or exceeds 4096 bytes.");
                bytes = new byte[ascii.Length + 1];
                ascii.CopyTo(bytes, 0);
                break;
            case DataRefKind.WideString:
                var wide = ReadWideChars(1024, out bool wideTerminated);
                if (!wideTerminated) throw new InvalidDataException($"Wide string at 0x{Va:X} is unterminated or exceeds 1024 code units.");
                bytes = new byte[(wide.Count + 1) * 2];
                for (int i = 0; i < wide.Count; i++)
                {
                    bytes[2 * i] = (byte)wide[i];
                    bytes[2 * i + 1] = (byte)(wide[i] >> 8);
                }
                break;
            case DataRefKind.Dword: bytes = BitConverter.GetBytes(ReadDword()); break;
            case DataRefKind.Qword: bytes = BitConverter.GetBytes(ReadQword()); break;
            case DataRefKind.Bytes:
                int count = ByteCount;
                if (count <= 0 || !_pe.IsImageRangeVa(Va, count))
                    throw new InvalidDataException($"Invalid byte extent at 0x{Va:X}: {count}.");
                bytes = IsVirtualZeroFill() ? new byte[count] : _pe.ReadBytesAtVa(Va, count);
                if (bytes.Length != count) throw new InvalidDataException($"Only {bytes.Length} of {count} requested bytes exist at 0x{Va:X}.");
                break;
            default: throw new InvalidDataException($"Unknown classification {kind} at 0x{Va:X}.");
        }
        if (bytes.Length < MinimumByteCount)
            throw new InvalidDataException($"{LabelFor(kind)} at 0x{Va:X} defines {bytes.Length} bytes, but an instruction accesses {MinimumByteCount}. Select a larger data type or byte extent.");
        return bytes;
    }

    /// <summary>
    /// Wide string as MASM word data: printable chars as 'c', others as 0XXXXh, then a 0
    /// terminator. Chunked across multiple <c>dw</c> lines (16 items each) because a single
    /// directive with hundreds of items trips MASM's "statement too complex" (A2042).
    /// </summary>
    private string WideToAsm(string label, int maxChars)
    {
        var chars = ReadWideChars(maxChars, out bool terminated);
        if (!terminated)
            throw new InvalidDataException(
                $"Wide string at 0x{Va:X} is unterminated or exceeds {maxChars} code units.");

        var items = chars
            .Select(c => c is >= 0x20 and <= 0x7E && c != '\'' ? $"'{(char)c}'" : $"0{c:X4}h")
            .ToList();
        items.Add("0"); // wide NUL terminator

        const int perLine = 16;
        var sb = new StringBuilder();
        for (int i = 0; i < items.Count; i += perLine)
        {
            if (i > 0) sb.Append('\n');
            string lbl = i == 0 ? label : "";
            sb.Append($"{lbl,-16} dw {string.Join(",", items.Skip(i).Take(perLine))}");
        }
        return sb.ToString();
    }

    private string BytesList(int count)
    {
        if (count <= 0) throw new InvalidDataException("Byte count must be positive.");
        if (IsVirtualZeroFill())
        {
            if (!_pe.IsImageRangeVa(Va, count))
                throw new InvalidDataException(
                    $"{count} zero-filled byte(s) do not fit in the virtual image at 0x{Va:X}.");
            return string.Join(",", Enumerable.Repeat("000h", count));
        }
        var b = _pe.ReadBytesAtVa(Va, count);
        if (b.Length != count)
            throw new InvalidDataException(
                $"Only {b.Length} of {count} requested byte(s) exist at 0x{Va:X}.");
        return string.Join(",", b.Select(x => $"0{x:X2}h"));
    }

    private uint ReadDword() =>
        _pe.TryReadU32AtVa(Va, out uint value)
            ? value
            : IsVirtualZeroFill() && _pe.IsImageRangeVa(Va, sizeof(uint))
                ? 0U
            : throw new InvalidDataException($"A complete dword does not exist at 0x{Va:X}.");

    private ulong ReadQword() =>
        _pe.TryReadU64AtVa(Va, out ulong value)
            ? value
            : IsVirtualZeroFill() && _pe.IsImageRangeVa(Va, sizeof(ulong))
                ? 0UL
            : throw new InvalidDataException($"A complete qword does not exist at 0x{Va:X}.");

    private bool IsVirtualZeroFill() => !_pe.IsMappedVa(Va) && _pe.IsImageVa(Va);

    private static string SanitizeString(string s)
    {
        var sb = new StringBuilder();
        foreach (char c in s)
            if (c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9'))
                sb.Append(c);
        return sb.Length == 0 ? "Str" : sb.ToString();
    }

    /// <summary>
    /// ASCII string as MASM byte data, then a 0 terminator. Printable runs become "..."
    /// literals (split so none exceeds MASM's ~255-char literal limit, A2041) and control
    /// bytes become 0XXh; the items are packed across multiple <c>db</c> lines kept under the
    /// 512-char line limit (A2039), so an arbitrarily long string still assembles.
    /// </summary>
    private string StringToAsm(string label, int maxChars)
    {
        var bytes = ReadAsciiBytes(maxChars, out bool terminated);
        if (!terminated)
            throw new InvalidDataException(
                $"String at 0x{Va:X} is unterminated or exceeds {maxChars} bytes.");
        var parts = EscapeAsmParts(bytes);
        parts.Add("0"); // NUL terminator
        return PackDataLines(label, "db", parts);
    }

    private byte[] ReadAsciiBytes(int maxBytes, out bool terminated)
    {
        if (maxBytes < 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        if (IsVirtualZeroFill())
        {
            terminated = true;
            return [];
        }
        int bytesToRead = maxBytes == int.MaxValue ? maxBytes : maxBytes + 1;
        byte[] bytes = _pe.ReadBytesAtVa(Va, bytesToRead);
        int terminator = Array.IndexOf(bytes, (byte)0);
        terminated = terminator >= 0 && terminator <= maxBytes;
        int length = terminator >= 0 ? Math.Min(terminator, maxBytes) : Math.Min(bytes.Length, maxBytes);
        return bytes[..length];
    }

    /// <summary>Split a raw string into MASM "..." literals (each capped in length) with
    /// embedded control bytes emitted as 0XXh numbers.</summary>
    private static List<string> EscapeAsmParts(byte[] bytes)
    {
        const int maxLit = 200; // stay well under MASM's 255-char string-literal limit (A2041)
        var parts = new List<string>();
        var lit = new StringBuilder();
        void Flush()
        {
            if (lit.Length > 0) { parts.Add($"\"{lit}\""); lit.Clear(); }
        }
        foreach (byte value in bytes)
        {
            if (value >= 0x20 && value < 0x7F && value != '"')
            {
                lit.Append((char)value);
                if (lit.Length >= maxLit) Flush();
            }
            else { Flush(); parts.Add($"0{value:X2}h"); }
        }
        Flush();
        return parts;
    }

    /// <summary>
    /// Pack data items onto one or more <paramref name="directive"/> lines: the first carries
    /// the label, continuations are blank-labelled. Each line is kept under MASM's 512-char
    /// line limit (A2039) and to a bounded item count so a long datum doesn't trip "statement
    /// too complex" (A2042).
    /// </summary>
    private static string PackDataLines(string label, string directive, List<string> items)
    {
        const int maxLineLen = 480;
        const int maxItems = 32;
        int prefix = 16 + 1 + directive.Length + 1; // "{label,-16} {directive} "
        var sb = new StringBuilder();
        var current = new List<string>();
        int curLen = 0;
        bool firstLine = true;

        void Emit()
        {
            if (!firstLine) sb.Append('\n');
            sb.Append($"{(firstLine ? label : ""),-16} {directive} {string.Join(",", current)}");
            firstLine = false;
            current.Clear();
            curLen = 0;
        }

        foreach (var it in items)
        {
            int add = it.Length + (current.Count > 0 ? 1 : 0); // +1 for the comma
            if (current.Count > 0 && (current.Count >= maxItems || prefix + curLen + add > maxLineLen))
                Emit();
            current.Add(it);
            curLen += add;
        }
        Emit(); // always emit a final (possibly only) line
        return sb.ToString();
    }
}
