using System.Threading;
using Iced.Intel;
using RipperStudio.Core.Pe;

namespace RipperStudio.Core.Ripping;

/// <summary>
/// Traces a routine by following its control flow from a start VA, stopping at
/// returns and at user-declared endpoints, and collecting the data it touches.
/// This is the modern equivalent of Ripper Studio's "Start trace": it disassembles
/// only the code reachable from the start, labels every branch/call target, and
/// surfaces data references for you to classify.
/// </summary>
public sealed class RipEngine
{
    private readonly PeFile _pe;
    private readonly ImportTable _imports;

    public RipEngine(PeFile pe, ImportTable imports)
    {
        _pe = pe;
        _imports = imports;
    }

    public RipResult Trace(RipRequest input, CancellationToken token = default)
    {
        var request = new RipRequestSnapshot(input);
        var endpointVas = new Dictionary<ulong, Endpoint>();
        foreach (var endpoint in request.Endpoints)
            endpointVas[endpoint.Va] = endpoint; // public callers may provide duplicates; last definition wins
        var warnings = new List<string>();

        // VA -> decoded instruction (the ripped code set).
        var code = new SortedDictionary<ulong, RippedInstruction>();
        var branchTargets = new HashSet<ulong>();   // internal jump targets -> loc_
        var calledSubs = new HashSet<ulong>();       // internal call targets -> sub_
        var importHits = new HashSet<ulong>();        // IAT slot VAs referenced
        var endpointHits = new HashSet<ulong>();      // endpoint VAs referenced
        var unfollowedTargets = new HashSet<ulong>(); // internal call targets left unripped -> extern
        var rawDataRefs = new List<(ulong From, ulong Target, bool ViaMem, int Width)>();

        // One decoder for the whole trace, fed from a repositionable reader over the image,
        // instead of allocating a Decoder + 16-byte window array per instruction. The worklist
        // jumps around non-contiguously, so before each Decode we just point the reader at the
        // VA's file offset and set the decoder's IP — no per-instruction allocation.
        var reader = new PeWindowReader(_pe);
        var decoder = Decoder.Create(_pe.Bitness, reader, DecoderOptions.None);

        var worklist = new Stack<ulong>();
        var queued = new HashSet<ulong>();
        void Enqueue(ulong va)
        {
            if (queued.Add(va)) worklist.Push(va);
        }
        Enqueue(request.StartVa);

        while (worklist.Count > 0)
        {
            if (token.IsCancellationRequested)
            {
                warnings.Add($"Rip stopped by user — partial result ({code.Count} instructions).");
                break;
            }

            // MaxInstructions <= 0 means no cap: the trace still terminates because every VA
            // is decoded at most once (bounded by the reachable code), it just rips it all.
            if (request.MaxInstructions > 0 && code.Count >= request.MaxInstructions)
            {
                warnings.Add($"Instruction cap ({request.MaxInstructions}) reached — rip may be incomplete.");
                break;
            }

            ulong va = worklist.Pop();
            if (code.ContainsKey(va)) continue;
            if (endpointVas.ContainsKey(va)) continue; // never decode inside an endpoint

            if (!_pe.IsMappedVa(va) || !_pe.IsExecutableVa(va))
            {
                warnings.Add($"Skipped 0x{va:X}: not in an executable, file-backed section.");
                continue;
            }

            reader.SetWindow(va);
            decoder.IP = va;
            decoder.Decode(out var instr);
            if (instr.IsInvalid || instr.Length == 0)
            {
                warnings.Add($"Could not decode instruction at 0x{va:X}; stopping that path.");
                continue;
            }

            code[va] = new RippedInstruction(_pe, instr);
            CollectDataRefs(instr, rawDataRefs, importHits);

            // "Stop after" (inclusive boundary): include this instruction but don't follow its
            // successors, ending the path right after it. A direct call/branch target is still
            // recorded so the emitted call/jmp names a defined symbol (sub_/loc_ if reached
            // some other way, else an external stub) rather than a bare address.
            if (request.StopAfter.Contains(va))
            {
                RecordStopAfterTarget(instr, endpointVas, endpointHits, branchTargets, calledSubs);
                continue;
            }

            FollowFlow(instr, request, endpointVas, endpointHits, branchTargets,
                       calledSubs, unfollowedTargets, importHits, warnings, Enqueue);
        }

        var instructions = code.Values.ToList();
        // Name every direct target independently of the traversal policy. Also retain
        // sequential exits: emission must reconnect these edges after laying out blocks.
        for (int i = 0; i < instructions.Count; i++)
        {
            var ins = instructions[i].Instruction;
            RecordStopAfterTarget(ins, endpointVas, endpointHits, branchTargets, calledSubs);
            if (!InstructionFlow.HasFallThrough(ins)) continue;
            ulong next = ins.NextIP;
            if (i + 1 < instructions.Count && instructions[i + 1].Va == next) continue;
            if (endpointVas.ContainsKey(next)) endpointHits.Add(next);
            else branchTargets.Add(next);
            if (!code.ContainsKey(next))
                warnings.Add($"Fall-through from 0x{ins.IP:X} to 0x{next:X} leaves the rip; an external jump will be emitted.");
        }
        foreach (var reference in rawDataRefs)
            if (code.ContainsKey(reference.Target)) branchTargets.Add(reference.Target);
        var symbols = BuildSymbols(request, instructions, branchTargets, calledSubs,
                                   unfollowedTargets, importHits, endpointHits, endpointVas);
        var dataRefs = BuildDataReferences(rawDataRefs, code, symbols);
        var callSites = BuildCallSites(request, instructions, endpointVas);

        return new RipResult
        {
            Request = request,
            Instructions = instructions,
            Symbols = symbols,
            DataReferences = dataRefs,
            CallSites = callSites,
            Warnings = warnings,
        };
    }

    /// <summary>Queue successors of <paramref name="instr"/> and note any boundary it crosses.</summary>
    private void FollowFlow(
        in Instruction instr, RipRequestSnapshot req,
        IReadOnlyDictionary<ulong, Endpoint> endpoints, HashSet<ulong> endpointHits,
        HashSet<ulong> branchTargets, HashSet<ulong> calledSubs, HashSet<ulong> unfollowedTargets,
        HashSet<ulong> importHits, List<string> warnings, Action<ulong> enqueue)
    {
        ulong fallThrough = instr.IP + (ulong)instr.Length;

        // Only a NEAR branch carries a statically resolvable target. Iced reports a far
        // branch (jmp/call ptr16:32) as UnconditionalBranch/Call too, but NearBranchTarget
        // yields 0 for it — which would queue VA 0 and mint a bogus extern loc_0 stub.
        bool nearTarget = IsNearBranch(instr);

        switch (instr.FlowControl)
        {
            case FlowControl.Interrupt when instr.Mnemonic == Mnemonic.Into:
            case FlowControl.Next:
            case FlowControl.IndirectCall: // call [reg]/[import]: returns, so keep going
                enqueue(fallThrough);
                break;

            case FlowControl.Call:
            {
                if (!nearTarget) { enqueue(fallThrough); break; } // far call: returns, can't follow
                ulong target = instr.NearBranchTarget;
                if (endpoints.ContainsKey(target)) endpointHits.Add(target);
                else if (_pe.IsExecutableVa(target) && _pe.IsMappedVa(target))
                {
                    if (ShouldFollow(req, instr.IP)) { calledSubs.Add(target); enqueue(target); }
                    else unfollowedTargets.Add(target); // becomes an extern sub_ stub
                }
                enqueue(fallThrough); // calls return
                break;
            }

            case FlowControl.ConditionalBranch:
            {
                if (!nearTarget) { enqueue(fallThrough); break; }
                ulong target = instr.NearBranchTarget;
                if (endpoints.ContainsKey(target)) endpointHits.Add(target);
                else { branchTargets.Add(target); enqueue(target); }
                enqueue(fallThrough);
                break;
            }

            case FlowControl.UnconditionalBranch:
            {
                if (!nearTarget) break; // far jmp: no resolvable target and no fall-through
                ulong target = instr.NearBranchTarget;
                if (endpoints.ContainsKey(target)) endpointHits.Add(target);
                else { branchTargets.Add(target); enqueue(target); }
                break; // no fall-through
            }

            case FlowControl.IndirectBranch:
                if (!IsImportTransfer(instr))
                    warnings.Add($"Unresolved indirect jump at 0x{instr.IP:X}; destination code/data may be missing.");
                break;

            case FlowControl.XbeginXabortXend:
                if (instr.Mnemonic == Mnemonic.Xbegin && nearTarget)
                {
                    ulong target = instr.NearBranchTarget;
                    if (endpoints.ContainsKey(target)) endpointHits.Add(target);
                    else { branchTargets.Add(target); enqueue(target); }
                    enqueue(fallThrough);
                }
                else if (instr.Mnemonic == Mnemonic.Xend) enqueue(fallThrough);
                else warnings.Add($"Transaction abort at 0x{instr.IP:X} returns to its active XBEGIN; verify that transaction context is included.");
                break;

            case FlowControl.Return:
            case FlowControl.Interrupt:
            case FlowControl.Exception:
                break; // path ends here
            default:
                warnings.Add($"Unhandled control flow {instr.FlowControl} at 0x{instr.IP:X}; trace is incomplete.");
                break;
        }
    }

    /// <summary>For a "stop after" instruction (included, but its successors are not followed),
    /// record any direct call/branch target so the emitted call/jmp still names a defined symbol
    /// — without enqueuing it. The symbol machinery turns it into a sub_/loc_ if it was reached
    /// some other way, otherwise an external stub.</summary>
    private void RecordStopAfterTarget(
        in Instruction instr, IReadOnlyDictionary<ulong, Endpoint> endpoints,
        HashSet<ulong> endpointHits, HashSet<ulong> branchTargets, HashSet<ulong> calledSubs)
    {
        if (!IsNearBranch(instr)) return;
        ulong target = instr.NearBranchTarget;
        if (endpoints.ContainsKey(target)) { endpointHits.Add(target); return; }
        switch (instr.FlowControl)
        {
            case FlowControl.Call:
                calledSubs.Add(target);
                break;
            case FlowControl.ConditionalBranch:
            case FlowControl.UnconditionalBranch:
            case FlowControl.XbeginXabortXend:
                branchTargets.Add(target);
                break;
        }
    }

    private bool IsImportTransfer(in Instruction ins)
    {
        if (ins.Op0Kind != OpKind.Memory || InstructionFlow.UsesSegmentBase(ins)) return false;
        if (ins.IsIPRelativeMemoryOperand) return _imports.ByIatVa.ContainsKey(ins.IPRelativeMemoryAddress);
        return ins.MemoryBase == Register.None && ins.MemoryIndex == Register.None &&
            _imports.ByIatVa.ContainsKey(ins.MemoryDisplacement64);
    }

    /// <summary>Find addresses an instruction references as data (memory operands / pushed offsets).</summary>
    private void CollectDataRefs(
        in Instruction instr,
        List<(ulong From, ulong Target, bool ViaMem, int Width)> sink,
        HashSet<ulong> importHits)
    {
        for (int i = 0; i < instr.OpCount; i++)
        {
            var kind = instr.GetOpKind(i);
            if (kind == OpKind.Memory)
            {
                if (InstructionFlow.UsesSegmentBase(instr)) continue;
                ulong addr;
                if (instr.IsIPRelativeMemoryOperand)
                    addr = instr.IPRelativeMemoryAddress;
                else if (instr.MemoryBase == Register.None && instr.MemoryIndex == Register.None)
                    addr = instr.MemoryDisplacement64;
                else
                    continue; // base/index present -> dynamic address, can't resolve

                if (_imports.ByIatVa.ContainsKey(addr)) { importHits.Add(addr); continue; }
                if (_pe.IsImageVa(addr)) sink.Add((instr.IP, addr, true, instr.Mnemonic == Mnemonic.Lea ? 0 : instr.MemorySize.GetSize()));
            }
            else if (IsImmediate(kind))
            {
                ulong val = instr.GetImmediate(i);
                // Only treat an immediate as an offset if it lands in real, non-code data.
                if (_imports.ByIatVa.ContainsKey(val)) { importHits.Add(val); continue; }
                if (_pe.IsImageVa(val) && !_pe.IsExecutableVa(val))
                    sink.Add((instr.IP, val, false, 0));
            }
        }
    }

    private static bool IsImmediate(OpKind kind) => kind is
        OpKind.Immediate8 or OpKind.Immediate8_2nd or OpKind.Immediate16 or
        OpKind.Immediate32 or OpKind.Immediate64 or OpKind.Immediate8to16 or
        OpKind.Immediate8to32 or OpKind.Immediate8to64 or OpKind.Immediate32to64;

    /// <summary>Whether the call instruction at <paramref name="siteVa"/> should be recursed into.</summary>
    private static bool ShouldFollow(RipRequestSnapshot req, ulong siteVa) => req.CallMode switch
    {
        CallFollowMode.Recursive => true,
        CallFollowMode.NonRecursive => false,
        CallFollowMode.Selected => req.FollowedCallSites.Contains(siteVa),
        _ => true,
    };

    /// <summary>True when operand 0 is a near branch, i.e. <c>NearBranchTarget</c> is meaningful.
    /// Iced returns 0 from that property for every other operand kind (notably far branches).</summary>
    private static bool IsNearBranch(in Instruction instr) =>
        instr.Op0Kind is OpKind.NearBranch16 or OpKind.NearBranch32 or OpKind.NearBranch64;

    private static bool IsDirectCall(in Instruction instr) =>
        instr.FlowControl == FlowControl.Call && IsNearBranch(instr);

    /// <summary>List every direct call in the rip with whether this trace followed it.</summary>
    private List<CallSiteInfo> BuildCallSites(
        RipRequestSnapshot req, List<RippedInstruction> instructions,
        IReadOnlyDictionary<ulong, Endpoint> endpoints)
    {
        var sites = new List<CallSiteInfo>();
        var codeVas = instructions.Select(i => i.Va).ToHashSet();
        foreach (var insn in instructions)
        {
            if (!IsDirectCall(insn.Instruction)) continue;
            ulong target = insn.Instruction.NearBranchTarget;
            bool isEndpoint = endpoints.ContainsKey(target);
            bool isInternal = !isEndpoint && _pe.IsExecutableVa(target) && _pe.IsMappedVa(target);
            bool followed = isInternal && ShouldFollow(req, insn.Va) && codeVas.Contains(target);
            sites.Add(new CallSiteInfo(insn.Va, target, isInternal, isEndpoint, followed));
        }
        return sites;
    }

    private Dictionary<ulong, RipSymbol> BuildSymbols(
        RipRequestSnapshot req, List<RippedInstruction> instructions,
        HashSet<ulong> branchTargets, HashSet<ulong> calledSubs, HashSet<ulong> unfollowedTargets,
        HashSet<ulong> importHits, HashSet<ulong> endpointHits,
        IReadOnlyDictionary<ulong, Endpoint> endpoints)
    {
        var codeVas = new HashSet<ulong>(instructions.Select(x => x.Va));
        var symbols = new Dictionary<ulong, RipSymbol>();

        // External names may intentionally be shared (two stubs repointed to one import).
        // Reserve them before allocating code labels so a user entry label can never shadow one.
        var usedCodeNames = new HashSet<string>(MasmReserved.Words, StringComparer.OrdinalIgnoreCase);
        void ReserveExternal(string name) => usedCodeNames.Add(MasmIdentifier(name));
        foreach (var va in calledSubs.Where(va => va != req.StartVa && !codeVas.Contains(va)))
            ReserveExternal(Renamed(req, va, $"sub_{va:X}"));
        foreach (var va in unfollowedTargets.Where(va => !codeVas.Contains(va)))
            ReserveExternal(Renamed(req, va, $"sub_{va:X}"));
        foreach (var va in branchTargets.Where(va => va != req.StartVa && !codeVas.Contains(va)))
            ReserveExternal(Renamed(req, va, $"loc_{va:X}"));
        foreach (var va in importHits)
            if (_imports.ByIatVa.TryGetValue(va, out var imported)) ReserveExternal(imported.Symbol);
        foreach (var va in endpointHits)
            ReserveExternal(Renamed(req, va, endpoints[va].Name ?? $"endpoint_{va:X}"));

        string CodeName(string requested, ulong va)
        {
            string baseName = MasmIdentifier(requested);
            string candidate = baseName;
            for (int suffix = 0; !usedCodeNames.Add(candidate); suffix++)
                candidate = $"{baseName}_{va:X}_{suffix}";
            return candidate;
        }

        static string ExternalName(string requested) => MasmIdentifier(requested);

        symbols[req.StartVa] =
            new RipSymbol(req.StartVa, CodeName(req.Identifier, req.StartVa), SymbolKind.Start);

        foreach (var va in calledSubs)
            if (va != req.StartVa && codeVas.Contains(va))
                symbols.TryAdd(va, new RipSymbol(va, CodeName($"sub_{va:X}", va), SymbolKind.Sub));

        // Followed call targets that fell outside the ripped set (beyond the cap): external
        // sub_ stubs, same as deliberately-unfollowed calls — otherwise "call <addr>" has no
        // label (MASM A2076).
        foreach (var va in calledSubs)
            if (va != req.StartVa && !codeVas.Contains(va) && !symbols.ContainsKey(va))
                symbols.TryAdd(va, new RipSymbol(
                    va, ExternalName(Renamed(req, va, $"sub_{va:X}")), SymbolKind.UnfollowedCall));

        foreach (var va in branchTargets)
            if (va != req.StartVa && codeVas.Contains(va))
                symbols.TryAdd(va, new RipSymbol(va, CodeName($"loc_{va:X}", va), SymbolKind.Loc));

        // Internal calls that were deliberately not followed: external sub_ stubs.
        foreach (var va in unfollowedTargets)
            if (!codeVas.Contains(va))
                symbols.TryAdd(va, new RipSymbol(
                    va, ExternalName(Renamed(req, va, $"sub_{va:X}")), SymbolKind.UnfollowedCall));

        // Branch targets that fell outside the ripped set (beyond the instruction cap, or
        // an unmapped/undecoded path): emit external loc_ stubs so the jump still names a
        // defined symbol and the rip assembles, instead of a bare address (MASM A2076).
        foreach (var va in branchTargets)
            if (va != req.StartVa && !codeVas.Contains(va) && !symbols.ContainsKey(va))
                symbols.TryAdd(va, new RipSymbol(
                    va, ExternalName(Renamed(req, va, $"loc_{va:X}")), SymbolKind.ExternBranch));

        foreach (var va in importHits)
            if (_imports.ByIatVa.TryGetValue(va, out var fn))
                symbols.TryAdd(va, new RipSymbol(va, ExternalName(fn.Symbol), SymbolKind.Import));

        foreach (var va in endpointHits)
        {
            string name = ExternalName(Renamed(req, va, endpoints[va].Name ?? $"endpoint_{va:X}"));
            symbols.TryAdd(va, new RipSymbol(va, name, SymbolKind.Endpoint));
        }

        return symbols;
    }

    /// <summary>
    /// Sanitise a user identifier into a valid MASM label: ASCII letters/digits/underscore,
    /// no leading digit, never empty. Used for the start symbol so the emitted <c>public</c>
    /// and label can't be broken by spaces or punctuation the user typed.
    /// </summary>
    public static string MasmIdentifier(string s)
    {
        s = (s ?? "").Trim();
        if (s.Length == 0) return "Keygen";
        var chars = s.Select(c =>
            c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9')
                or '_' or '@' or '$' or '?' ? c : '_').ToArray();
        string r = new string(chars);
        if (r[0] is >= '0' and <= '9') r = "_" + r;
        if (MasmReserved.IsReserved(r)) r = "_" + r;
        return r;
    }

    /// <summary>True when a user-supplied name is already a safe, non-reserved MASM identifier.</summary>
    public static bool IsValidMasmIdentifier(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        string trimmed = name.Trim();
        return string.Equals(trimmed, name, StringComparison.Ordinal) &&
               string.Equals(MasmIdentifier(trimmed), trimmed, StringComparison.Ordinal);
    }

    /// <summary>The user's repoint name for <paramref name="va"/>, else <paramref name="fallback"/>.</summary>
    private static string Renamed(RipRequestSnapshot req, ulong va, string fallback) =>
        req.SymbolRenames.TryGetValue(va, out var name) && !string.IsNullOrWhiteSpace(name)
            ? name.Trim()
            : fallback;

    private List<DataReference> BuildDataReferences(
        List<(ulong From, ulong Target, bool ViaMem, int Width)> raw,
        SortedDictionary<ulong, RippedInstruction> code,
        Dictionary<ulong, RipSymbol> symbols)
    {
        var byVa = new Dictionary<ulong, DataReference>();
        // Membership set per datum: a hot datum (format string, jump-table base) can be
        // referenced thousands of times, and a List.Contains scan per hit is quadratic.
        var seenFrom = new Dictionary<ulong, HashSet<ulong>>();
        foreach (var (from, target, viaMem, width) in raw)
        {
            // Anything that turned out to be code or an already-named symbol isn't data.
            if (code.ContainsKey(target) || symbols.ContainsKey(target)) continue;
            if (_pe.IsExecutableVa(target) && !viaMem) continue;

            if (!byVa.TryGetValue(target, out var dr))
            {
                dr = new DataReference(_pe, target, SuggestKind(target), viaMem);
                byVa[target] = dr;
                seenFrom[target] = [];
            }
            dr.MinimumByteCount = Math.Max(dr.MinimumByteCount, width);
            // ReferencedFrom keeps first-seen order; the set only answers "already listed?".
            if (seenFrom[target].Add(from)) dr.ReferencedFrom.Add(from);
        }
        foreach (var d in byVa.Values)
        {
            bool text = d.Kind is DataRefKind.String or DataRefKind.WideString;
            if (text && d.HasCompleteTextStorage()) continue;
            if (d.MinimumByteCount <= 4 && _pe.IsImageRangeVa(d.Va, 4))
                d.Kind = DataRefKind.Dword;
            else if (d.MinimumByteCount <= 8 && _pe.IsImageRangeVa(d.Va, 8))
                d.Kind = DataRefKind.Qword;
            else
            {
                d.Kind = DataRefKind.Bytes;
                d.ByteCount = _pe.IsImageRangeVa(d.Va, 16) ? Math.Max(16, d.MinimumByteCount)
                    : Math.Max(1, d.MinimumByteCount);
            }
        }
        return byVa.Values.OrderBy(d => d.Va).ToList();
    }

    /// <summary>Guess String / WideString / Dword the way Ripper Studio pre-selects the radio button.</summary>
    private DataRefKind SuggestKind(ulong va)
    {
        var bytes = _pe.ReadBytesAtVa(va, 16);
        if (bytes.Length >= 2 && LooksLikePrintable(bytes))
            return DataRefKind.String;
        if (bytes.Length >= 6 && LooksLikeWide(bytes))
            return DataRefKind.WideString;
        return DataRefKind.Dword;
    }

    private static bool LooksLikePrintable(byte[] b)
    {
        int printable = 0, checked_ = 0;
        foreach (byte x in b)
        {
            if (x == 0) break;
            checked_++;
            if (x >= 0x20 && x < 0x7F) printable++;
        }
        return checked_ >= 2 && printable == checked_;
    }

    /// <summary>UTF-16LE printable-ASCII pattern (c,0,c,0,…) of at least 3 chars before the wide NUL.</summary>
    private static bool LooksLikeWide(byte[] b)
    {
        int chars = 0;
        for (int i = 0; i + 1 < b.Length; i += 2)
        {
            byte lo = b[i], hi = b[i + 1];
            if (lo == 0 && hi == 0) break;                       // wide NUL terminator
            if (hi != 0 || lo < 0x20 || lo > 0x7E) return false; // not a printable ASCII-range wide char
            chars++;
        }
        return chars >= 3;
    }

    /// <summary>
    /// A reusable Iced <see cref="CodeReader"/> over the image, repositioned per instruction via
    /// <see cref="SetWindow"/>. Each window is capped at the longest possible x86/x64 instruction
    /// (15 bytes; 16 to match the fixed read) and clamped to the current section's file-backed
    /// extent, so decoding and later byte reads use the same address window. A single instance is created once per trace (single-threaded use).
    /// </summary>
    private sealed class PeWindowReader(PeFile pe) : CodeReader
    {
        private const int WindowSize = 16;
        private int _pos;
        private int _end;

        /// <summary>Point the reader at the instruction starting at <paramref name="va"/>.</summary>
        public void SetWindow(ulong va)
        {
            _pos = pe.VaToOffset(va);
            _end = _pos + Math.Min(WindowSize, pe.FileBackedBytesAvailable(va));
        }

        public override int ReadByte() => _pos < _end ? pe.ReadByteAt(_pos++) : -1;
    }
}
