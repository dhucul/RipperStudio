using System.Collections.Frozen;

namespace RipperStudio.Core.Ripping;

/// <summary>A boundary address the trace must not step into (Ripper Studio "Endpoint").</summary>
/// <param name="Va">Address to stop at, e.g. the original sprintf at 0x467AB4.</param>
/// <param name="Name">Label emitted in place of the address; you swap the call later (e.g. wsprintfA).</param>
public sealed record Endpoint(ulong Va, string? Name = null)
{
    public string Display => Name is null ? $"0x{Va:X}" : $"0x{Va:X}  ({Name})";
}

/// <summary>How direct internal calls are handled during a trace.</summary>
public enum CallFollowMode
{
    /// <summary>Follow every internal call, transitively (rip all helper subs).</summary>
    Recursive,
    /// <summary>Follow no calls — rip only the start routine; calls become external stubs.</summary>
    NonRecursive,
    /// <summary>Follow only the call sites listed in <see cref="RipRequest.FollowedCallSites"/>.</summary>
    Selected,
}

/// <summary>Inputs for a rip: where to start, what to call it, and how far to follow.</summary>
public sealed class RipRequest
{
    /// <summary>Start of the routine to rip, e.g. 0x407B47.</summary>
    public ulong StartVa { get; set; }

    /// <summary>Label the start point receives — used to call the rip from your keygen.</summary>
    public string Identifier { get; set; } = "Keygen";

    /// <summary>Addresses the trace treats as external boundaries.</summary>
    public List<Endpoint> Endpoints { get; } = [];

    /// <summary>Inclusive "stop after" boundaries: the instruction at each VA is decoded and
    /// INCLUDED, but the trace does not follow its successors, so a path ends right after it.
    /// Contrast with an <see cref="Endpoint"/>, which is exclusive — never decoded at all.
    /// Use this to cap a rip at a known last instruction (e.g. a function's <c>ret</c>).</summary>
    public HashSet<ulong> StopAfter { get; } = [];

    /// <summary>Whether/how direct internal calls are recursed into.</summary>
    public CallFollowMode CallMode { get; set; } = CallFollowMode.Recursive;

    /// <summary>
    /// Call-instruction VAs (sites) to follow when <see cref="CallMode"/> is
    /// <see cref="CallFollowMode.Selected"/>. A site not listed here is left as an
    /// external stub even though its target is internal code.
    /// </summary>
    public HashSet<ulong> FollowedCallSites { get; } = [];

    /// <summary>Optional cap on the number of instructions ripped. 0 (or negative) means
    /// no cap — rip everything reachable from the start, which is the default. Set a
    /// positive value to bound a runaway trace.</summary>
    public int MaxInstructions { get; set; }

    /// <summary>
    /// Repointing: maps an external stub's VA (endpoint / unfollowed call / out-of-rip
    /// branch) to a name the user chose — typically an import like <c>wsprintfA</c>. The
    /// name replaces the auto stub everywhere (call/jump sites and the externdef), which
    /// is the original tutorial's step 7 done in the tool instead of by hand.
    /// </summary>
    public Dictionary<ulong, string> SymbolRenames { get; } = [];
}

/// <summary>A direct call found in the ripped code, for the per-call follow picker.</summary>
/// <param name="SiteVa">VA of the call instruction.</param>
/// <param name="TargetVa">VA it calls.</param>
/// <param name="IsInternal">Target is mapped executable code that could be ripped.</param>
/// <param name="IsEndpoint">Target is a user-declared endpoint.</param>
/// <param name="Followed">Whether this trace actually ripped the target.</param>
public sealed record CallSiteInfo(ulong SiteVa, ulong TargetVa, bool IsInternal, bool IsEndpoint, bool Followed);

/// <summary>Immutable inputs owned by a completed result, independent of the caller's builder.</summary>
public sealed class RipRequestSnapshot
{
    public RipRequestSnapshot(RipRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        StartVa = request.StartVa;
        Identifier = string.IsNullOrWhiteSpace(request.Identifier) ? "Keygen" : request.Identifier;
        if (!Enum.IsDefined(request.CallMode))
            throw new ArgumentOutOfRangeException(nameof(request.CallMode));
        CallMode = request.CallMode;
        MaxInstructions = request.MaxInstructions;
        var endpoints = request.Endpoints.ToArray();
        if (Array.IndexOf(endpoints, null) >= 0)
            throw new ArgumentException("Endpoints cannot contain null.", nameof(request));
        Endpoints = Array.AsReadOnly(endpoints);
        StopAfter = request.StopAfter.ToFrozenSet();
        FollowedCallSites = request.FollowedCallSites.ToFrozenSet();
        SymbolRenames = request.SymbolRenames.ToFrozenDictionary();
    }

    public ulong StartVa { get; }
    public string Identifier { get; }
    public CallFollowMode CallMode { get; }
    public int MaxInstructions { get; }
    public IReadOnlyList<Endpoint> Endpoints { get; }
    public IReadOnlySet<ulong> StopAfter { get; }
    public IReadOnlySet<ulong> FollowedCallSites { get; }
    public IReadOnlyDictionary<ulong, string> SymbolRenames { get; }
    public static implicit operator RipRequestSnapshot(RipRequest request) => new(request);
}
