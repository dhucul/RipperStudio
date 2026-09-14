using System.Buffers.Binary;
using System.IO;
using RipperStudio.Core.Pe;

namespace RipperStudio.Core.Tests;

internal sealed class SyntheticPe : IDisposable
{
    private readonly string _path;

    private SyntheticPe(string path, PeFile pe)
    {
        _path = path;
        Pe = pe;
    }

    public PeFile Pe { get; }
    public string SourcePath => _path;
    public const ulong ImageBase = 0x0040_0000;

    public static SyntheticPe Create(
        ReadOnlySpan<byte> rawData,
        uint virtualSize = 0x100,
        uint declaredRawSize = 0x20,
        ushort sectionCount = 1,
        uint sectionRva = 0x1000,
        uint importDirectoryRva = 0,
        uint importDirectorySize = 0,
        bool x64 = false,
        ushort? machine = null)
    {
        const int peOffset = 0x80;
        const int optionalOffset = peOffset + 24;
        int optionalSize = x64 ? 0xF0 : 0xE0;
        int sectionOffset = optionalOffset + optionalSize;
        const int rawOffset = 0x200;
        int fileLength = Math.Max(rawOffset + rawData.Length, sectionOffset + 40);
        var image = new byte[fileLength];

        image[0] = (byte)'M';
        image[1] = (byte)'Z';
        WriteU32(image, 0x3C, peOffset);
        image[peOffset] = (byte)'P';
        image[peOffset + 1] = (byte)'E';
        WriteU16(image, peOffset + 4, machine ?? (ushort)(x64 ? 0x8664 : 0x14C));
        WriteU16(image, peOffset + 6, sectionCount);
        WriteU16(image, peOffset + 20, (ushort)optionalSize);
        WriteU16(image, peOffset + 22, 0x0102);

        WriteU16(image, optionalOffset, (ushort)(x64 ? 0x20B : 0x10B));
        WriteU32(image, optionalOffset + 16, sectionRva); // entry RVA
        if (x64) BinaryPrimitives.WriteUInt64LittleEndian(image.AsSpan(optionalOffset + 24), ImageBase);
        else WriteU32(image, optionalOffset + 28, (uint)ImageBase);
        WriteU32(image, optionalOffset + 32, 0x1000); // section alignment
        WriteU32(image, optionalOffset + 36, 0x200); // file alignment
        WriteU32(image, optionalOffset + 56, 0x2000); // size of image
        WriteU32(image, optionalOffset + 60, 0x200); // size of headers
        WriteU16(image, optionalOffset + 68, 3); // console subsystem
        int directoryBase = optionalOffset + (x64 ? 112 : 96);
        WriteU32(image, directoryBase - 4, 16);
        WriteU32(image, directoryBase + 8, importDirectoryRva);
        WriteU32(image, directoryBase + 12, importDirectorySize);

        image[sectionOffset] = (byte)'.';
        image[sectionOffset + 1] = (byte)'t';
        image[sectionOffset + 2] = (byte)'e';
        image[sectionOffset + 3] = (byte)'x';
        image[sectionOffset + 4] = (byte)'t';
        WriteU32(image, sectionOffset + 8, virtualSize);
        WriteU32(image, sectionOffset + 12, sectionRva);
        WriteU32(image, sectionOffset + 16, declaredRawSize);
        WriteU32(image, sectionOffset + 20, rawOffset);
        WriteU32(image, sectionOffset + 36, 0x6000_0020); // code/read/execute
        rawData.CopyTo(image.AsSpan(rawOffset));

        string path = Path.Combine(Path.GetTempPath(), $"ripperstudio-test-{Guid.NewGuid():N}.exe");
        File.WriteAllBytes(path, image);
        try
        {
            return new SyntheticPe(path, PeFile.Load(path));
        }
        catch
        {
            File.Delete(path);
            throw;
        }
    }

    public static string WriteInvalidSectionTable()
    {
        using var valid = Create([0xC3], declaredRawSize: 1);
        byte[] image = File.ReadAllBytes(valid._path);
        WriteU16(image, 0x80 + 6, 100);
        string path = Path.Combine(Path.GetTempPath(), $"ripperstudio-invalid-{Guid.NewGuid():N}.exe");
        File.WriteAllBytes(path, image);
        return path;
    }

    public static string WriteRawSectionPastEnd()
    {
        using var valid = Create([0xC3], declaredRawSize: 1);
        byte[] image = File.ReadAllBytes(valid._path);
        const int sectionOffset = 0x80 + 24 + 0xE0;
        WriteU32(image, sectionOffset + 16, 0x100);
        string path = Path.Combine(Path.GetTempPath(), $"ripperstudio-invalid-{Guid.NewGuid():N}.exe");
        File.WriteAllBytes(path, image);
        return path;
    }

    public static string WriteTruncatedOptionalHeader()
    {
        using var valid = Create([0xC3], declaredRawSize: 1);
        byte[] image = File.ReadAllBytes(valid._path);
        WriteU16(image, 0x80 + 20, 0x40);
        string path = Path.Combine(Path.GetTempPath(), $"ripperstudio-invalid-{Guid.NewGuid():N}.exe");
        File.WriteAllBytes(path, image);
        return path;
    }

    private static void WriteU16(byte[] image, int offset, ushort value) =>
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(offset, 2), value);

    private static void WriteU32(byte[] image, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(offset, 4), value);

    public void Dispose()
    {
        Pe.Dispose();
        File.Delete(_path);
    }
}
