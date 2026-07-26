using System.Text;

namespace RipperStudio.Core.Pe;

/// <summary>
/// A view over a single IMAGE_SECTION_HEADER inside a <see cref="PeFile"/>.
/// Fields are read straight from the backing buffer at <see cref="HeaderOffset"/>.
/// </summary>
public sealed class PeSection
{
    public const int Size = 40; // sizeof(IMAGE_SECTION_HEADER)

    private readonly PeFile _pe;

    internal PeSection(PeFile pe, int headerOffset)
    {
        _pe = pe;
        HeaderOffset = headerOffset;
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

    public uint VirtualSize => _pe.ReadU32(HeaderOffset + 8);
    public uint VirtualAddress => _pe.ReadU32(HeaderOffset + 12);
    public uint SizeOfRawData => _pe.ReadU32(HeaderOffset + 16);
    public uint PointerToRawData => _pe.ReadU32(HeaderOffset + 20);

    public SectionCharacteristics Characteristics =>
        (SectionCharacteristics)_pe.ReadU32(HeaderOffset + 36);

    public bool IsExecutable => Characteristics.HasFlag(SectionCharacteristics.MemExecute)
                             || Characteristics.HasFlag(SectionCharacteristics.ContainsCode);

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
