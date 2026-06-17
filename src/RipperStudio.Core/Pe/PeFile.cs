using System.IO.MemoryMappedFiles;
using System.Text;

namespace RipperStudio.Core.Pe;

/// <summary>
/// A parsed Portable Executable image held in memory. Supports PE32 and PE32+.
/// The ripper only reads from the image, so this is a read-oriented subset of the
/// full editable PeFile used elsewhere — just enough to map RVAs/VAs to file
/// offsets, enumerate sections, and pull bytes out for disassembly.
/// </summary>
public sealed class PeFile
{
    private readonly MemoryMappedFile _mmf;
    private readonly MemoryMappedViewAccessor _view;
    private readonly int _length;

    private PeFile(MemoryMappedFile mmf, MemoryMappedViewAccessor view, int length)
    {
        _mmf = mmf;
        _view = view;
        _length = length;
        PeHeaderOffset = ReadI32(0x3C);
        Validate();
    }

    /// <summary>
    /// Memory-map the file read-only so only the touched pages stay resident — the ripper
    /// reads small slices, so a large target needn't sit fully in the managed heap. Not
    /// IDisposable on purpose: background trace/reassembly threads keep the PeFile alive
    /// while they read it (an explicit Dispose would race them), and the mapping's
    /// SafeHandles release the OS handle when the PeFile is finally collected.
    /// </summary>
    public static PeFile Load(string path)
    {
        long length = new FileInfo(path).Length;
        if (length < 0x40) throw new PeException("File too small to be a PE image.");

        // Share read/write/delete so we don't lock the target while it's open.
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        var mmf = MemoryMappedFile.CreateFromFile(stream, mapName: null, capacity: 0,
            MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: false);
        var view = mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
        return new PeFile(mmf, view, (int)Math.Min(length, int.MaxValue));
    }

    /// <summary>File length in bytes.</summary>
    public int Length => _length;

    public int PeHeaderOffset { get; }
    public int FileHeaderOffset => PeHeaderOffset + 4;
    public int OptionalHeaderOffset => PeHeaderOffset + 24;

    public ushort OptionalMagic => ReadU16(OptionalHeaderOffset);
    public bool Is64Bit => OptionalMagic == 0x20B;
    public int Bitness => Is64Bit ? 64 : 32;

    public MachineType Machine => (MachineType)ReadU16(FileHeaderOffset + 0);
    public ushort NumberOfSections => ReadU16(FileHeaderOffset + 2);
    public ushort SizeOfOptionalHeader => ReadU16(FileHeaderOffset + 16);
    public ushort Characteristics => ReadU16(FileHeaderOffset + 18);

    /// <summary>IMAGE_FILE_DLL — the image is a DLL rather than an executable.</summary>
    public bool IsDll => (Characteristics & 0x2000) != 0;

    public string ArchName => Machine switch
    {
        MachineType.I386 => "x86",
        MachineType.Amd64 => "x64",
        MachineType.Arm64 => "arm64",
        _ => $"0x{(ushort)Machine:X}",
    };

    public uint AddressOfEntryPoint => ReadU32(OptionalHeaderOffset + 16);

    public ulong ImageBase => Is64Bit
        ? ReadU64(OptionalHeaderOffset + 24)
        : ReadU32(OptionalHeaderOffset + 28);

    public uint SizeOfHeaders => ReadU32(OptionalHeaderOffset + 60);

    /// <summary>IMAGE_SUBSYSTEM (2 = Windows GUI, 3 = Windows console). The layout from this
    /// field on is identical for PE32 and PE32+, so the offset is unconditional.</summary>
    public ushort Subsystem => ReadU16(OptionalHeaderOffset + 68);

    public uint NumberOfRvaAndSizes => ReadU32(OptionalHeaderOffset + (Is64Bit ? 108 : 92));

    private int DataDirectoryBase => OptionalHeaderOffset + (Is64Bit ? 112 : 96);
    public int SectionTableOffset => OptionalHeaderOffset + SizeOfOptionalHeader;
    public int PointerSize => Is64Bit ? 8 : 4;

    public (uint Rva, uint Size) GetDataDirectory(DataDirectoryIndex index)
    {
        if ((uint)index >= NumberOfRvaAndSizes) return (0, 0);
        int off = DataDirectoryBase + (int)index * 8;
        return (ReadU32(off), ReadU32(off + 4));
    }

    public IReadOnlyList<PeSection> Sections
    {
        get
        {
            var list = new List<PeSection>(NumberOfSections);
            for (int i = 0; i < NumberOfSections; i++)
                list.Add(new PeSection(this, SectionTableOffset + i * PeSection.Size));
            return list;
        }
    }

    /// <summary>Find the section containing <paramref name="rva"/>, or null.</summary>
    public PeSection? FindSectionByRva(uint rva)
    {
        foreach (var s in Sections)
            if (s.ContainsRva(rva))
                return s;
        return null;
    }

    public PeSection? FindSectionByVa(ulong va) => FindSectionByRva(VaToRva(va));

    // ---- address translation ----
    public int RvaToOffset(uint rva)
    {
        if (rva < SizeOfHeaders)
            return (int)rva;
        var s = FindSectionByRva(rva);
        if (s is null) return -1;
        return (int)(rva - s.VirtualAddress + s.PointerToRawData);
    }

    public uint VaToRva(ulong va) => (uint)(va - ImageBase);
    public ulong RvaToVa(uint rva) => ImageBase + rva;
    public int VaToOffset(ulong va) => RvaToOffset(VaToRva(va));

    /// <summary>True if the VA maps to bytes that actually exist in the file image.</summary>
    public bool IsMappedVa(ulong va)
    {
        if (va < ImageBase) return false;
        // Guard the VA->RVA narrowing: a sign-extended negative immediate (e.g. cmp rcx,
        // 0FFFFFFFF80000000h) is not a pointer, but va - ImageBase would wrap through the
        // (uint) cast in VaToRva to a small RVA and look "mapped". Reject anything more than
        // 4 GiB above the image base so such constants aren't misclassified as data refs.
        if (va - ImageBase > uint.MaxValue) return false;
        int off = VaToOffset(va);
        return off >= 0 && off < _length;
    }

    public bool IsExecutableVa(ulong va)
    {
        var s = FindSectionByVa(va);
        return s is not null && s.IsExecutable;
    }

    // ---- byte / string helpers ----
    public byte[] ReadBytes(int offset, int count)
    {
        var b = new byte[count];
        if (count > 0) _view.ReadArray(offset, b, 0, count);
        return b;
    }

    /// <summary>Read up to <paramref name="count"/> bytes at a VA, clamped to the image.</summary>
    public byte[] ReadBytesAtVa(ulong va, int count)
    {
        int off = VaToOffset(va);
        if (off < 0) return [];
        count = Math.Clamp(count, 0, _length - off);
        return ReadBytes(off, count);
    }

    public uint ReadU32AtVa(ulong va)
    {
        int off = VaToOffset(va);
        if (off < 0 || off + 4 > _length) return 0;
        return ReadU32(off);
    }

    public ulong ReadU64AtVa(ulong va)
    {
        int off = VaToOffset(va);
        if (off < 0 || off + 8 > _length) return 0;
        return ReadU64(off);
    }

    public string ReadAsciiZ(int offset, int max = 1024)
    {
        if (offset < 0 || offset >= _length) return string.Empty;
        int count = Math.Min(_length, offset + max) - offset;
        var buf = ReadBytes(offset, count);
        int end = Array.IndexOf(buf, (byte)0);
        return Encoding.ASCII.GetString(buf, 0, end < 0 ? count : end);
    }

    public string ReadAsciiZAtVa(ulong va, int max = 1024) => ReadAsciiZ(VaToOffset(va), max);

    // ---- primitives ----
    // PE and Windows are both little-endian, so the accessor's host-endian reads match.
    internal byte ReadByteAt(int o) => _view.ReadByte(o);
    internal ushort ReadU16(int o) => _view.ReadUInt16(o);
    internal uint ReadU32(int o) => _view.ReadUInt32(o);
    internal int ReadI32(int o) => _view.ReadInt32(o);
    internal ulong ReadU64(int o) => _view.ReadUInt64(o);

    private void Validate()
    {
        if (_length < 0x40 || _view.ReadByte(0) != (byte)'M' || _view.ReadByte(1) != (byte)'Z')
            throw new PeException("Not a valid MZ/DOS image.");
        if (PeHeaderOffset <= 0 || PeHeaderOffset + 0x100 > _length)
            throw new PeException("Invalid PE header offset.");
        if (ReadU32(PeHeaderOffset) != 0x00004550)
            throw new PeException("Missing 'PE\\0\\0' signature; not a valid PE file.");
        ushort magic = OptionalMagic;
        if (magic != 0x10B && magic != 0x20B)
            throw new PeException($"Unsupported optional header magic 0x{magic:X}.");
    }
}

public sealed class PeException : Exception
{
    public PeException(string message) : base(message) { }
}
