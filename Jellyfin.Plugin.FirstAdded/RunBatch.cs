using System.Runtime.ExceptionServices;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.FirstAdded;

/// <summary>What happened to an item. ProcessEventAsync returns these texts.</summary>
internal static class Outcome
{
    public const string Missing = "Missing";
    public const string OutOfScope = "Out of scope";
    public const string Inactive = "Disabled or locked";
    public const string Conflict = "Identity conflict";
    public const string Stale = "Stale event";
    public const string RollbackPending = "Rollback pending";
    public const string Recorded = "Recorded";
    public const string Kept = "Keep";
    public const string ManualDate = "Manual date retained";
    public const string Changed = "Changed during write";
    public const string Restored = "Restored";
    public const string NotOwned = "Not owned";
}

/// <summary>An event from the library, with the date the item had at that moment.</summary>
internal sealed record LibraryChange(Guid ItemId, DateTime DateUtc, ItemUpdateType Reason);

/// <summary>A date change that is written after the journal with it was saved.</summary>
internal sealed record PlannedWrite(Guid ItemId, string Label, ItemIdentity Identity, DateTime FromUtc, DateTime ToUtc, Action Complete);

/// <summary>The work of one batch: decided first, saved once, then written.</summary>
internal sealed class RunBatch
{
    public List<PlannedWrite> Writes { get; } = new();
    public List<(Guid ItemId, DateEdit Edit)> HandledEdits { get; } = new();
}

/// <summary>Counts what a run did and keeps its first failure, so that one bad item does not stop the others.</summary>
internal sealed class RunReport
{
    private readonly Dictionary<string, int> _outcomes = new(StringComparer.Ordinal);
    private ExceptionDispatchInfo? _firstFailure;

    public int Failed { get; private set; }
    public string? LastOutcome { get; private set; }
    public bool ChangedAnything => Failed > 0
        || _outcomes.Keys.Any(o => o is Outcome.Recorded or Outcome.Restored or Outcome.ManualDate);

    public void Add(string outcome)
    {
        _outcomes[outcome] = _outcomes.GetValueOrDefault(outcome) + 1;
        LastOutcome = outcome;
    }
    public void Fail(Exception exception)
    {
        _firstFailure ??= ExceptionDispatchInfo.Capture(exception);
        Failed++;
    }
    /// <summary>Reports the first failure after everything else was done, so the run is still shown as failed.</summary>
    public void ThrowIfFailed() => _firstFailure?.Throw();

    public RunResult ToResult()
    {
        var recorded = _outcomes.GetValueOrDefault(Outcome.Recorded);
        var restored = _outcomes.GetValueOrDefault(Outcome.Restored);
        return new(recorded, restored, _outcomes.Values.Sum() - recorded - restored);
    }
    public override string ToString()
    {
        var parts = _outcomes.OrderBy(o => o.Key, StringComparer.Ordinal).Select(o => o.Key + ": " + o.Value);
        return string.Join(", ", Failed > 0 ? parts.Append("Failed: " + Failed) : parts);
    }
}
