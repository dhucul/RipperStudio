using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RipperStudio.Core.Ripping;

/// <summary>
/// A saved rip session: the loaded file plus every choice the user made, so a
/// multi-session reversing job can be put down and picked back up. Addresses are
/// stored as hex strings (no "0x") to keep the .rsproj file human-readable.
/// </summary>
public sealed class RipProject
{
    /// <summary>Schema version, for forward-compatible loads.</summary>
    public int Version { get; set; } = 1;

    /// <summary>Path to the target executable the rip was taken from.</summary>
    public string SourcePath { get; set; } = "";

    /// <summary>Start VA (canonical, hex).</summary>
    public string Start { get; set; } = "";

    /// <summary>Label given to the start point.</summary>
    public string Identifier { get; set; } = "Keygen";

    /// <summary>How addresses are typed in the UI: "Va" or "Rva" (cosmetic input mode).</summary>
    public string AddrMode { get; set; } = "Va";

    /// <summary>Call-following mode name (CallFollowMode): Recursive / NonRecursive / Selected.</summary>
    public string CallMode { get; set; } = "Recursive";

    /// <summary>Instruction cap (0 = no cap, the default).</summary>
    public int MaxInstructions { get; set; }

    /// <summary>Endpoint VAs (hex).</summary>
    public List<string> Endpoints { get; set; } = [];

    /// <summary>Inclusive "stop after" boundary VAs (hex).</summary>
    public List<string> StopAfter { get; set; } = [];

    /// <summary>Followed call-site VAs (hex) used in Selected mode.</summary>
    public List<string> FollowedCallSites { get; set; } = [];

    /// <summary>User data-reference classifications keyed by VA.</summary>
    public List<DataKindOverride> DataKinds { get; set; } = [];

    /// <summary>Repointed external stubs (endpoint/unfollowed call/branch VA -> chosen name).</summary>
    public List<SymbolRename> Renames { get; set; } = [];
}

/// <summary>One persisted data-reference classification (VA hex -> chosen kind).</summary>
public sealed class DataKindOverride
{
    public string Va { get; set; } = "";
    public DataRefKind Kind { get; set; }
}

/// <summary>One persisted repoint (external stub VA hex -> the name it was repointed to).</summary>
public sealed class SymbolRename
{
    public string Va { get; set; } = "";
    public string Name { get; set; } = "";
}

/// <summary>Reads/writes <see cref="RipProject"/> as indented JSON with string enums.</summary>
public static class RipProjectStore
{
    public const string Extension = ".rsproj";
    public const int CurrentVersion = 1;

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static void Save(string path, RipProject project)
    {
        Validate(project);
        AtomicFile.WriteAllText(path, JsonSerializer.Serialize(project, Options));
    }

    public static RipProject Load(string path)
    {
        var project = JsonSerializer.Deserialize<RipProject>(File.ReadAllText(path), Options)
                       ?? throw new InvalidDataException("Project file is empty or not valid JSON.");
        Validate(project);
        return project;
    }

    public static void Validate(RipProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (project.Version != CurrentVersion)
            throw new InvalidDataException(
                $"Unsupported project version {project.Version}; expected {CurrentVersion}.");
        if (string.IsNullOrWhiteSpace(project.SourcePath))
            throw new InvalidDataException("Project file has no source path.");
        if (string.IsNullOrWhiteSpace(project.Identifier))
            throw new InvalidDataException("Project identifier cannot be empty.");
        _ = ParseHexAddress(project.Start, "start address");

        if (!string.Equals(project.AddrMode, "Va", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(project.AddrMode, "Rva", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Unknown address mode '{project.AddrMode}'.");
        if (!Enum.TryParse(project.CallMode, ignoreCase: true, out CallFollowMode callMode) ||
            !Enum.IsDefined(callMode))
            throw new InvalidDataException($"Unknown call-follow mode '{project.CallMode}'.");
        if (project.MaxInstructions < 0)
            throw new InvalidDataException("Instruction cap cannot be negative.");

        if (project.Endpoints is null || project.StopAfter is null ||
            project.FollowedCallSites is null || project.DataKinds is null || project.Renames is null)
            throw new InvalidDataException("Project collections cannot be null.");

        ValidateUniqueAddresses(project.Endpoints, "endpoint");
        ValidateUniqueAddresses(project.StopAfter, "stop-after address");
        ValidateUniqueAddresses(project.FollowedCallSites, "followed call site");

        var dataAddresses = new HashSet<ulong>();
        foreach (var item in project.DataKinds)
        {
            if (item is null) throw new InvalidDataException("Data classification cannot be null.");
            ulong va = ParseHexAddress(item.Va, "data classification address");
            if (!dataAddresses.Add(va))
                throw new InvalidDataException($"Duplicate data classification address 0x{va:X}.");
            if (!Enum.IsDefined(item.Kind))
                throw new InvalidDataException($"Unknown data-reference kind '{item.Kind}'.");
        }

        var renameAddresses = new HashSet<ulong>();
        foreach (var item in project.Renames)
        {
            if (item is null) throw new InvalidDataException("Symbol rename cannot be null.");
            ulong va = ParseHexAddress(item.Va, "symbol rename address");
            if (!renameAddresses.Add(va))
                throw new InvalidDataException($"Duplicate symbol rename address 0x{va:X}.");
            if (!RipEngine.IsValidMasmIdentifier(item.Name))
                throw new InvalidDataException($"'{item.Name}' is not a valid MASM symbol name.");
        }
    }

    public static ulong ParseHexAddress(string? hex, string fieldName = "address")
    {
        string text = (hex ?? "").Trim();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) text = text[2..];
        else if (text.EndsWith("h", StringComparison.OrdinalIgnoreCase)) text = text[..^1];
        if (text.Length == 0 ||
            !ulong.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong value))
            throw new InvalidDataException($"Project {fieldName} '{hex}' is not valid hexadecimal.");
        return value;
    }

    private static void ValidateUniqueAddresses(IEnumerable<string> values, string fieldName)
    {
        var seen = new HashSet<ulong>();
        foreach (string? text in values)
        {
            ulong va = ParseHexAddress(text, fieldName);
            if (!seen.Add(va))
                throw new InvalidDataException($"Duplicate {fieldName} 0x{va:X}.");
        }
    }
}
