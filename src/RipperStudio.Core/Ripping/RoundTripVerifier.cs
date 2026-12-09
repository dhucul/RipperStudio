using Iced.Intel;

namespace RipperStudio.Core.Ripping;

/// <summary>One ripped instruction whose re-encoding didn't reproduce its original bytes.</summary>
public sealed record RoundTripMismatch(ulong Va, string Original, string Reencoded, string? Error);

/// <summary>Outcome of re-encoding every ripped instruction and comparing to the original bytes.</summary>
public sealed record RoundTripResult(int Total, int Identical, IReadOnlyList<RoundTripMismatch> Mismatches)
{
    public bool AllIdentical => Mismatches.Count == 0;
    public double Percent => Total == 0 ? 100.0 : 100.0 * Identical / Total;
}

/// <summary>
/// Round-trip byte-identity check for a ripped function. The rip already decoded each
/// instruction; this re-ENCODES each one (Iced) at its original address and compares the
/// bytes to the original. If every instruction reproduces its bytes, the ripped disassembly
/// is a byte-faithful representation of the function.
///
/// Mismatches are instructions the encoder renders in a different (semantically equivalent)
/// form — e.g. a redundant prefix or a non-canonical encoding in the original — not a rip
/// error, but worth surfacing. This is a pure byte comparison; it deliberately does NOT go
/// through MASM, whose output differs by design (the exporter drops short/near hints and
/// emits relocations so the rip stays repointable).
/// </summary>
public static class RoundTripVerifier
{
    public static RoundTripResult Verify(RipResult rip, int bitness, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (rip.InstructionCount == 0)
            throw new InvalidOperationException("Cannot verify an empty trace.");
        var writer = new ByteListWriter();
        var encoder = Encoder.Create(bitness, writer);
        var mismatches = new List<RoundTripMismatch>();
        int identical = 0;

        foreach (var insn in rip.Instructions)
        {
            token.ThrowIfCancellationRequested();
            writer.Reset();
            byte[] original = insn.Bytes;
            if (!encoder.TryEncode(insn.Instruction, insn.Va, out _, out string? error))
            {
                mismatches.Add(new RoundTripMismatch(insn.Va, Hex(original), "", error ?? "encode failed"));
                continue;
            }

            byte[] reencoded = writer.ToArray();
            if (original.AsSpan().SequenceEqual(reencoded)) identical++;
            else mismatches.Add(new RoundTripMismatch(insn.Va, Hex(original), Hex(reencoded), null));
        }

        return new RoundTripResult(rip.InstructionCount, identical, mismatches);
    }

    private static string Hex(byte[] b) => Convert.ToHexString(b);

    /// <summary>A CodeWriter that collects the encoder's bytes into a reusable buffer.</summary>
    private sealed class ByteListWriter : CodeWriter
    {
        private readonly List<byte> _bytes = [];
        public override void WriteByte(byte value) => _bytes.Add(value);
        public void Reset() => _bytes.Clear();
        public byte[] ToArray() => _bytes.ToArray();
    }
}
