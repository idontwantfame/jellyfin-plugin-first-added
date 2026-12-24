using System.Text.Json.Serialization;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.FirstAdded.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.FirstAdded;

/// <param name="Reason">Why an item is skipped or conflicts. Left out of the answer for all other items.</param>
public sealed record DatePreview(string ItemId, string Name, DateTime CurrentDateUtc,
    DateTime? FirstAddedUtc, string Action,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reason = null);
public sealed record RunResult(int Recorded, int Restored, int Skipped);

/// <summary>Serializes settings, ledger changes and repository writes through the plugin gate.</summary>
public sealed class FirstAddedService
{
    /// <summary>Items per batch. The ledger is saved at most twice per batch, and the gate is free between batches.</summary>
    internal const int BatchSize = 50;
    private const int MaxLoggedFailures = 10;
    private const int MaxIdsPerQuery = 500;

    private readonly ILibraryManager _library;
    private readonly Func<PluginConfiguration> _configuration;
    private readonly ILogger _logger;
    private readonly Ledger _ledger;
    private readonly EditTracker _edits = new();
    private readonly HashSet<string> _reported = new(StringComparer.Ordinal);

    public FirstAddedService(ILibraryManager library, ILedgerStore store, ILogger<FirstAddedService>? logger = null)
        : this(library, store, () => Plugin.Instance!.Configuration, logger) { }
    public FirstAddedService(ILibraryManager library, ILedgerStore store, Func<PluginConfiguration> configuration,
        ILogger<FirstAddedService>? logger = null)
    {
        _library = library;
        _configuration = configuration;
        _logger = logger ?? NullLogger<FirstAddedService>.Instance;
        _ledger = new(store);
    }

    /// <summary>Called inside each save. Returns the reason without MetadataEdit if the save did not change the date by hand.</summary>
    public ItemUpdateType CaptureEdit(Guid id, DateTime date, ItemUpdateType reason) => _edits.Observe(id, date, reason);

    private async Task<T> Exclusive<T>(Func<Task<T>> action, CancellationToken ct)
    {
        await Plugin.MutationGate.WaitAsync(ct).ConfigureAwait(false);
        try { return await action().ConfigureAwait(false); }
        catch { _ledger.Discard(); throw; }
        finally { Plugin.MutationGate.Release(); }
    }

    /// <summary>The oldest item comes first, so the earliest of several copies decides about the date of a new title.</summary>
    private IReadOnlyList<Guid> ItemIds()
    {
        var query = Eligible();
        query.OrderBy = [(ItemSortBy.DateCreated, SortOrder.Ascending)];
        return _library.GetItemIds(query);
    }
    /// <summary>Loads detached copies, oldest first. They are good for decisions, but must never be saved.</summary>
    private IReadOnlyList<BaseItem> Load(Guid[] ids)
    {
        var query = Eligible();
        query.ItemIds = ids;
        return _library.GetItemList(query).OrderBy(Date).ToList();
    }
    private static InternalItemsQuery Eligible() => new()
    {
        IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Episode },
        Recursive = true,
        IsVirtualItem = false,
    };
    private List<string> Scopes(BaseItem item, string kind)
    {
        var config = _configuration();
        if ((kind == "Movie" && !config.IncludeMovies)
            || (kind == "Episode" && !config.IncludeEpisodes)) return new();
        return _library.GetCollectionFolders(item).Select(f => f.Id.ToString("N"))
            .Where(id => config.LibraryIds.Contains(id, StringComparer.Ordinal))
            .Select(id => id + ":" + kind).Distinct(StringComparer.Ordinal).ToList();
    }
    private static string Id(BaseItem item) => item.Id.ToString("N");
    private static DateTime Date(BaseItem item) => IdentityBuilder.Utc(item.DateCreated);
    private static string Label(BaseItem item) => item is Episode episode
        ? $"{episode.SeriesName} S{episode.ParentIndexNumber:00}E{episode.IndexNumber:00} {episode.Name}".Trim() : item.Name;

    /// <param name="Holder">The record that a manual date edit of this item changes. Null for a new title.</param>
    /// <param name="Edited">A manual date that is not in the ledger yet.</param>
    private sealed record Assessment(BaseItem Item, string Id, DateTime Date, ItemIdentity Identity, LedgerMatch Match,
        AddedRecord? Holder, DateWrite? Backup, DateTime? Edited, DateAction Action);

    /// <summary>
    /// Decides what to do with an item, without changing anything. Null if it is not selected and not known. Known items
    /// are followed even if they are not selected now: a date edit made meanwhile must not be lost, and a file replaced
    /// meanwhile must not look like a date edit later.
    /// </summary>
    /// <param name="item">The live item, or a copy from a query.</param>
    /// <param name="edit">
    /// The pending edit. The caller must read it before this method reads the date of a live item. In the other order, an
    /// edit that is saved in between would be combined with the date from before it.
    /// </param>
    /// <param name="change">The event that is processed.</param>
    private Assessment? Assess(BaseItem item, DateEdit? edit, LibraryChange? change = null)
    {
        var id = Id(item);
        var identity = IdentityBuilder.Build(item, _library);
        var scopes = identity is null ? [] : Scopes(item, identity.Kind);
        if (scopes.Count == 0 && _ledger.BoundRecord(id) is null) return null;
        identity ??= new(string.Empty, []);
        var date = Date(item);
        var match = scopes.Count == 0 ? LedgerMatch.None : _ledger.Match(id, identity);
        var backup = _ledger.State.Writes.GetValueOrDefault(id);
        var edited = EditedDate(id, date, backup, edit, change);
        var holder = scopes.Count > 0 ? match.Record ?? _ledger.OwnRecord(id) : edited is null ? null
            // An item that is not selected must not change the date of another one that may be selected.
            : _ledger.OwnRecord(id, other => _library.GetItemById(Guid.Parse(other)) is not null);
        var baseline = holder is null ? null : edited ?? match.Record?.FirstAddedUtc;
        var action = DateDecision.Decide(new(scopes.Count > 0, match.Conflict, item.IsLocked, date, baseline,
            scopes.Exists(_ledger.State.InitializedScopes.Contains), _configuration().Enabled,
            PendingRollback: edited is null && backup?.PendingRollback == true,
            PendingWrite: edited is null && backup?.PendingWrite == true));
        return new(item, id, date, identity, match, holder, backup, edited, action);
    }

    /// <summary>The date that a user set and that is not in the ledger yet.</summary>
    private DateTime? EditedDate(string itemId, DateTime date, DateWrite? backup, DateEdit? edit, LibraryChange? change = null)
    {
        if (!_configuration().RespectManualDateEdits) return null;
        if (edit is null && change is not null && change.Reason.HasFlag(ItemUpdateType.MetadataEdit) && Dates.Same(change.DateUtc, date))
            edit = new(date, Certain: false);
        if (edit is null || !Dates.Valid(edit.DateUtc)) return null;
        // A save that contains the date of an interrupted write or rollback is not an edit.
        if (backup is { PendingWrite: true } && Dates.Same(edit.DateUtc, backup.AppliedDateUtc)) return null;
        if (backup is { PendingRollback: true } && Dates.Same(edit.DateUtc, backup.OriginalDateUtc)) return null;
        if (edit.Certain) return edit.DateUtc;
        // The first save after a restart: only the ledger knows the date from before.
        return _ledger.State.Observations.TryGetValue(itemId, out var seen)
            && !Dates.Same(seen.LastDateUtc, edit.DateUtc) ? edit.DateUtc : null;
    }

    public Task<object> StatusAsync(CancellationToken ct) => Exclusive<object>(() => Task.FromResult<object>(new
    {
        Libraries = _library.GetVirtualFolders().Select(f => new { Id = f.ItemId, f.Name }).ToList(),
        Records = _ledger.State.Records.Count,
        Backups = _ledger.State.Writes.Count,
        InitializedScopes = _ledger.State.InitializedScopes.Order(StringComparer.Ordinal).ToList(),
        PendingWrites = _ledger.State.Writes.Values.Count(w => w.PendingWrite || w.PendingRollback),
    }), ct);

    public async Task<List<DatePreview>> PreviewAsync(CancellationToken ct)
    {
        var rows = new List<DatePreview>();
        foreach (var ids in ItemIds().Chunk(BatchSize))
        {
            rows.AddRange(await Exclusive(() => Task.FromResult(Load(ids).Select(Announce).OfType<DatePreview>().ToList()), ct).ConfigureAwait(false));
        }
        return rows;
    }
    private DatePreview? Announce(BaseItem item)
    {
        if (IdentityBuilder.Build(item, _library, out var problem) is null)
        {
            return Scopes(item, item is Movie ? "Movie" : "Episode").Count == 0 ? null
                : new(Id(item), Label(item), Date(item), null, "Skipped", problem);
        }
        return Assess(item, _edits.Pending(item.Id)) is not { Action: not DateAction.NotSelected } found ? null
            : new(found.Id, Label(item), found.Date, found.Edited ?? found.Match.Record?.FirstAddedUtc,
                DateDecision.Describe(found.Action), found.Match.Problem);
    }

    /// <summary>
    /// Seeds current dates; does not write Jellyfin metadata. Existing baselines stay intact. This is also how an
    /// administrator accepts corrected matches and ends an interrupted rollback.
    /// </summary>
    public Task<RunResult> InitializeAsync(CancellationToken ct) => Exclusive(() =>
    {
        var report = new RunReport();
        var created = new HashSet<string>(StringComparer.Ordinal);
        var edits = new List<(Guid ItemId, DateEdit Edit)>();
        foreach (var item in ItemIds().Chunk(BatchSize).SelectMany(Load))
        {
            ct.ThrowIfCancellationRequested();
            var edit = _edits.Pending(item.Id);
            var outcome = Seed(item, edit, created);
            report.Add(outcome);
            if (edit is not null && outcome is Outcome.Recorded or Outcome.Kept) edits.Add((item.Id, edit));
        }
        // Also for items that are missing now. They would stay blocked when they come back.
        foreach (var backup in _ledger.State.Writes.Values) backup.PendingRollback = false;
        foreach (var library in _configuration().LibraryIds)
        {
            if (_configuration().IncludeMovies) _ledger.State.InitializedScopes.Add(library + ":Movie");
            if (_configuration().IncludeEpisodes) _ledger.State.InitializedScopes.Add(library + ":Episode");
        }
        _ledger.Save();
        foreach (var (itemId, edit) in edits) _edits.Complete(itemId, edit);
        LogSummary("Initialize", report);
        return Task.FromResult(report.ToResult());
    }, ct);

    private string Seed(BaseItem item, DateEdit? edit, HashSet<string> created)
    {
        var identity = IdentityBuilder.Build(item, _library);
        var date = Date(item);
        if (identity is null || Scopes(item, identity.Kind).Count == 0 || !Dates.Valid(date)) return Outcome.OutOfScope;
        var id = Id(item);
        var match = _ledger.Match(id, identity, requested: true);
        var record = match.Conflict ? _ledger.Rebind(id, identity, date) : null;
        if (match.Conflict && record is null) { ReportSkipped(item, DateAction.Conflict, match); return Outcome.Conflict; }
        var isNew = match is { Conflict: false, Record: null };
        record ??= isNew ? _ledger.Add(identity, date) : _ledger.Join(match.Records);
        if (isNew) created.Add(record.Id);
        _ledger.Learn(record, identity.Keys);
        _ledger.State.Writes.TryGetValue(id, out var backup);
        if (EditedDate(id, date, backup, edit) is { } edited) AdoptEdit(item, record, backup, edited);
        else if (!Dates.Valid(record.FirstAddedUtc) || (created.Contains(record.Id) && date < record.FirstAddedUtc)) record.FirstAddedUtc = date;
        _ledger.Observe(id, record, date);
        _reported.Remove(id);
        return isNew || match.Conflict ? Outcome.Recorded : Outcome.Kept;
    }

    public async Task<RunResult> ReconcileAsync(CancellationToken ct)
    {
        var report = new RunReport();
        var ids = _configuration().Enabled ? ItemIds() : [];
        var enabled = true;
        foreach (var chunk in ids.Chunk(BatchSize))
        {
            enabled = await Exclusive(async () =>
            {
                if (!_configuration().Enabled) return false;
                await RunBatchAsync(Load(chunk), item => item.Id, PlanSweep, report, ct).ConfigureAwait(false);
                return true;
            }, ct).ConfigureAwait(false);
            if (!enabled) break;
        }
        if (enabled && ids.Count > 0) await Exclusive(() => Task.FromResult(TrackMissing(ids)), ct).ConfigureAwait(false);
        LogSummary("Sweep", report);
        report.ThrowIfFailed();
        return report.ToResult();
    }

    public async Task<string> ProcessEventAsync(Guid itemId, DateTime capturedDate, ItemUpdateType reason, CancellationToken ct)
    {
        var report = await ProcessEventsAsync([new(itemId, capturedDate, reason)], ct).ConfigureAwait(false);
        report.ThrowIfFailed();
        return report.LastOutcome!;
    }

    /// <summary>Processes events that are waiting together, so that they share the ledger saves.</summary>
    internal Task<RunReport> ProcessEventsAsync(IReadOnlyList<LibraryChange> changes, CancellationToken ct) => Exclusive(async () =>
    {
        var report = new RunReport();
        // The newest event of an item is enough: it has the current date, and edits are kept by the tracker.
        // The oldest item comes first here too, in case several copies of a new title arrive together.
        var latest = changes.GroupBy(c => c.ItemId).Select(g => g.Last()).OrderBy(c => c.DateUtc).ToList();
        await RunBatchAsync(latest, change => change.ItemId, PlanEvent, report, ct).ConfigureAwait(false);
        return report;
    }, ct);

    /// <summary>Revokes all scopes before restoring dates. Failed or locked entries remain retryable.</summary>
    public async Task<RunResult> RollbackAsync(CancellationToken ct)
    {
        var entries = await Exclusive(() =>
        {
            _ledger.State.InitializedScopes.Clear();
            _ledger.Save(); // No later event or task can reapply rolled-back dates.
            return Task.FromResult(_ledger.State.Writes.Keys.ToList());
        }, ct).ConfigureAwait(false);
        var report = new RunReport();
        foreach (var chunk in entries.Chunk(BatchSize))
        {
            var revoked = await Exclusive(async () =>
            {
                if (_ledger.State.InitializedScopes.Count > 0) return false;
                await RunBatchAsync(chunk, Guid.Parse, PlanRollback, report, ct).ConfigureAwait(false);
                return true;
            }, ct).ConfigureAwait(false);
            if (revoked) continue;
            _logger.LogWarning("The First Added rollback stopped because the libraries were initialized again.");
            break;
        }
        LogSummary("Rollback", report);
        report.ThrowIfFailed();
        return report.ToResult();
    }

    /// <summary>
    /// Decides about each entry, saves the ledger once with the journal of all planned writes, and only then writes to
    /// Jellyfin. The failure of one item is reported and does not stop the others. A ledger failure ends the run.
    /// </summary>
    private async Task RunBatchAsync<T>(IReadOnlyList<T> entries, Func<T, Guid> itemId, Func<T, RunBatch, string?> plan,
        RunReport report, CancellationToken ct)
    {
        _ = _ledger.State; // An unreadable ledger must end the run here, not count as the failure of each item.
        var batch = new RunBatch();
        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            try { if (plan(entry, batch) is { } outcome) report.Add(outcome); }
            catch (Exception ex) when (!IsCancellation(ex, ct)) { ReportFailure(report, itemId(entry), ex); }
        }
        if (batch.Writes.Count > 0) _ledger.Save(); // Durable recovery journal BEFORE touching Jellyfin.
        else _ledger.SaveIfChanged();
        foreach (var (id, edit) in batch.HandledEdits) _edits.Complete(id, edit);
        try
        {
            foreach (var write in batch.Writes) await WriteAsync(write, report, ct).ConfigureAwait(false);
        }
        finally { _ledger.SaveIfChanged(); }
    }

    private async Task WriteAsync(PlannedWrite write, RunReport report, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            // The live item, as it is now. Saving an older copy would undo every change made since.
            if (_library.GetItemById(write.ItemId) is not { } item || !StillMatches(item, write))
            {
                report.Add(Outcome.Changed);
                return;
            }
            _edits.MarkOwnWrites(write.ItemId);
            item.DateCreated = write.ToUtc;
            try { await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, ct).ConfigureAwait(false); }
            catch { ShowStoredDate(item, write); throw; }
            write.Complete();
            report.Add(Outcome.Restored);
            _logger.LogInformation("First Added changed the date of {Item} ({ItemId:N}) from {From:O} to {To:O}.",
                write.Label, write.ItemId, write.FromUtc, write.ToUtc);
        }
        catch (Exception ex) when (!IsCancellation(ex, ct)) { ReportFailure(report, write.ItemId, ex); }
    }
    /// <summary>
    /// Undoes the change in memory after a failed save. Jellyfin would otherwise store it with the next save, and later
    /// saves would look like date edits. A save can also fail when the item itself is already stored, for example because
    /// of an alternate version, so the stored date counts and not the former one.
    /// </summary>
    private void ShowStoredDate(BaseItem item, PlannedWrite write)
    {
        if (Date(item) != write.ToUtc) return; // Someone else has changed it meanwhile.
        var stored = write.FromUtc;
        try
        {
            var copies = _library.GetItemList(new InternalItemsQuery { ItemIds = [write.ItemId], IncludeOwnedItems = true });
            if (copies.Count > 0) stored = Date(copies[0]);
        }
        catch (Exception ex) { _logger.LogWarning(ex, "First Added could not read the stored date of {ItemId:N} after a failed save.", write.ItemId); }
        item.DateCreated = stored;
    }
    private bool StillMatches(BaseItem item, PlannedWrite write)
    {
        var current = IdentityBuilder.Build(item, _library);
        return !item.IsLocked && Date(item) == write.FromUtc && current is not null
            && current.Keys.SequenceEqual(write.Identity.Keys, StringComparer.Ordinal);
    }

    private string? PlanEvent(LibraryChange change, RunBatch batch)
    {
        var edit = _edits.Pending(change.ItemId);
        var found = _library.GetItemById(change.ItemId) is { } item ? Assess(item, edit, change) : null;
        var outcome = Apply(found, stale: found is not null && !Dates.Same(change.DateUtc, found.Date), batch);
        if (edit is not null && outcome != Outcome.Stale) batch.HandledEdits.Add((change.ItemId, edit));
        return outcome;
    }
    private string? PlanSweep(BaseItem copy, RunBatch batch)
    {
        var edit = _edits.Pending(copy.Id);
        var found = Assess(copy, edit);
        var isBeingSaved = false;
        if (found?.Action == DateAction.Restore)
        {
            found = _library.GetItemById(copy.Id) is { } item ? Assess(item, edit) : null;
            // If the live date differs from the stored one, a save is running and its event decides.
            isBeingSaved = found is not null && !Dates.Same(Date(copy), found.Date);
        }
        var outcome = Apply(found, stale: isBeingSaved, batch);
        if (edit is not null && outcome != Outcome.Stale) batch.HandledEdits.Add((copy.Id, edit));
        return outcome;
    }

    /// <summary>Carries a decision out in the ledger. Returns null if a write to Jellyfin was planned.</summary>
    /// <param name="found">The decision.</param>
    /// <param name="stale">True if the item has changed since. Then a newer event is on its way, and nothing may be written.</param>
    /// <param name="batch">Collects the planned writes.</param>
    private string? Apply(Assessment? found, bool stale, RunBatch batch)
    {
        if (found is null) return Outcome.OutOfScope;
        var adopted = found.Holder is null ? null : found.Edited;
        if (adopted is { } edited)
        {
            if (found.Match.Records.Count > 0) _ledger.Join(found.Match.Records); // The edit counts for all of them.
            AdoptEdit(found.Item, found.Holder!, found.Backup, edited);
        }
        if (stale) return adopted is null ? Outcome.Stale : Outcome.ManualDate;
        var isManual = adopted is { } manual && Dates.Same(manual, found.Date);
        switch (found.Action)
        {
            case DateAction.Record:
                var record = _ledger.Add(found.Identity, found.Edited ?? found.Date);
                _ledger.Observe(found.Id, record, found.Date);
                if (Dates.Same(record.FirstAddedUtc, found.Date)) return Outcome.Recorded;
                PlanRestore(found with { Match = new([record]) }, batch); // A refresh has overtaken the edit.
                return null;
            case DateAction.Keep:
                Settle(found);
                return isManual ? Outcome.ManualDate : Outcome.Kept;
            case DateAction.Restore:
                PlanRestore(found, batch);
                return null;
        }
        ReportSkipped(found.Item, found.Action, found.Match);
        // Skipped items keep their last date up to date. Otherwise a later title edit would look like a date edit.
        if (Dates.Valid(found.Date) && _ledger.BoundRecord(found.Id) is { } bound) _ledger.Observe(found.Id, bound, found.Date);
        return isManual ? Outcome.ManualDate : found.Action switch
        {
            DateAction.Conflict => Outcome.Conflict,
            DateAction.RollbackPending => Outcome.RollbackPending,
            DateAction.Locked or DateAction.Disabled => Outcome.Inactive,
            _ => Outcome.OutOfScope,
        };
    }
    private AddedRecord Settle(Assessment found)
    {
        var record = _ledger.Join(found.Match.Records);
        _ledger.Learn(record, found.Identity.Keys);
        _ledger.Observe(found.Id, record, found.Date);
        _reported.Remove(found.Id);
        return record;
    }
    private void PlanRestore(Assessment found, RunBatch batch)
    {
        var record = Settle(found);
        var target = record.FirstAddedUtc;
        var backup = found.Backup is { ManualOverride: false } ? found.Backup : new() { ItemId = found.Id, OriginalDateUtc = found.Date };
        backup.RecordId = record.Id;
        backup.PreviousDateUtc = found.Date;
        backup.AppliedDateUtc = target;
        backup.PendingWrite = true;
        _ledger.State.Writes[found.Id] = backup;
        batch.Writes.Add(new(found.Item.Id, Label(found.Item), found.Identity, found.Date, target, () =>
        {
            backup.PendingWrite = false;
            _ledger.Observe(found.Id, _ledger.State.Records[backup.RecordId], target); // Records may have been joined since.
            _ledger.MarkChanged();
        }));
    }

    private string? PlanRollback(string id, RunBatch batch)
    {
        if (!_ledger.State.Writes.TryGetValue(id, out var backup) || backup.ManualOverride || !Dates.Valid(backup.OriginalDateUtc)
            || _library.GetItemById(Guid.Parse(id)) is not { IsLocked: false } item) return Outcome.NotOwned;
        var identity = IdentityBuilder.Build(item, _library);
        if (identity is null || _ledger.Match(Id(item), identity).Records.All(r => r.Id != backup.RecordId)) return Outcome.NotOwned;
        var date = Date(item);
        var owned = Dates.Same(date, backup.AppliedDateUtc)
            || (backup is { PendingWrite: true, PreviousDateUtc: { } previous } && Dates.Same(date, previous))
            || (backup.PendingRollback && Dates.Same(date, backup.OriginalDateUtc));
        if (!owned)
        {
            // The date changed after an interrupted rollback. There is nothing left to undo, and the entry would block the item.
            if (backup.PendingRollback && _ledger.State.Writes.Remove(id)) _ledger.MarkChanged();
            return Outcome.NotOwned;
        }
        backup.PendingRollback = true;
        batch.Writes.Add(new(item.Id, Label(item), identity, date, backup.OriginalDateUtc, () =>
        {
            _ledger.State.Writes.Remove(id);
            _ledger.Observe(Id(item), _ledger.State.Records[backup.RecordId], backup.OriginalDateUtc);
            _ledger.MarkChanged();
        }));
        return null;
    }

    private void AdoptEdit(BaseItem item, AddedRecord record, DateWrite? backup, DateTime edited)
    {
        if (!Dates.Same(record.FirstAddedUtc, edited))
        {
            _logger.LogInformation("First Added now keeps {New:O} instead of {Old:O} for {Item} ({ItemId:N}), because its date was edited.",
                edited, record.FirstAddedUtc, Label(item), item.Id);
        }
        record.FirstAddedUtc = edited;
        if (backup is not null)
        {
            backup.ManualOverride = true;
            backup.PendingWrite = false;
            backup.PendingRollback = false;
        }
        _ledger.MarkChanged();
    }

    /// <summary>Starts the waiting time for entries whose item is gone. Alternate versions are not swept, but exist.</summary>
    private int TrackMissing(IReadOnlyList<Guid> present)
    {
        var known = present.ToHashSet();
        var absent = _ledger.State.Observations.Keys.Select(Guid.Parse).Where(id => !known.Contains(id)).ToList();
        foreach (var ids in absent.Chunk(MaxIdsPerQuery))
            known.UnionWith(_library.GetItemIds(new InternalItemsQuery { ItemIds = ids, IncludeOwnedItems = true }));
        var missing = absent.Where(id => !known.Contains(id)).Select(id => id.ToString("N")).ToHashSet(StringComparer.Ordinal);
        _ledger.TrackMissing(missing, DateTime.UtcNow);
        _ledger.SaveIfChanged();
        return missing.Count;
    }

    private static bool IsCancellation(Exception ex, CancellationToken ct) => ex is OperationCanceledException && ct.IsCancellationRequested;
    private void ReportFailure(RunReport report, Guid itemId, Exception ex)
    {
        if (report.Failed < MaxLoggedFailures)
            _logger.LogError(ex, "First Added could not process the item {ItemId:N}. The next run tries again.", itemId);
        report.Fail(ex);
    }
    /// <summary>Names an item that needs attention once, not in every sweep.</summary>
    private void ReportSkipped(BaseItem item, DateAction action, LedgerMatch match)
    {
        var record = match.Record;
        var unusable = action == DateAction.InvalidDate && record is not null && !Dates.Valid(record.FirstAddedUtc);
        if ((action != DateAction.Conflict && !unusable) || !_reported.Add(Id(item))) return;
        if (unusable)
        {
            _logger.LogWarning("First Added skips {Item} ({ItemId:N}): the recorded date {Date:u} is in the future. Edit the date or initialize again.",
                Label(item), item.Id, record!.FirstAddedUtc);
            return;
        }
        _logger.LogWarning("First Added skips {Item} ({ItemId:N}): {Problem}. If its match was corrected, initialize again.",
            Label(item), item.Id, match.Problem);
    }
    private void LogSummary(string run, RunReport report)
        => _logger.Log(report.ChangedAnything ? LogLevel.Information : LogLevel.Debug, "First Added: {Run} finished. {Report}", run, report);
}
