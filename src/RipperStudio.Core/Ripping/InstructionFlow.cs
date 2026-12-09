using Iced.Intel;

namespace RipperStudio.Core.Ripping;

/// <summary>Sequential successors used consistently by tracing, layout and emission.</summary>
public static class InstructionFlow
{
    internal static bool UsesSegmentBase(in Instruction instruction) =>
        instruction.Mnemonic != Mnemonic.Lea && instruction.MemorySegment is Register.FS or Register.GS;

    public static bool HasFallThrough(in Instruction instruction) =>
        instruction.FlowControl is FlowControl.Next or FlowControl.Call
            or FlowControl.ConditionalBranch or FlowControl.IndirectCall ||
        instruction.Mnemonic == Mnemonic.Into ||
        instruction.FlowControl == FlowControl.XbeginXabortXend &&
            instruction.Mnemonic is Mnemonic.Xbegin or Mnemonic.Xend;
}
