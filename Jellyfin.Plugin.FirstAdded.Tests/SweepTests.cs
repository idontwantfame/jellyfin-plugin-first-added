using Jellyfin.Plugin.FirstAdded;
using Jellyfin.Plugin.FirstAdded.Configuration;
using MediaBrowser.Model.Entities;
using static SimulatedServer;

/// <summary>Sweeps, rollbacks and event batches (AUDIT-002, 003, 004, 008, 009, 010, 012, 022, 023, 025).</summary>
public static class SweepTests
{
    /// <summary>Adds known titles whose files were replaced while the plugin was not looking.</summary>
    private static async Task<List<Guid>> ReplacedAsync(SimulatedServer server, int count)
    {
        var movies = Enumerable.Range(1, count).Select(n => server.AddMovie(n.ToString(), Old)).ToList();
        await server.Service.InitializeAsync(default);
        foreach (var movie in movies) server.ChangeUnseen(movie, i => i.DateCreated = Recent);
        return movies;
    }
    /// <summary>Runs an action once, while the plugin saves its first item. Then nothing is left in Jellyfin's memory.</summary>
    private static void OnFirstSave(SimulatedServer server, Action action)
    {
        var done = false;
        server.DuringSave = _ => { if (!done) { done = true; action(); server.EvictCache(); } return Task.CompletedTask; };
    }
    private static async Task<Exception?> FailureOf(Func<Task> action)
    {
        try { await action(); return null; } catch (Exception ex) { return ex; }
    }

    public static IEnumerable<(string, Func<Task>)> All(Action<bool, string> check)
    {
        yield return ("[002] A sweep keeps a metadata refresh that was saved while it ran", async () =>
        {
            using var server = await StartAsync(); var movies = await ReplacedAsync(server, 3);
            OnFirstSave(server, () =>
            {
                foreach (var movie in movies.Where(m => server.DateOf(m) == Recent))
                    server.Refresh(movie, i => { i.Name = "New title"; i.Overview = "New text"; });
            });
            await server.Service.ReconcileAsync(default); await server.SettleAsync();
            check(movies.All(m => server.DateOf(m) == Old), "Every date must be restored");
            check(movies.Skip(1).All(m => server.Stored(m) is { Name: "New title", Overview: "New text" }), "The refreshed metadata must survive");
        }
        );
        yield return ("[002] A sweep respects a lock that was saved while it ran", async () =>
        {
            using var server = await StartAsync(); server.Config.RespectManualDateEdits = false; var movies = await ReplacedAsync(server, 3);
            OnFirstSave(server, () => { foreach (var movie in movies.Skip(1)) server.Edit(movie, i => { i.Overview = "User text"; i.IsLocked = true; }); });
            await server.Service.ReconcileAsync(default); await server.SettleAsync();
            check(movies.Skip(1).All(m => server.Stored(m) is { IsLocked: true, Overview: "User text" }), "The lock and the text must survive");
            check(movies.Skip(1).All(m => server.DateOf(m) == Recent), "A locked item must not be written");
        }
        );
        yield return ("[002] A sweep keeps a manual date that was saved while it ran", async () =>
        {
            using var server = await StartAsync(); var movies = await ReplacedAsync(server, 3);
            OnFirstSave(server, () => server.Edit(movies[2], i => i.DateCreated = Old.AddDays(9)));
            await server.Service.ReconcileAsync(default); await server.SettleAsync(); await server.Service.ReconcileAsync(default);
            check(server.DateOf(movies[2]) == Old.AddDays(9) && server.BaselineOf("3") == Old.AddDays(9), "The user's date must win");
        }
        );
        yield return ("[002] A sweep leaves an item alone while its manual date is being saved", async () =>
        {
            using var server = await StartAsync(); var movies = await ReplacedAsync(server, 2);
            var finish = server.BeginEdit(movies[0], i => i.DateCreated = Old.AddDays(9));
            await server.Service.ReconcileAsync(default); finish(); await server.SettleAsync(); await server.Service.ReconcileAsync(default);
            check(server.DateOf(movies[0]) == Old.AddDays(9) && server.BaselineOf("1") == Old.AddDays(9), "The user's date must win");
            check(server.SavesByItem.GetValueOrDefault(movies[0]) == 0 && server.DateOf(movies[1]) == Old, "Only the other item may be written");
        }
        );
        yield return ("[003] An episode without a series does not stop the other titles", async () =>
        {
            using var server = await StartAsync();
            server.AddEpisode(Guid.Empty, 1, 1, Old, server.Unselected); server.AddEpisode(Guid.Empty, 1, 2, Old);
            var movie = server.AddMovie("1", Old);
            check((await server.Service.InitializeAsync(default)).Recorded == 1, "Initialize must record the other title");
            var actions = (await server.Service.PreviewAsync(default)).Select(r => r.Action).Order(StringComparer.Ordinal);
            check(actions.SequenceEqual(["Keep", "Skipped"]), "Preview must show the other title and the skipped episode");
            server.Refresh(movie, i => i.DateCreated = Recent); await server.SettleAsync();
            await server.Service.ReconcileAsync(default);
            check(server.DateOf(movie) == Old, "The sweep must finish");
        }
        );
        yield return ("[004] Items that cannot be saved do not block a sweep, which still fails visibly", async () =>
        {
            using var server = await StartAsync(); var movies = await ReplacedAsync(server, 60);
            foreach (var movie in movies.Take(25)) server.FailingSaves.Add(movie);
            check(await FailureOf(() => server.Service.ReconcileAsync(default)) is IOException, "The run must report the failure");
            check(movies.Skip(25).All(m => server.DateOf(m) == Old), "All other items must be restored in the same run");
            check(server.Store.Load().Writes.Values.Count(w => w.PendingWrite) == 25, "Failed writes must stay pending");
            server.FailingSaves.Clear(); await server.Service.ReconcileAsync(default);
            check(movies.All(m => server.DateOf(m) == Old), "The next run must repair the rest");
        }
        );
        yield return ("[004] Items that cannot be saved do not block a rollback", async () =>
        {
            using var server = await StartAsync(); var movies = await ReplacedAsync(server, 10); await server.Service.ReconcileAsync(default);
            server.FailingSaves.Add(movies[2]);
            check(await FailureOf(() => server.Service.RollbackAsync(default)) is IOException, "The rollback must report the failure");
            check(movies.Where(m => m != movies[2]).All(m => server.DateOf(m) == Recent), "All other items must be rolled back");
            server.FailingSaves.Clear(); await server.Service.RollbackAsync(default);
            check(server.DateOf(movies[2]) == Recent && server.Store.Load().Writes.Count == 0, "A retry must finish the rollback");
        }
        );
        yield return ("[004] A ledger that cannot be written stops the run at once", async () =>
        {
            using var server = await StartAsync(); var movies = await ReplacedAsync(server, 10); server.Store.FailAfter = 0;
            check(await FailureOf(() => server.Service.ReconcileAsync(default)) is IOException, "The run must fail");
            check(server.SavesByItem.Count == 0 && movies.All(m => server.DateOf(m) == Recent), "Nothing may be written without a journal");
        }
        );
        yield return ("[008] An interrupted rollback whose date has changed does not block the item", async () =>
        {
            using var server = await StartAsync(); var movie = (await ReplacedAsync(server, 1))[0]; await server.Service.ReconcileAsync(default); server.EvictCache();
            server.FailingSaves.Add(movie); await FailureOf(() => server.Service.RollbackAsync(default)); server.FailingSaves.Clear();
            await server.RestartAsync(); server.Refresh(movie, i => i.DateCreated = Recent.AddDays(3)); await server.SettleAsync();
            await server.Service.RollbackAsync(default);
            check(server.DateOf(movie) == Recent.AddDays(3) && server.Store.Load().Writes.Count == 0, "A date that the plugin does not know must stay, and nothing is left to do");
            await server.Service.InitializeAsync(default); await server.Service.ReconcileAsync(default);
            check(server.DateOf(movie) == Old && server.Store.Load().Writes.Values.All(w => !w.PendingRollback), "Preservation must work again");
        }
        );
        yield return ("[008] Initialize ends an interrupted rollback", async () =>
        {
            using var server = await StartAsync(); var movie = (await ReplacedAsync(server, 1))[0]; await server.Service.ReconcileAsync(default); server.EvictCache();
            server.FailingSaves.Add(movie); await FailureOf(() => server.Service.RollbackAsync(default)); server.FailingSaves.Clear();
            await server.RestartAsync(); await server.Service.InitializeAsync(default);
            server.Refresh(movie, i => i.DateCreated = Recent.AddDays(3)); await server.SettleAsync();
            check(server.DateOf(movie) == Old, "The next replacement must be repaired");
        }
        );
        yield return ("[009] A sweep saves the ledger per batch, not per title", async () =>
        {
            using var server = await StartAsync(); var movies = await ReplacedAsync(server, 300); var before = server.Store.Saves;
            await server.Service.ReconcileAsync(default); await server.SettleAsync();
            check(movies.All(m => server.DateOf(m) == Old), "Every title must be restored");
            check(server.Store.Saves - before <= 20, $"300 restores needed {server.Store.Saves - before} ledger saves");
        }
        );
        yield return ("[009] Queued events share ledger saves", async () =>
        {
            using var server = await StartAsync(); server.AddMovie("1000", Old); await server.Service.InitializeAsync(default);
            var before = server.Store.Saves; await Gate.WaitAsync();
            try { for (var n = 1; n <= 200; n++) server.AddMovie(n.ToString(), Recent); } finally { Gate.Release(); }
            await server.SettleAsync();
            check(server.Store.Load().Records.Count == 201, "Every new title must be recorded");
            check(server.Store.Saves - before <= 10, $"200 new titles needed {server.Store.Saves - before} ledger saves");
        }
        );
        yield return ("[009] A crash in the middle of a batch is repaired and can still be rolled back", async () =>
        {
            using var server = await StartAsync(); var movies = await ReplacedAsync(server, 5); server.Store.FailAfter = 1;
            check(await FailureOf(() => server.Service.ReconcileAsync(default)) is IOException, "The run must report the failed ledger save");
            await server.RestartAsync();
            check(server.Store.Load().Writes.Values.Any(w => w.PendingWrite), "The journal must know the unfinished writes");
            await server.Service.ReconcileAsync(default);
            check(movies.All(m => server.DateOf(m) == Old) && server.Store.Load().Writes.Values.All(w => !w.PendingWrite), "The next run must finish them");
            await server.Service.RollbackAsync(default);
            check(movies.All(m => server.DateOf(m) == Recent), "The dates from before the crash must still be known");
        }
        );
        yield return ("[010] Disabling preservation during a long sweep is quick and takes effect", async () =>
        {
            using var server = await StartAsync(); await ReplacedAsync(server, 300); var started = new TaskCompletionSource();
            server.DuringSave = async _ => { started.TrySetResult(); await Task.Delay(1); };
            var sweep = server.Service.ReconcileAsync(default); await started.Task;
            await Task.Run(() => server.Plugin.UpdateConfiguration(new PluginConfiguration { LibraryIds = server.Config.LibraryIds }));
            var written = server.SavesByItem.Count; await sweep;
            check(written < 300, $"The settings were saved only after {written} of 300 writes");
            check(server.SavesByItem.Count == written, "No item may be written after preservation was disabled");
        }
        );
        yield return ("[010] A settings save that cannot get through fails with a clear message", async () =>
        {
            using var server = await StartAsync();
            var limit = typeof(Plugin).GetProperty("SettingsTimeout", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            check(limit is not null, "The wait for running work must be limited");
            var usual = limit!.GetValue(null); limit.SetValue(null, TimeSpan.FromMilliseconds(50)); await Gate.WaitAsync();
            try
            {
                var failure = await FailureOf(() => Task.Run(() => server.Plugin.UpdateConfiguration(new PluginConfiguration())));
                check(failure is TimeoutException && server.Config.Enabled, "The save must fail and leave the settings alone");
            }
            finally { limit.SetValue(null, usual); Gate.Release(); }
        }
        );
        yield return ("[012] The log tells what was changed, skipped and failed", async () =>
        {
            using var server = await StartAsync(); var movies = await ReplacedAsync(server, 2);
            await server.Service.ReconcileAsync(default);
            bool Logged(string level, params string[] parts) => server.Log.Exists(l => l.StartsWith(level, StringComparison.Ordinal)
                && parts.All(p => l.Contains(p, StringComparison.Ordinal)));
            check(Logged("Information", movies[0].ToString("N"), "2026-10-01", "2024-02-03"), "A restore must be logged with the item and both dates");
            server.Edit(movies[0], i => i.DateCreated = Old.AddDays(9)); await server.SettleAsync();
            check(Logged("Information", movies[0].ToString("N"), "2024-02-03", "2024-02-12"), "A new baseline must be logged with the old one");
            server.Refresh(movies[1], i => i.SetProviderId(MetadataProvider.Tmdb, "777")); await server.SettleAsync();
            await server.Service.ReconcileAsync(default); await server.Service.ReconcileAsync(default);
            check(server.Log.Count(l => l.StartsWith("Warning", StringComparison.Ordinal) && l.Contains(movies[1].ToString("N"), StringComparison.Ordinal)) == 1,
                "A conflicting item must be named once");
            server.FailingSaves.Add(movies[0]); server.Refresh(movies[0], i => i.DateCreated = Recent); await server.SettleAsync();
            check(Logged("Error", movies[0].ToString("N")), "A failure must name the item");
        }
        );
        yield return ("[022] Preview announces exactly what the next sweep does", async () =>
        {
            using var server = await StartAsync(); var movies = await ReplacedAsync(server, 6);
            server.ChangeUnseen(movies[0], i => i.DateCreated = Old);
            server.ChangeUnseen(movies[1], i => i.IsLocked = true);
            server.ChangeUnseen(movies[2], i => i.SetProviderId(MetadataProvider.Tmdb, "777"));
            server.Config.Enabled = false; server.AddMovie("8", Recent);
            server.Refresh(movies[3], i => i.Overview = "Refreshed"); server.Edit(movies[3], i => i.Overview = "Edited"); await server.SettleAsync();
            server.Config.Enabled = true;
            var preview = await server.Service.PreviewAsync(default); var before = server.Store.Load().Records.Count;
            var result = await server.Service.ReconcileAsync(default);
            check(preview.Count(r => r.Action == "Restore") == 3 && result.Restored == 3, "Restores must match");
            foreach (var row in preview.Where(r => r.Action == "Restore"))
                check(server.DateOf(Guid.Parse(row.ItemId)) == row.FirstAddedUtc, "The announced date must be the restored date");
            check(preview.Count(r => r.Action == "Record new title") == 1 && server.Store.Load().Records.Count == before + 1, "New titles must match");
            check(preview.Count(r => r.Action == "Locked") == 1 && preview.Count(r => r.Action == "Identity conflict") == 1
                && preview.Count(r => r.Action == "Keep") == 1 && preview.Count == 7, "Every item must be listed once");
        }
        );
        yield return ("[023] Rollback returns to the date from before the plugin's first change", async () =>
        {
            using var server = await StartAsync(); var movie = server.AddMovie("1", Old); await server.Service.InitializeAsync(default);
            server.Refresh(movie, i => i.DateCreated = Recent); await server.SettleAsync();
            server.Refresh(movie, i => i.DateCreated = Recent.AddDays(5)); await server.SettleAsync();
            await server.Service.RollbackAsync(default);
            check(server.DateOf(movie) == Recent, "The README documents this date");
        }
        );
        yield return ("[025] The library is read in small parts", async () =>
        {
            using var server = await StartAsync(); await ReplacedAsync(server, 250);
            await server.Service.PreviewAsync(default); await server.Service.ReconcileAsync(default);
            check(server.LargestQuery <= 100, $"One query loaded {server.LargestQuery} complete items");
        }
        );
        yield return ("[control] Cancelled and parallel sweeps leave a complete ledger", async () =>
        {
            using var server = await StartAsync(); var movies = await ReplacedAsync(server, 120); using var cancel = new CancellationTokenSource();
            var saves = 0; server.DuringSave = _ => { if (++saves == 60) cancel.Cancel(); return Task.CompletedTask; };
            check(await FailureOf(() => server.Service.ReconcileAsync(cancel.Token)) is OperationCanceledException, "Cancelling must stop the sweep");
            server.DuringSave = null;
            await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Task.Run(() => server.Service.ReconcileAsync(default))));
            check(movies.All(m => server.DateOf(m) == Old), "The next sweeps must finish the work");
            check(server.Store.Load().Writes.Values.All(w => !w.PendingWrite && w.OriginalDateUtc == Recent), "Every backup must be complete");
        }
        );
    }
}
