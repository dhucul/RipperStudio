namespace RipperStudio.Core.Pe;

/// <summary>IMAGE_FILE_HEADER.Machine values we care about.</summary>
public enum MachineType : ushort
{
    Unknown = 0,
    I386 = 0x014C,
    Amd64 = 0x8664,
    Arm64 = 0xAA64,
}

/// <summary>IMAGE_DIRECTORY_ENTRY_* indices into the data-directory array.</summary>
public enum DataDirectoryIndex
{
    Export = 0,
    Import = 1,
    Resource = 2,
    Exception = 3,
    Security = 4,
    BaseReloc = 5,
    Debug = 6,
    Tls = 9,
    LoadConfig = 10,
    Iat = 12,
    DelayImport = 13,
}

/// <summary>IMAGE_SCN_* section characteristic flags (subset).</summary>
[Flags]
public enum SectionCharacteristics : uint
{
    None = 0,
    ContainsCode = 0x00000020,
    ContainsInitializedData = 0x00000040,
    ContainsUninitializedData = 0x00000080,
    MemDiscardable = 0x02000000,
    MemExecute = 0x20000000,
    MemRead = 0x40000000,
    MemWrite = 0x80000000,
}
