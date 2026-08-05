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
        Functions = functions;
        var map = new Dictionary<ulong, ImportedFunction>();
        foreach (var f in functions) map[f.IatVa] = f;
        ByIatVa = map;
    }

    public static ImportTable Empty { get; } = new([]);

    /// <summary>Parse both the standard and the delay-load import directories.</summary>
    public static ImportTable Parse(PeFile pe)
    {
        var result = new List<ImportedFunction>();
        ParseStandard(pe, result);
        ParseDelay(pe, result);
        return new ImportTable(result);
    }

    /// <summary>Walk IMAGE_IMPORT_DESCRIPTORs (20 bytes each, zero-terminated).</summary>
    private static void ParseStandard(PeFile pe, List<ImportedFunction> sink)
    {
        var (dirRva, dirSize) = pe.GetDataDirectory(DataDirectoryIndex.Import);
        if (dirRva == 0 || dirSize < 20) return;
        int descOff = pe.RvaToOffset(dirRva);
        if (descOff < 0) return;

        long descriptorEnd = Math.Min((long)pe.Length, (long)descOff + dirSize);
        for (long bLong = descOff; bLong + 20 <= descriptorEnd; bLong += 20)
        {
            int b = (int)bLong;

            uint originalFirstThunk = pe.ReadU32(b + 0);
            uint nameRva = pe.ReadU32(b + 12);
            uint firstThunk = pe.ReadU32(b + 16);
            if (originalFirstThunk == 0 && firstThunk == 0 && nameRva == 0) break;

            string dll = nameRva != 0 ? pe.ReadAsciiZ(pe.RvaToOffset(nameRva)) : "?";
            // Prefer the INT (OriginalFirstThunk) for names; fall back to the IAT.
            uint nameThunkRva = originalFirstThunk != 0 ? originalFirstThunk : firstThunk;
            ReadThunks(pe, dll, nameThunkRva, firstThunk, sink);
        }
    }

    /// <summary>
    /// Walk IMAGE_DELAYLOAD_DESCRIPTORs (32 bytes each, zero-terminated). The slot
    /// VAs in the delay IAT are exactly what code calls through, so folding them in
    /// lets indirect <c>call [slot]</c> resolve to the imported name like any other.
    /// </summary>
    private static void ParseDelay(PeFile pe, List<ImportedFunction> sink)
    {
        var (dirRva, dirSize) = pe.GetDataDirectory(DataDirectoryIndex.DelayImport);
        if (dirRva == 0 || dirSize < 32) return;
        int descOff = pe.RvaToOffset(dirRva);
        if (descOff < 0) return;

        long descriptorEnd = Math.Min((long)pe.Length, (long)descOff + dirSize);
        for (long bLong = descOff; bLong + 32 <= descriptorEnd; bLong += 32)
        {
            int b = (int)bLong;

            uint attributes = pe.ReadU32(b + 0);
            uint nameField = pe.ReadU32(b + 4);   // DllNameRVA
            uint iatField = pe.ReadU32(b + 12);   // ImportAddressTableRVA
            uint intField = pe.ReadU32(b + 16);   // ImportNameTableRVA
            if (nameField == 0 && iatField == 0 && intField == 0) break;

            // Modern linkers set attribute bit 0 (dlattrRva): fields are RVAs.
            // Legacy VC6-era descriptors store absolute VAs instead.
            bool rvaBased = (attributes & 1) != 0;
            if (!TryFieldRva(pe, nameField, rvaBased, out uint nameRva) ||
                !TryFieldRva(pe, iatField, rvaBased, out uint iatRva) ||
                !TryFieldRva(pe, intField, rvaBased, out uint intRva))
                continue;

            string dll = nameRva != 0 ? pe.ReadAsciiZ(pe.RvaToOffset(nameRva)) : "?";
            ReadThunks(pe, dll, intRva, iatRva, sink);
        }
    }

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
    private static void ReadThunks(PeFile pe, string dll, uint nameThunkRva, uint iatRva, List<ImportedFunction> sink)
    {
        if (nameThunkRva == 0 || iatRva == 0) return;
        int intOff = pe.RvaToOffset(nameThunkRva);
        if (intOff < 0) return;

        // A well-formed INT is NUL-terminated. Without a cap, a malformed or truncated table
        // walks every pointer-sized slot to end-of-file, materialising one ImportedFunction
        // (plus its name string) per slot — millions of records, and an OOM on a large target,
        // all before the user has even started a trace.
        const int maxThunks = 65536;
        int ptr = pe.PointerSize;
        ulong ordinalFlag = pe.Is64Bit ? 0x8000_0000_0000_0000UL : 0x8000_0000UL;

        for (long i = 0, thunkOffset = intOff; i < maxThunks && thunkOffset + ptr <= pe.Length;
             i++, thunkOffset += ptr)
        {
            int thunkOff = (int)thunkOffset;
            ulong entry = pe.Is64Bit ? pe.ReadU64(thunkOff) : pe.ReadU32(thunkOff);
            if (entry == 0) break;

            ulong slotRva = (ulong)iatRva + (ulong)i * (uint)ptr;
            if (slotRva > uint.MaxValue) break;
            ulong iatVa = pe.RvaToVa((uint)slotRva);
            string fn;
            if ((entry & ordinalFlag) != 0)
            {
                fn = $"Ordinal_{entry & 0xFFFF}";
            }
            else
            {
                if (entry > uint.MaxValue) break;
                int byNameOff = pe.RvaToOffset((uint)entry);
                fn = byNameOff >= 0 ? pe.ReadAsciiZ(byNameOff + 2) : $"sub_{entry:X}";
                if (string.IsNullOrEmpty(fn)) fn = $"sub_{entry:X}";
            }
            sink.Add(new ImportedFunction(dll, fn, iatVa));
        }
    }
}
