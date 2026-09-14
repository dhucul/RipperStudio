using Iced.Intel;

namespace RipperStudio.Core.Ripping;

/// <summary>Everything the trace produced: code, labels, data refs and diagnostics.</summary>
public sealed class RipResult
{
    public required RipRequestSnapshot Request { get; init; }

    /// <summary>Ripped instructions, sorted by VA.</summary>
    public required IReadOnlyList<RippedInstruction> Instructions { get; init; }

    /// <summary>All labels (start / loc_ / sub_ / import / endpoint / data) keyed by VA.</summary>
    public required IReadOnlyDictionary<ulong, RipSymbol> Symbols { get; init; }

    /// <summary>Data locations the code points at, awaiting classification + dump.</summary>
    public required IReadOnlyList<DataReference> DataReferences { get; init; }

    /// <summary>Direct calls in the rip, with whether each was followed (for the call picker).</summary>
    public required IReadOnlyList<CallSiteInfo> CallSites { get; init; }

    /// <summary>Non-fatal notes (indirect jumps not followed, unmapped targets, caps hit…).</summary>
    public required IReadOnlyList<string> Warnings { get; init; }

    public ulong StartVa => Request.StartVa;
    public int InstructionCount => Instructions.Count;
    public ulong ByteSpan => Instructions.Count == 0
        ? 0
        : checked(Instructions[^1].Va - Instructions[0].Va + (ulong)Instructions[^1].Length);

    /// <summary>
    /// <see cref="Instructions"/> reordered for presentation into <b>control-flow order</b>:
    /// the entry routine reads top-to-bottom following its flow and ends at its <c>ret</c>,
    /// then each called sub is laid out after as its own block (also ending at a return).
    /// Plain VA order buries the entry among lower-addressed helpers and trails off on the
    /// highest-addressed block (often a jump thunk); this makes the rip read like a function.
    /// <para>
    /// The reorder unit is a <b>fall-through chain</b> — a maximal run of instructions joined
    /// by fall-through. The exporter checks actual successor addresses and emits explicit
    /// jumps when a gap or overlapping instruction stream breaks a sequential connection. <see cref="Instructions"/> itself stays in VA
    /// order: the byte export (contiguous blob + entry offset) and the VA-keyed navigation
    /// maps rely on that, so only the disassembly view and the .asm use this ordering.
    /// </para>
    /// </summary>
    public IReadOnlyList<RippedInstruction> InstructionsInFlowOrder()
    {
        var instrs = Instructions;
        int n = instrs.Count;
        if (n == 0) return instrs;

        // 1. Partition into fall-through chains. A chain breaks only where the previous
        //    instruction does NOT fall through to the next (a terminator, or a VA gap), so
        //    ordinary contiguous paths stay together. The exporter reconnects any remaining
        //    sequential edges, including overlapping instruction streams and excluded exits.
        var chainStart = new List<int>();   // first instruction index of each chain
        var chainOf = new int[n];           // chain id per instruction
        for (int i = 0; i < n; i++)
        {
            if (i == 0 || !FallsThroughTo(instrs[i - 1], instrs[i])) chainStart.Add(i);
            chainOf[i] = chainStart.Count - 1;
        }
        int chainCount = chainStart.Count;
        int ChainEnd(int c) => c + 1 < chainCount ? chainStart[c + 1] : n;

        var indexByVa = new Dictionary<ulong, int>(n);
        for (int i = 0; i < n; i++) indexByVa[instrs[i].Va] = i;
        int ChainAtVa(ulong va) => indexByVa.TryGetValue(va, out int idx) ? chainOf[idx] : -1;

        // Function starts: the entry plus every ripped call target (sub_).
        var functionStarts = new HashSet<ulong> { StartVa };
        foreach (var s in Symbols.Values)
            if (s.Kind == SymbolKind.Sub) functionStarts.Add(s.Va);

        // 2. Walk functions in call order (entry first); within each, a flow-following DFS
        //    over chains so the routine reads in execution order and ends at its return.
        var emitted = new bool[chainCount];
        var ordered = new List<RippedInstruction>(n);
        var functionQueue = new Queue<ulong>();
        var functionSeen = new HashSet<ulong>();
        void QueueFunction(ulong va) { if (functionSeen.Add(va)) functionQueue.Enqueue(va); }
        QueueFunction(StartVa);

        var stack = new Stack<int>();
        void EmitChain(int c)
        {
            int start = chainStart[c], end = ChainEnd(c);
            for (int i = start; i < end; i++) ordered.Add(instrs[i]);
        }

        while (functionQueue.Count > 0)
        {
            ulong fva = functionQueue.Dequeue();
            int fc = ChainAtVa(fva);
            if (fc < 0 || emitted[fc]) continue;
            stack.Clear();
            stack.Push(fc);
            while (stack.Count > 0)
            {
                int c = stack.Pop();
                if (emitted[c]) continue;
                emitted[c] = true;
                EmitChain(c);

                // Successors: the sequential continuation (a terminating jmp's target) is
                // visited first so the main path flows; conditional branch-offs follow.
                int primary = -1;
                var branchOff = new List<int>();
                int start = chainStart[c], end = ChainEnd(c);
                for (int i = start; i < end; i++)
                {
                    var ins = instrs[i].Instruction;
                    if (!IsDirectNear(ins)) continue;
                    ulong t = ins.NearBranchTarget;
                    switch (ins.FlowControl)
                    {
                        case FlowControl.Call:
                            if (functionStarts.Contains(t)) QueueFunction(t);
                            break;
                        case FlowControl.UnconditionalBranch:
                            if (functionStarts.Contains(t) && t != fva) QueueFunction(t);   // tail call
                            else { int u = ChainAtVa(t); if (u >= 0 && !emitted[u]) primary = u; }
                            break;
                        case FlowControl.ConditionalBranch:
                        case FlowControl.XbeginXabortXend:
                            if (functionStarts.Contains(t) && t != fva) QueueFunction(t);
                            else { int u = ChainAtVa(t); if (u >= 0 && !emitted[u]) branchOff.Add(u); }
                            break;
                    }
                }
                for (int k = branchOff.Count - 1; k >= 0; k--) stack.Push(branchOff[k]);
                if (primary >= 0) stack.Push(primary);   // popped first
            }
        }

        // 3. Defensive: any chain never reached by flow (e.g. only via a back-edge into its
        //    middle, or unreachable) is appended in VA order, so every instruction appears once.
        for (int c = 0; c < chainCount; c++)
            if (!emitted[c]) { emitted[c] = true; EmitChain(c); }

        return ordered;
    }

    /// <summary><paramref name="a"/> falls through to <paramref name="b"/>: b is a's next byte
    /// and a is a fall-through-type instruction (not a ret/jmp/indirect/int).</summary>
    private static bool FallsThroughTo(RippedInstruction a, RippedInstruction b) =>
        b.Va == a.Va + (ulong)a.Length &&
        InstructionFlow.HasFallThrough(a.Instruction);

    private static bool IsDirectNear(in Instruction ins) =>
        ins.Op0Kind is OpKind.NearBranch16 or OpKind.NearBranch32 or OpKind.NearBranch64;
}
