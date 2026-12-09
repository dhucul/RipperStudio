using System.Buffers.Binary;
using System.Collections.ObjectModel;

namespace RipperStudio.Core.Pe;

/// <summary>One function pulled in through the import directory.</summary>
/// <param name="Dll">Owning module, e.g. "USER32.dll".</param>
/// <param name="Name">Function name, or "Ordinal_N" when imported by ordinal.</param>
/// <param name="IatVa">VA of the IAT slot the loader patches — what `call [x]` targets.</param>
public sealed record ImportedFunction(string Dll, string Name, ulong IatVa)
{
    /// <summary>Bare name for assembly labels (no module, dots stripped).</summary>
    public string Symbol => Name;
}

/// <summary>Parsed import directory plus an IAT-slot → name lookup.</summary>
public sealed class ImportTable
{
    public IReadOnlyList<ImportedFunction> Functions { get; }

    /// <summary>Maps each IAT slot VA to the imported function it resolves to.</summary>
    public IReadOnlyDictionary<ulong, ImportedFunction> ByIatVa { get; }

    public int Count => Functions.Count;

    private ImportTable(List<ImportedFunction> functions)
    {
        Functions = functions.AsReadOnly();
        var map = new Dictionary<ulong, ImportedFunction>();
        foreach (var f in functions) map[f.IatVa] = f;
        ByIatVa = new ReadOnlyDictionary<ulong, ImportedFunction>(map);
    }

    public static ImportTable Empty { get; } = new([]);

    /// <summary>Parse both the standard and the delay-load import directories.</summary>
    public static ImportTable Parse(PeFile pe) => Parse(pe, default);

    public static ImportTable Parse(PeFile pe, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var result = new List<ImportedFunction>();
        ParseStandard(pe, result, token);
        ParseDelay(pe, result, token);
        return new ImportTable(result);
    }

    /// <summary>Walk IMAGE_IMPORT_DESCRIPTORs (20 bytes each, zero-terminated).</summary>
    private static void ParseStandard(PeFile pe, List<ImportedFunction> sink, CancellationToken token)
    {
        var (dirRva, dirSize) = pe.GetDataDirectory(DataDirectoryIndex.Import);
        if (dirRva == 0 || dirSize < 20) return;
        var record = new byte[20];
        ulong end = (ulong)dirRva + dirSize;
        for (ulong rva = dirRva; rva + 20 <= end; rva += 20)
        {
            token.ThrowIfCancellationRequested();
            if (!pe.TryReadFileBackedRva(rva, record, record.Length)) break;
            uint originalFirstThunk = BinaryPrimitives.ReadUInt32LittleEndian(record);
            uint nameRva = BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(12));
            uint firstThunk = BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(16));
            if (originalFirstThunk == 0 && firstThunk == 0 && nameRva == 0) break;

            string dll = nameRva != 0 ? ReadName(pe, nameRva) : "?";
            // Prefer the INT (OriginalFirstThunk) for names; fall back to the IAT.
            uint nameThunkRva = originalFirstThunk != 0 ? originalFirstThunk : firstThunk;
            ReadThunks(pe, dll, nameThunkRva, firstThunk, sink, token);
        }
    }

    /// <summary>
    /// Walk IMAGE_DELAYLOAD_DESCRIPTORs (32 bytes each, zero-terminated). The slot
    /// VAs in the delay IAT are exactly what code calls through, so folding them in
    /// lets indirect <c>call [slot]</c> resolve to the imported name like any other.
    /// </summary>
    private static void ParseDelay(PeFile pe, List<ImportedFunction> sink, CancellationToken token)
    {
        var (dirRva, dirSize) = pe.GetDataDirectory(DataDirectoryIndex.DelayImport);
        if (dirRva == 0 || dirSize < 32) return;
        var record = new byte[32];
        ulong end = (ulong)dirRva + dirSize;
        for (ulong rva = dirRva; rva + 32 <= end; rva += 32)
        {
            token.ThrowIfCancellationRequested();
            if (!pe.TryReadFileBackedRva(rva, record, record.Length)) break;
            uint attributes = BinaryPrimitives.ReadUInt32LittleEndian(record);
            uint nameField = BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(4));
            uint iatField = BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(12));
            uint intField = BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(16));
            if (nameField == 0 && iatField == 0 && intField == 0) break;

            // Modern linkers set attribute bit 0 (dlattrRva): fields are RVAs.
            // Legacy VC6-era descriptors store absolute VAs instead.
            bool rvaBased = (attributes & 1) != 0;
            if (!TryFieldRva(pe, nameField, rvaBased, out uint nameRva) ||
                !TryFieldRva(pe, iatField, rvaBased, out uint iatRva) ||
                !TryFieldRva(pe, intField, rvaBased, out uint intRva))
                continue;

            string dll = nameRva != 0 ? ReadName(pe, nameRva) : "?";
            ReadThunks(pe, dll, intRva, iatRva, sink, token);
        }
    }

    private static string ReadName(PeFile pe, ulong rva) =>
        pe.TryGetVaRange(rva, 1, out ulong va) ? pe.ReadAsciiZAtVa(va) : string.Empty;

    private static bool TryFieldRva(PeFile pe, uint field, bool rvaBased, out uint rva)
    {
        if (rvaBased || field == 0)
        {
            rva = field;
            return true;
        }
        return pe.TryVaToRva(field, out rva);
    }

    /// <summary>
    /// Walk a name thunk array (INT) at <paramref name="nameThunkRva"/>, emitting one
    /// <see cref="ImportedFunction"/> per entry with its IAT slot VA derived from
    /// <paramref name="iatRva"/>. Shared by the standard and delay parsers.
    /// </summary>
    private static void ReadThunks(PeFile pe, string dll, uint nameThunkRva, uint iatRva, List<ImportedFunction> sink, CancellationToken token)
    {
        if (nameThunkRva == 0 || iatRva == 0) return;

        // A well-formed INT is NUL-terminated. Without a cap, a malformed or truncated table
        // walks every pointer-sized slot to end-of-file, materialising one ImportedFunction
        // (plus its name string) per slot — millions of records, and an OOM on a large target,
        // all before the user has even started a trace.
        const int maxThunks = 65536;
        int ptr = pe.PointerSize;
        ulong ordinalFlag = pe.Is64Bit ? 0x8000_0000_0000_0000UL : 0x8000_0000UL;

        var buffer = new byte[ptr];
        for (int i = 0; i < maxThunks; i++)
        {
            token.ThrowIfCancellationRequested();
            ulong displacement = (ulong)i * (uint)ptr;
            if (!pe.TryReadFileBackedRva(nameThunkRva + displacement, buffer, ptr)) break;
            ulong entry = ptr == 8 ? BinaryPrimitives.ReadUInt64LittleEndian(buffer)
                                   : BinaryPrimitives.ReadUInt32LittleEndian(buffer);
            if (entry == 0) break;

            if (!pe.TryGetImportSlotVa(iatRva + displacement, ptr, out ulong iatVa)) break;
            string fn;
            if ((entry & ordinalFlag) != 0)
            {
                fn = $"Ordinal_{entry & 0xFFFF}";
            }
            else
            {
                if (entry > uint.MaxValue) break;
                fn = pe.TryReadFileBackedRva(entry, buffer, 2) ? ReadName(pe, entry + 2) : string.Empty;
                if (string.IsNullOrEmpty(fn)) fn = $"sub_{entry:X}";
            }
            // This is a total budget shared by standard and delay imports.
            if (sink.Count >= 262144) throw new PeException("Import entry budget exceeded.");
            sink.Add(new ImportedFunction(dll, fn, iatVa));
        }
    }
}
