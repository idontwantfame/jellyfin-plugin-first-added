namespace Jellyfin.Plugin.FirstAdded;

/// <summary>What the plugin does with an item now.</summary>
internal enum DateAction { NotSelected, Conflict, Locked, InvalidDate, NotInitialized, Disabled, RollbackPending, Record, Keep, Restore }

internal sealed record DateFacts(
    bool Selected,
    bool Conflict,
    bool Locked,
    DateTime Current,
    DateTime? Baseline,
    bool Initialized,
    bool Enabled,
    bool PendingRollback,
    bool PendingWrite);

/// <summary>The only place that decides about a date, so that Preview cannot announce something else than what happens.</summary>
internal static class DateDecision
{
    public static DateAction Decide(DateFacts facts) => facts switch
    {
        { Selected: false } => DateAction.NotSelected,
        { Conflict: true } => DateAction.Conflict,
        { Locked: true } => DateAction.Locked,
        _ when !Dates.Valid(facts.Current) || (facts.Baseline is { } baseline && !Dates.Valid(baseline)) => DateAction.InvalidDate,
        { Initialized: false } => DateAction.NotInitialized,
        { Enabled: false } => DateAction.Disabled,
        { PendingRollback: true } => DateAction.RollbackPending,
        { Baseline: null } => DateAction.Record,
        // An unfinished write is repeated even if the date looks right: the save itself may have failed.
        { PendingWrite: false, Baseline: { } baseline } when Dates.Same(facts.Current, baseline) => DateAction.Keep,
        _ => DateAction.Restore,
    };

    /// <summary>The text that the settings page shows for an action.</summary>
    public static string Describe(DateAction action) => action switch
    {
        DateAction.Conflict => "Identity conflict",
        DateAction.InvalidDate => "Invalid date",
        DateAction.NotInitialized => "Initialize first",
        DateAction.RollbackPending => "Rollback pending",
        DateAction.Record => "Record new title",
        _ => action.ToString(),
    };
}

internal static class Dates
{
    /// <summary>Jellyfin's web editor returns dates in milliseconds, while the server keeps units of 100 nanoseconds.</summary>
    private static readonly TimeSpan Precision = TimeSpan.FromMilliseconds(1);

    public static bool Same(DateTime a, DateTime b) => (a - b).Duration() < Precision;
    public static bool Valid(DateTime date) => date > DateTime.UnixEpoch && date <= DateTime.UtcNow.AddDays(1);
}
