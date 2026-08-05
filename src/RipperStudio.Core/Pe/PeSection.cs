using System.Text;

namespace RipperStudio.Core.Pe;

/// <summary>
/// A view over a single IMAGE_SECTION_HEADER inside a <see cref="PeFile"/>.
/// The numeric fields are snapshotted at construction: the mapping is read-only so they can
/// never change, and <see cref="ContainsRva"/> / <see cref="IsExecutable"/> are called several
/// times per decoded instruction, where a per-access memory-mapped read is pure overhead.
/// <see cref="Name"/> stays lazy — it allocates, and only display/validation paths want it.
/// </summary>
public sealed class PeSection
{
    public const int Size = 40; // sizeof(IMAGE_SECTION_HEADER)

    private readonly PeFile _pe;

    internal PeSection(PeFile pe, int headerOffset)
    {
        _pe = pe;
        HeaderOffset = headerOffset;
        VirtualSize = pe.ReadU32(headerOffset + 8);
        VirtualAddress = pe.ReadU32(headerOffset + 12);
        SizeOfRawData = pe.ReadU32(headerOffset + 16);
        PointerToRawData = pe.ReadU32(headerOffset + 20);
        Characteristics = (SectionCharacteristics)pe.ReadU32(headerOffset + 36);
        IsExecutable = Characteristics.HasFlag(SectionCharacteristics.MemExecute)
                    || Characteristics.HasFlag(SectionCharacteristics.ContainsCode);
    }

    public int HeaderOffset { get; }

    public string Name
    {
        get
        {
            var raw = _pe.ReadBytes(HeaderOffset, 8);
            int len = Array.IndexOf(raw, (byte)0);
            if (len < 0) len = 8;
            return Encoding.ASCII.GetString(raw, 0, len);
        }
    }

    public uint VirtualSize { get; }
    public uint VirtualAddress { get; }
    public uint SizeOfRawData { get; }
    public uint PointerToRawData { get; }

    public SectionCharacteristics Characteristics { get; }

    public bool IsExecutable { get; }

    /// <summary>True if <paramref name="rva"/> falls inside this section's virtual span.</summary>
    public bool ContainsRva(uint rva)
    {
        uint span = Math.Max(VirtualSize, SizeOfRawData);
        return rva >= VirtualAddress && (ulong)(rva - VirtualAddress) < span;
    }

    /// <summary>True if <paramref name="rva"/> has bytes in this section's raw file payload.</summary>
    internal bool ContainsFileBackedRva(uint rva) =>
        rva >= VirtualAddress && (ulong)(rva - VirtualAddress) < SizeOfRawData;

    public override string ToString() =>
        $"{Name,-8} VA 0x{VirtualAddress:X8}  VSize 0x{VirtualSize:X}  Raw 0x{SizeOfRawData:X}  [{Characteristics}]";
}
