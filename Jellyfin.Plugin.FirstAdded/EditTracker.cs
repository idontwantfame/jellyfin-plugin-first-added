using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.FirstAdded;

/// <summary>A save that changed the date of an item. It is certain if the date before the save was known.</summary>
internal sealed record DateEdit(DateTime DateUtc, bool Certain);

/// <summary>
/// Tells manual date edits from other metadata edits and keeps them until the ledger holds them.
/// Jellyfin raises the update event inside each save, so this sees every date an item gets.
/// </summary>
internal sealed class EditTracker
{
    private readonly Lock _sync = new();
    private readonly Dictionary<Guid, DateTime> _lastSeen = new();
    private readonly Dictionary<Guid, DateEdit> _pending = new();
    private readonly AsyncLocal<Guid> _ownWrite = new();

    /// <summary>Called for each save. Returns the reason without MetadataEdit if the save was not a manual date edit.</summary>
    public ItemUpdateType Observe(Guid itemId, DateTime dateUtc, ItemUpdateType reason)
    {
        lock (_sync)
        {
            var known = _lastSeen.TryGetValue(itemId, out var previous);
            _lastSeen[itemId] = dateUtc;
            if (!reason.HasFlag(ItemUpdateType.MetadataEdit)) return reason;
            if (_ownWrite.Value == itemId || (known && Dates.Same(previous, dateUtc))) return reason & ~ItemUpdateType.MetadataEdit;
            _pending[itemId] = new(dateUtc, known);
            return reason;
        }
    }

    /// <summary>
    /// Marks saves of this item in the calling asynchronous method, and in what it calls, as the plugin's own.
    /// The mark ends when that method returns, and it does not reach saves that others make at the same time.
    /// </summary>
    public void MarkOwnWrites(Guid itemId) => _ownWrite.Value = itemId;

    public DateEdit? Pending(Guid itemId)
    {
        lock (_sync) { return _pending.GetValueOrDefault(itemId); }
    }

    /// <summary>Forgets an edit that was handled, unless a newer one has replaced it.</summary>
    public void Complete(Guid itemId, DateEdit edit)
    {
        lock (_sync)
        {
            if (_pending.TryGetValue(itemId, out var current) && ReferenceEquals(current, edit)) _pending.Remove(itemId);
        }
    }
}
