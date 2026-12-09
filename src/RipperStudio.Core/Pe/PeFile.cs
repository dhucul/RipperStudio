using System.Buffers.Binary;
using System.IO.MemoryMappedFiles;
using System.Text;

namespace RipperStudio.Core.Pe;

/// <summary>
/// A parsed Portable Executable image held in memory. Supports PE32 and PE32+.
/// The ripper only reads from the image, so this is a read-oriented subset of the
/// full editable PeFile used elsewhere — just enough to map RVAs/VAs to file
/// offsets, enumerate sections, and pull bytes out for disassembly.
/// </summary>
public sealed class PeFile : IDisposable
{
    private readonly MemoryMappedFile _mmf;
    private readonly MemoryMappedViewAccessor _view;
    private readonly int _length;
    private bool _disposed;

    private PeFile(MemoryMappedFile mmf, MemoryMappedViewAccessor view, int length)
    {
        _mmf = mmf;
        _view = view;
        _length = length;
        PeHeaderOffset = ReadI32(0x3C);
        Validate();
    }

    /// <summary>
    /// Copy under a read lease, then map the private snapshot. Lazy reads stay consistent
    /// even if the original file is patched or rebuilt later. The OS deletes the snapshot
    /// when its owning mapping closes; copying uses a bounded buffer, not a full heap copy.
    /// </summary>
    public static PeFile Load(string path) => Load(path, default);

    public static PeFile Load(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var source = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete);
        long length = source.Length;
        if (length < 0x40) throw new PeException("File too small to be a PE image.");
        if (length > int.MaxValue)
            throw new PeException("PE images larger than 2 GiB are not supported.");

        string snapshotPath = Path.Combine(Path.GetTempPath(), $"RipperStudio_image_{Guid.NewGuid():N}.tmp");
        var snapshot = new FileStream(snapshotPath, FileMode.CreateNew, FileAccess.ReadWrite,
            FileShare.Read, 81920, FileOptions.DeleteOnClose | FileOptions.RandomAccess);
        MemoryMappedFile? mmf = null;
        MemoryMappedViewAccessor? view = null;
        try
        {
            var buffer = new byte[81920];
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int count = source.Read(buffer);
                if (count == 0) break;
                snapshot.Write(buffer, 0, count);
            }
            snapshot.Flush();
            mmf = MemoryMappedFile.CreateFromFile(snapshot, mapName: null, capacity: 0,
                MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: false);
            view = mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
            return new PeFile(mmf, view, checked((int)length));
        }
        catch
        {
            view?.Dispose();
            if (mmf is not null) mmf.Dispose();
            else snapshot.Dispose();
            throw;
        }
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

    private PeSection[]? _sections;

    /// <summary>
    /// The image's section headers. Built once and cached: the mapping is read-only, so the
    /// table never changes, and this is on the hot path — every VA/RVA query below funnels
    /// through <see cref="FindSectionByRva"/>, which a trace performs several times per
    /// instruction. Rebuilding the list per call allocated millions of objects per rip.
    /// </summary>
    private IReadOnlyList<PeSection>? _sectionView;
    public IReadOnlyList<PeSection> Sections =>
        _sectionView ??= Array.AsReadOnly(_sections ??= BuildSections());

    private PeSection[] BuildSections()
    {
        var list = new PeSection[NumberOfSections];
        for (int i = 0; i < list.Length; i++)
            list[i] = new PeSection(this, SectionTableOffset + i * PeSection.Size);
        return list;
    }

    /// <summary>Find the section containing <paramref name="rva"/>, or null.</summary>
    public PeSection? FindSectionByRva(uint rva)
    {
        // Indexed over the cached array: no enumerator allocation on this hot path.
        var sections = _sections ??= BuildSections();
        for (int i = 0; i < sections.Length; i++)
            if (sections[i].ContainsRva(rva))
                return sections[i];
        return null;
    }

    public PeSection? FindSectionByVa(ulong va) =>
        TryVaToRva(va, out uint rva) ? FindSectionByRva(rva) : null;

    // ---- address translation ----
    public int RvaToOffset(uint rva)
    {
        if (rva < SizeOfHeaders)
            return rva < _length ? (int)rva : -1;
        var s = FindSectionByRva(rva);
        if (s is null || !s.ContainsFileBackedRva(rva)) return -1;
        ulong offset = (ulong)s.PointerToRawData + (rva - s.VirtualAddress);
        return offset < (ulong)_length ? (int)offset : -1;
    }

    public bool TryVaToRva(ulong va, out uint rva)
    {
        if (va < ImageBase || va - ImageBase > uint.MaxValue)
        {
            rva = 0;
            return false;
        }
        rva = (uint)(va - ImageBase);
        return true;
    }

    public uint VaToRva(ulong va) =>
        TryVaToRva(va, out uint rva)
            ? rva
            : throw new ArgumentOutOfRangeException(nameof(va), "VA is outside the image's 32-bit RVA range.");

    public ulong RvaToVa(uint rva) => checked(ImageBase + rva);
    public int VaToOffset(ulong va) => TryVaToRva(va, out uint rva) ? RvaToOffset(rva) : -1;

    /// <summary>True if the VA belongs to the image's headers or virtual section layout,
    /// including zero-filled section tails that have no backing file bytes.</summary>
    public bool IsImageVa(ulong va)
    {
        if (!TryVaToRva(va, out uint rva)) return false;
        return rva < SizeOfHeaders || FindSectionByRva(rva) is not null;
    }

    /// <summary>True if a byte range fits wholly within one virtual image region.</summary>
    public bool IsImageRangeVa(ulong va, int count)
    {
        return count >= 0 && IsImageVa(va) && (ulong)count <= RegionBytesAvailable(va);
    }

    private ulong RegionBytesAvailable(ulong va)
    {
        if (!TryVaToRva(va, out uint rva)) return 0;
        ulong remaining;
        if (rva < SizeOfHeaders) remaining = SizeOfHeaders - rva;
        else
        {
            var section = FindSectionByRva(rva);
            if (section is null) return 0;
            remaining = Math.Max(section.VirtualSize, section.SizeOfRawData) - (rva - section.VirtualAddress);
        }
        remaining = Math.Min(remaining, (ulong)uint.MaxValue - rva + 1);
        if (va != 0) remaining = Math.Min(remaining, ulong.MaxValue - va + 1);
        return remaining;
    }

    /// <summary>Read initialized bytes and the loader's zero fill within one image region.</summary>
    internal byte[] ReadImageBytes(ulong va, int maximum)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maximum);
        int size = (int)Math.Min((ulong)maximum, RegionBytesAvailable(va));
        if (size == 0) return [];
        int initialized = Math.Min(size, FileBackedBytesAvailable(va));
        var bytes = new byte[size];
        if (initialized != 0) _view.ReadArray(VaToOffset(va), bytes, 0, initialized);
        return bytes;
    }

    /// <summary>True if the VA maps to bytes that actually exist in the file image.</summary>
    public bool IsMappedVa(ulong va)
    {
        if (!TryVaToRva(va, out uint rva)) return false;
        int off = RvaToOffset(rva);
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
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (offset < 0 || count < 0 || (long)offset + count > _length)
            throw new ArgumentOutOfRangeException(nameof(count), "Requested bytes are outside the file image.");
        var b = new byte[count];
        if (count > 0) _view.ReadArray(offset, b, 0, count);
        return b;
    }

    /// <summary>Read up to <paramref name="count"/> bytes at a VA, clamped to the image.</summary>
    public byte[] ReadBytesAtVa(ulong va, int count)
    {
        if (count <= 0) return [];
        int available = FileBackedBytesAvailable(va);
        return available == 0 ? [] : ReadBytes(VaToOffset(va), Math.Min(count, available));
    }

    internal int FileBackedBytesAvailable(ulong va)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!TryVaToRva(va, out uint rva)) return 0;
        int off = RvaToOffset(rva);
        if (off < 0) return 0;
        if (rva < SizeOfHeaders)
            return (int)Math.Min((ulong)(_length - off), SizeOfHeaders - rva);
        PeSection? section = FindSectionByRva(rva);
        if (section is null || !section.ContainsFileBackedRva(rva)) return 0;
        return (int)Math.Min((ulong)(_length - off),
            section.SizeOfRawData - (rva - section.VirtualAddress));
    }

    public uint ReadU32AtVa(ulong va)
    {
        return TryReadU32AtVa(va, out uint value) ? value : 0;
    }

    public ulong ReadU64AtVa(ulong va)
    {
        return TryReadU64AtVa(va, out ulong value) ? value : 0;
    }

    public bool TryReadU32AtVa(ulong va, out uint value)
    {
        byte[] bytes = ReadBytesAtVa(va, sizeof(uint));
        if (bytes.Length != sizeof(uint))
        {
            value = 0;
            return false;
        }
        value = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        return true;
    }

    public bool TryReadU64AtVa(ulong va, out ulong value)
    {
        byte[] bytes = ReadBytesAtVa(va, sizeof(ulong));
        if (bytes.Length != sizeof(ulong))
        {
            value = 0;
            return false;
        }
        value = BinaryPrimitives.ReadUInt64LittleEndian(bytes);
        return true;
    }

    public string ReadAsciiZ(int offset, int max = 1024)
    {
        if (max < 0) throw new ArgumentOutOfRangeException(nameof(max));
        if (offset < 0 || offset >= _length) return string.Empty;
        int count = (int)(Math.Min((long)_length, (long)offset + max) - offset);
        var buf = ReadBytes(offset, count);
        int end = Array.IndexOf(buf, (byte)0);
        return Encoding.Latin1.GetString(buf, 0, end < 0 ? count : end);
    }

    // Import metadata uses RVAs. Consecutive virtual bytes may have disjoint file offsets.
    internal bool TryGetVaRange(ulong rva, int size, out ulong va)
    {
        va = 0;
        if (rva > uint.MaxValue || size <= 0) return false;
        ulong last = rva + (uint)(size - 1);
        ulong imageBase = ImageBase;
        if (last > uint.MaxValue || last > ulong.MaxValue - imageBase) return false;
        va = imageBase + rva;
        return true;
    }

    internal bool TryReadFileBackedRva(ulong rva, byte[] buffer, int count)
    {
        if (!TryGetVaRange(rva, count, out ulong va)) return false;
        for (int read = 0; read < count;)
        {
            ulong current = va + (uint)read;
            int chunk = Math.Min(count - read, FileBackedBytesAvailable(current));
            if (chunk == 0) return false;
            _view.ReadArray(VaToOffset(current), buffer, read, chunk);
            read += chunk;
        }
        return true;
    }

    internal bool TryGetImportSlotVa(ulong rva, int size, out ulong va)
    {
        if (!TryGetVaRange(rva, size, out va)) return false;
        for (int covered = 0; covered < size;)
        {
            int chunk = (int)Math.Min((ulong)(size - covered), RegionBytesAvailable(va + (uint)covered));
            if (chunk == 0) return false;
            covered += chunk;
        }
        return true;
    }

    public string ReadAsciiZAtVa(ulong va, int max = 1024)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(max);
        if (!TryVaToRva(va, out uint start)) return string.Empty;
        ulong rva = start;
        StringBuilder? parts = null;
        while (max > 0 && TryGetVaRange(rva, 1, out ulong current))
        {
            int chunk = Math.Min(max, FileBackedBytesAvailable(current));
            chunk = (int)Math.Min((ulong)chunk, RegionBytesAvailable(current));
            if (chunk == 0) break;
            string part = ReadAsciiZ(VaToOffset(current), chunk);
            if (part.Length < chunk || chunk == max)
                return parts is null ? part : parts.Append(part).ToString();
            (parts ??= new StringBuilder()).Append(part);
            rva += (uint)chunk;
            max -= chunk;
        }
        return parts?.ToString() ?? string.Empty;
    }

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
        if (PeHeaderOffset <= 0 || (long)PeHeaderOffset + 24 > _length)
            throw new PeException("Invalid PE header offset.");
        if (ReadU32(PeHeaderOffset) != 0x00004550)
            throw new PeException("Missing 'PE\\0\\0' signature; not a valid PE file.");
        if ((long)OptionalHeaderOffset + 2 > _length)
            throw new PeException("Optional header is missing.");
        ushort magic = OptionalMagic;
        if (magic != 0x10B && magic != 0x20B)
            throw new PeException($"Unsupported optional header magic 0x{magic:X}.");

        if (Machine is not (MachineType.I386 or MachineType.Amd64))
            throw new PeException($"Unsupported architecture {ArchName}; only x86 and x64 are supported.");
        if ((Machine == MachineType.I386 && magic != 0x10B) ||
            (Machine == MachineType.Amd64 && magic != 0x20B))
            throw new PeException("Machine architecture does not match the optional header.");

        int minimumOptionalSize = magic == 0x20B ? 112 : 96;
        if (SizeOfOptionalHeader < minimumOptionalSize ||
            (long)OptionalHeaderOffset + SizeOfOptionalHeader > _length)
            throw new PeException("Optional header is truncated.");

        uint availableDirectories = (uint)(SizeOfOptionalHeader - minimumOptionalSize) / 8;
        if (NumberOfRvaAndSizes > availableDirectories)
            throw new PeException("Data-directory table is truncated.");

        long sectionTableEnd = (long)SectionTableOffset + (long)NumberOfSections * PeSection.Size;
        if (sectionTableEnd > _length)
            throw new PeException("Section table is truncated.");
        if (NumberOfSections > 96)
            throw new PeException("Section count exceeds the Windows image limit of 96.");
        if (SizeOfHeaders < sectionTableEnd)
            throw new PeException("Declared PE headers do not cover the section table.");
        if (AddressOfEntryPoint > ulong.MaxValue - ImageBase)
            throw new PeException("Entry point exceeds the address space.");
        if (SizeOfHeaders > _length)
            throw new PeException("Declared PE headers extend beyond the file.");

        foreach (var section in Sections)
        {
            ulong rawEnd = (ulong)section.PointerToRawData + section.SizeOfRawData;
            if (section.SizeOfRawData > 0 && rawEnd > (ulong)_length)
                throw new PeException($"Section '{section.Name}' raw data extends beyond the file.");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _view.Dispose();
        _mmf.Dispose();
        GC.SuppressFinalize(this);
    }
}

public sealed class PeException : Exception
{
    public PeException(string message) : base(message) { }
}
