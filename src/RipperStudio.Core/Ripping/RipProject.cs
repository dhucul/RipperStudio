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

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static void Save(string path, RipProject project) =>
        File.WriteAllText(path, JsonSerializer.Serialize(project, Options));

    public static RipProject Load(string path)
    {
        var project = JsonSerializer.Deserialize<RipProject>(File.ReadAllText(path), Options)
                      ?? throw new InvalidDataException("Project file is empty or not valid JSON.");
        if (string.IsNullOrWhiteSpace(project.SourcePath))
            throw new InvalidDataException("Project file has no source path.");
        return project;
    }
}
