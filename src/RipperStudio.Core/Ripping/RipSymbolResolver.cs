using Iced.Intel;

namespace RipperStudio.Core.Ripping;

/// <summary>
/// Feeds the Iced formatter a VA → label map so the disassembly prints
/// <c>call sub_407C10</c> / <c>call wsprintfA</c> / <c>mov eax,[dword_467E00]</c>
/// instead of raw hex addresses.
/// </summary>
public sealed class RipSymbolResolver : ISymbolResolver
{
    private readonly IReadOnlyDictionary<ulong, string> _names;

    public RipSymbolResolver(IReadOnlyDictionary<ulong, string> names) => _names = names;

    public bool TryGetSymbol(
        in Instruction instruction, int operand, int instructionOperand,
        ulong address, int addressSize, out SymbolResult symbol)
    {
        if (instructionOperand >= 0 && instruction.GetOpKind(instructionOperand) == OpKind.Memory)
        {
            bool registerRelative = !instruction.IsIPRelativeMemoryOperand &&
                (instruction.MemoryBase != Register.None || instruction.MemoryIndex != Register.None);
            if (registerRelative || InstructionFlow.UsesSegmentBase(instruction))
            {
                symbol = default;
                return false;
            }
        }
        if (_names.TryGetValue(address, out var name))
        {
            symbol = new SymbolResult(address, name);
            return true;
        }
        symbol = default;
        return false;
    }
}
