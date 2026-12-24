namespace Jellyfin.Plugin.FirstAdded;

/// <summary>The records that an identity points to, earliest first. Several records turned out to be one title.</summary>
/// <param name="Records">Empty for a new title and for a conflict.</param>
/// <param name="Problem">Why the identity conflicts, as part of a sentence for Preview and the log.</param>
internal sealed record LedgerMatch(IReadOnlyList<AddedRecord> Records, string? Problem = null)
{
    public static LedgerMatch None { get; } = new([]);
    public static LedgerMatch Changed { get; } = new([], "its provider IDs have changed since it was recorded");
    public static LedgerMatch Contradicting { get; } = new([], "its provider IDs contradict a recorded title");
    public static LedgerMatch Ambiguous { get; } = new([], "its provider IDs belong to several recorded titles");
    public bool Conflict => Problem is not null;
    public AddedRecord? Record => Records.Count > 0 ? Records[0] : null;
}

/// <summary>The loaded ledger with its identity index. Callers hold the plugin gate.</summary>
internal sealed class Ledger(ILedgerStore store)
{
    /// <summary>How long entries of a missing item are kept, for example while its drive is not mounted.</summary>
    private static readonly TimeSpan MissingRetention = TimeSpan.FromDays(30);

    private LedgerState? _state;
    private Dictionary<string, AddedRecord> _index = new(StringComparer.Ordinal);
    private bool _changed;

    public LedgerState State
    {
        get
        {
            if (_state is null)
            {
                _state = store.Load();
                _index = _state.Records.Values.SelectMany(r => r.Keys.Select(k => (k, r)))
                    .ToDictionary(x => x.k, x => x.r, StringComparer.Ordinal);
            }
            return _state;
        }
    }

    public void MarkChanged() => _changed = true;
    public void Save()
    {
        LedgerStore.Validate(State); // A ledger that could not be read again must not replace a good one.
        store.Save(State);
        _changed = false;
    }
    public void SaveIfChanged()
    {
        if (_changed) Save();
    }
    /// <summary>After a failure the file is read again, so a failed save is never mistaken for durable state.</summary>
    public void Discard()
    {
        _state = null;
        _changed = false;
    }

    /// <param name="itemId">The Jellyfin item.</param>
    /// <param name="identity">Its current identity.</param>
    /// <param name="requested">True if the administrator asked for it. Then records that several items use may be joined.</param>
    public LedgerMatch Match(string itemId, ItemIdentity identity, bool requested = false)
    {
        var match = MatchIgnoring(null, itemId, identity, requested);
        if (BoundRecord(itemId) is not { } bound || match.Records.Contains(bound)) return match;
        // An item stays with its record. If its identity points elsewhere, the match was changed.
        return match.Conflict && IdentityBuilder.Compatible(bound.Keys, identity.Keys) ? match : LedgerMatch.Changed;
    }
    private LedgerMatch MatchIgnoring(AddedRecord? ignored, string itemId, ItemIdentity identity, bool requested)
    {
        _ = State;
        var keys = identity.Keys.ToList();
        if (identity.FormerKey is { } former) keys.Add(former);
        if (identity.SharedKey is { } shared && _index.TryGetValue(shared, out var used) && IsUsedBy(used, itemId)) keys.Add(shared);
        var records = keys.Where(_index.ContainsKey).Select(k => _index[k]).DistinctBy(r => r.Id)
            .Where(r => r != ignored).OrderBy(r => r.FirstAddedUtc).ToList();
        if (records.Exists(r => !IdentityBuilder.Compatible(r.Keys, identity.Keys))) return LedgerMatch.Contradicting;
        return records.Count > 1 && !Joinable(records, itemId, requested) ? LedgerMatch.Ambiguous : new(records);
    }
    private bool Joinable(List<AddedRecord> records, string itemId, bool requested)
        => records.TrueForAll(a => records.TrueForAll(b => IdentityBuilder.Compatible(a.Keys, b.Keys)))
            && (requested || records.Count(r => UsedByOthers(r, itemId)) <= 1);
    private bool IsUsedBy(AddedRecord record, string itemId)
        => (State.Observations.TryGetValue(itemId, out var seen) && seen.RecordId == record.Id)
            || (State.Writes.TryGetValue(itemId, out var write) && write.RecordId == record.Id);
    private bool UsedByOthers(AddedRecord record, string itemId)
        => State.Observations.Any(o => o.Value.RecordId == record.Id && o.Key != itemId)
            || State.Writes.Any(w => w.Value.RecordId == record.Id && w.Key != itemId);

    /// <summary>The record that an item was last seen with, whatever its identity says now.</summary>
    public AddedRecord? BoundRecord(string itemId)
        => State.Observations.TryGetValue(itemId, out var seen) ? State.Records[seen.RecordId] : null;
    /// <summary>The same record, but only if no other item uses it.</summary>
    /// <param name="itemId">The Jellyfin item.</param>
    /// <param name="exists">Leaves out other items that are gone, such as the file before an upgrade.</param>
    public AddedRecord? OwnRecord(string itemId, Func<string, bool>? exists = null)
        => BoundRecord(itemId) is { } record && (exists is null ? !UsedByOthers(record, itemId)
            : !State.Observations.Any(o => o.Value.RecordId == record.Id && o.Key != itemId && exists(o.Key))) ? record : null;

    public AddedRecord Add(ItemIdentity identity, DateTime dateUtc)
    {
        var record = new AddedRecord { FirstAddedUtc = dateUtc };
        State.Records.Add(record.Id, record);
        Learn(record, identity.Keys);
        return record;
    }
    public void Learn(AddedRecord record, IEnumerable<string> keys)
    {
        foreach (var key in keys.Where(k => !record.Keys.Contains(k, StringComparer.Ordinal)).ToList())
        {
            record.Keys.Add(key);
            _index.Add(key, record);
            _changed = true;
        }
    }

    /// <summary>Makes one record of several. The first one stays, and with it the earliest date.</summary>
    public AddedRecord Join(IReadOnlyList<AddedRecord> records)
    {
        var kept = records[0];
        foreach (var duplicate in records.Skip(1).Where(r => State.Records.ContainsKey(r.Id)))
        {
            State.Records.Remove(duplicate.Id);
            foreach (var key in duplicate.Keys) _index.Remove(key);
            Learn(kept, duplicate.Keys);
            foreach (var seen in State.Observations.Values.Where(o => o.RecordId == duplicate.Id)) seen.RecordId = kept.Id;
            foreach (var write in State.Writes.Values.Where(w => w.RecordId == duplicate.Id)) write.RecordId = kept.Id;
            _changed = true;
        }
        return kept;
    }

    /// <summary>
    /// Accepts the current identity of an item whose match was corrected. Its record moves along if only this item used
    /// it, or if the identity still shares an ID with it. Otherwise the record belongs to another title and stays.
    /// Returns null if the identity contradicts another record.
    /// </summary>
    public AddedRecord? Rebind(string itemId, ItemIdentity identity, DateTime dateUtc)
    {
        if (!State.Observations.TryGetValue(itemId, out var seen)) return null;
        var bound = State.Records[seen.RecordId];
        var own = !UsedByOthers(bound, itemId);
        var others = MatchIgnoring(bound, itemId, identity, requested: true);
        if (others.Conflict) return null;
        if (!own && !bound.Keys.Intersect(identity.Keys, StringComparer.Ordinal).Any())
        {
            var separate = others.Record is null ? Add(identity, dateUtc) : Join(others.Records);
            Learn(separate, identity.Keys);
            seen.RecordId = separate.Id;
            if (State.Writes.TryGetValue(itemId, out var write)) write.RecordId = separate.Id;
            _changed = true;
            return separate;
        }
        var outdated = bound.Keys.Where(k => own ? !identity.Keys.Contains(k, StringComparer.Ordinal)
            : !IdentityBuilder.Compatible(identity.Keys, [k])).ToList();
        if (others.Records.Any(r => !IdentityBuilder.Compatible(r.Keys, bound.Keys.Except(outdated, StringComparer.Ordinal)))) return null;
        foreach (var key in outdated)
        {
            bound.Keys.Remove(key);
            _index.Remove(key);
            _changed = true;
        }
        var record = Join(others.Records.Append(bound).OrderBy(r => r.FirstAddedUtc).ToList());
        Learn(record, identity.Keys);
        return record;
    }

    /// <summary>Remembers the date an item has now. This is what a later edit is compared with after a restart.</summary>
    public void Observe(string itemId, AddedRecord record, DateTime dateUtc)
    {
        if (State.Observations.TryGetValue(itemId, out var seen) && seen.RecordId == record.Id && Dates.Same(seen.LastDateUtc, dateUtc)) return;
        State.Observations[itemId] = new() { RecordId = record.Id, LastDateUtc = dateUtc };
        _changed = true;
    }

    /// <summary>
    /// Starts or ends the waiting time of missing items and drops entries whose time is over. Records always stay, with
    /// at least one entry, so a title that comes back later still gets its first date.
    /// </summary>
    public void TrackMissing(IReadOnlySet<string> missing, DateTime nowUtc)
    {
        foreach (var (itemId, seen) in State.Observations.Where(o => missing.Contains(o.Key) != o.Value.MissingSinceUtc.HasValue))
        {
            seen.MissingSinceUtc = missing.Contains(itemId) ? nowUtc : null;
            _changed = true;
        }
        var expired = State.Observations.Where(o => nowUtc - o.Value.MissingSinceUtc > MissingRetention).ToList();
        if (expired.Count == 0) return;
        var left = State.Observations.Values.CountBy(o => o.RecordId).ToDictionary(StringComparer.Ordinal);
        foreach (var (itemId, seen) in expired)
        {
            if (State.Writes.Remove(itemId)) _changed = true;
            if (left[seen.RecordId] == 1) continue;
            left[seen.RecordId]--;
            State.Observations.Remove(itemId);
            _changed = true;
        }
    }
}
