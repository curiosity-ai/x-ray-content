using System.Buffers.Binary;
using XRay.Content.Core;

namespace XRay.Content.Internal.Doc;

/// <summary>Walks a <c>grpprl</c>: property modifiers, each followed by its operand ([MS-DOC] 2.6).</summary>
internal ref struct DocSprms(ReadOnlySpan<byte> properties)
{
    private const ushort TableDefinition = 0xD608, OldTableDefinition = 0xD606, ChangeTabs = 0xC615;

    private ReadOnlySpan<byte> _rest = properties;

    public ushort Code { get; private set; }
    public ReadOnlySpan<byte> Operand { get; private set; }

    /// <summary>Whether the walk stopped at a modifier whose operand does not fit.</summary>
    public bool Malformed { get; private set; }

    public bool Next()
    {
        if (_rest.IsEmpty || Malformed) return false;
        Cancel.ThrowIfRequested();
        if (_rest.Length < 2) return Fail();
        Code = BinaryPrimitives.ReadUInt16LittleEndian(_rest);
        _rest = _rest[2..];
        if (OperandLength(Code, _rest) is not { } length || length > _rest.Length) return Fail();
        Operand = _rest[..length];
        _rest = _rest[length..];
        return true;
    }

    private bool Fail()
    {
        Malformed = true;
        return false;
    }

    /// <summary>Operand length with its length prefix, or null when it cannot be read.</summary>
    private static int? OperandLength(ushort code, ReadOnlySpan<byte> operand)
    {
        switch (code)
        {
            case TableDefinition or OldTableDefinition:
                return operand.Length < 2 ? null : BinaryPrimitives.ReadUInt16LittleEndian(operand) + 1;
            case ChangeTabs when operand.Length > 0 && operand[0] == 255:
                if (operand.Length < 2) return null;
                int added = 2 + 4 * operand[1];
                return added < operand.Length ? added + 1 + 3 * operand[added] : null;
            default:
                if (DocPapx.SprmOperandLen(code) is { } length) return length;
                return operand.IsEmpty ? null : operand[0] + 1;
        }
    }
}
