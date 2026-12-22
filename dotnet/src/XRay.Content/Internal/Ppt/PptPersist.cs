using XRay.Content.Core;

namespace XRay.Content.Internal.Ppt;

/// <summary>
/// What of a <c>PowerPoint Document</c> stream is current. A save appends the objects that changed and leaves
/// the old ones, so the stream also holds deleted and superseded slides; the chain of <c>UserEditAtom</c>s and
/// their persist directories says which count, and the document's slide list in which order. Ports
/// <c>live_slide_offsets</c> of <c>extraction/ppt/mod.rs</c>.
/// </summary>
internal sealed class PptPersist
{
    public const int Slide = 0x03EE, SlideList = 0x0FF0, SlidePersistAtom = 0x03F3;
    private const int UserEditAtom = 0x0FF5, PersistDirectory = 0x1772, Document = 0x03E8;

    /// <summary>One edit per save: a longer chain is taken for a damaged one.</summary>
    private const int MaxEdits = 4096;

    /// <summary>The slide list is a direct child of the document in practice.</summary>
    private const int MaxDepth = 16;

    /// <summary>Slide number by the offset of its container, and by the id its notes page names it with.</summary>
    public Dictionary<int, uint> NumberByOffset { get; } = new();
    public Dictionary<uint, uint> NumberById { get; } = new();

    /// <summary>Stream offset of each persistent object, from the newest save that wrote it.</summary>
    public Dictionary<uint, uint> Offsets { get; } = new();

    /// <summary>The current document container, and its slide list, the only one with this deck's outline.</summary>
    public ArtRecord DocumentRecord { get; private init; }
    public int OutlineOffset { get; private init; }

    private PptPersist(Dictionary<uint, uint> offsets) => Offsets = offsets;

    /// <summary>Null when any part of the chain cannot be read: a partial answer would lose slides, so the caller
    /// then takes every slide of the stream in stream order.</summary>
    public static PptPersist? Read(byte[] stream, byte[] currentUser, SecurityBudget budget)
    {
        const int currentEdit = 16;
        if (OfficeArt.U32(currentUser, currentEdit) is not { } edit) return null;

        var offsets = new Dictionary<uint, uint>();
        uint? document = null;
        for (int hops = 0; ; hops++)
        {
            budget.Step();
            if (hops == MaxEdits || RecordOf(stream, edit, UserEditAtom) is not { } atom
                || OfficeArt.U32(stream, atom.Start + 8) is not { } previous
                || OfficeArt.U32(stream, atom.Start + 12) is not { } directory
                || OfficeArt.U32(stream, atom.Start + 16) is not { } documentId
                || !Merge(stream, directory, offsets, budget))
                return null;
            document ??= documentId;
            if (previous == 0) break;
            // Every save is written after the one before it.
            if (previous >= edit) return null;
            edit = previous;
        }

        if (!offsets.TryGetValue(document.Value, out uint at) || RecordOf(stream, at, Document) is not { } container
            || FindSlideList(stream, container, 0) is not { } list)
            return null;

        var persist = new PptPersist(offsets) { DocumentRecord = container, OutlineOffset = list.HeaderStart };
        uint number = 0;
        foreach (var entry in OfficeArt.Children(stream, list.Start, list.End))
        {
            if (entry.Type != SlidePersistAtom) continue;
            number++;
            if (OfficeArt.U32(stream, entry.Start) is not { } reference || OfficeArt.U32(stream, entry.Start + 12) is not { } id
                || !offsets.TryGetValue(reference, out uint offset) || RecordOf(stream, offset, Slide) is null)
                return null;
            persist.NumberByOffset.TryAdd((int)offset, number);
            persist.NumberById[id] = number;
        }
        return number > 0 ? persist : null;
    }

    private static ArtRecord? RecordOf(byte[] stream, uint offset, int type) =>
        OfficeArt.RecordAt(stream, offset, stream.Length) is { } record && record.Type == type ? record : null;

    /// <summary>Add a save's directory. Newer saves come first, so an id that is there stays.</summary>
    private static bool Merge(byte[] stream, uint at, Dictionary<uint, uint> offsets, SecurityBudget budget)
    {
        if (RecordOf(stream, at, PersistDirectory) is not { } directory) return false;
        for (int cursor = directory.Start; cursor + 4 <= directory.End;)
        {
            uint packed = OfficeArt.U32(stream, cursor)!.Value;
            cursor += 4;
            uint first = packed & 0xF_FFFF;
            for (uint i = 0; i < packed >> 20; i++, cursor += 4)
            {
                budget.Step();
                if (cursor + 4 > directory.End) return false;
                offsets.TryAdd(first + i, OfficeArt.U32(stream, cursor)!.Value);
            }
        }
        return true;
    }

    private static ArtRecord? FindSlideList(byte[] stream, ArtRecord container, int depth)
    {
        if (depth > MaxDepth) return null;
        foreach (var record in OfficeArt.Children(stream, container.Start, container.End))
        {
            // Instances 1 and 2 list the masters and the notes.
            if (record is { Type: SlideList, Instance: 0 }) return record;
            if (record.IsContainer && FindSlideList(stream, record, depth + 1) is { } nested) return nested;
        }
        return null;
    }
}
