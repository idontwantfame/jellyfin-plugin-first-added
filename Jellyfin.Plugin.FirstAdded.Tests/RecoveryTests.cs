using Jellyfin.Plugin.FirstAdded;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using static SimulatedServer;

/// <summary>Failed saves, restarts and overlapping changes that the review of the corrections found (AUDIT-001 to 009).</summary>
public static class RecoveryTests
{
    private static async Task<Exception?> FailureOf(Func<Task> action)
    {
        try { await action(); return null; } catch (Exception ex) { return ex; }
    }
    private static async Task<(SimulatedServer Server, Guid Movie)> WithKnownMovieAsync()
    {
        var server = await StartAsync(); var movie = server.AddMovie("1", Old); await server.SettleAsync();
        await server.Service.InitializeAsync(default);
        return (server, movie);
    }
    /// <summary>Holds the plugin back, so that everything the action does is still waiting when the plugin goes on.</summary>
    private static async Task WhileBusyAsync(Action action)
    {
        await Gate.WaitAsync();
        try { action(); } finally { Gate.Release(); }
    }

    public static IEnumerable<(string, Func<Task>)> All(Action<bool, string> check)
    {
        yield return ("[004] A failed restore does not turn the next title edit into a date edit", async () =>
        {
            var (server, movie) = await WithKnownMovieAsync(); using var _ = server;
            server.FailingSaves.Add(movie); server.Refresh(movie, i => i.DateCreated = Recent); await server.SettleAsync();
            check(await FailureOf(() => server.Service.ReconcileAsync(default)) is IOException, "The save must fail again");
            server.FailingSaves.Clear(); await server.RestartAsync();
            server.Edit(movie, i => i.Overview = "Corrected"); await server.SettleAsync(); await server.Service.ReconcileAsync(default);
            check(server.BaselineOf("1") == Old && server.DateOf(movie) == Old, "The stored date must stay");
        }
        );
        yield return ("[004] A failed restore can be rolled back after a restart", async () =>
        {
            var (server, movie) = await WithKnownMovieAsync(); using var _ = server;
            server.FailingSaves.Add(movie); server.Refresh(movie, i => i.DateCreated = Recent); await server.SettleAsync();
            await FailureOf(() => server.Service.ReconcileAsync(default)); server.FailingSaves.Clear(); await server.RestartAsync();
            await server.Service.RollbackAsync(default);
            check(server.DateOf(movie) == Recent && server.Store.Load().Writes.Count == 0, "Nothing may be left to roll back");
        }
        );
        yield return ("[004] A failed rollback does not turn the next title edit into a date edit", async () =>
        {
            var (server, movie) = await WithKnownMovieAsync(); using var _ = server;
            server.Refresh(movie, i => i.DateCreated = Recent); await server.SettleAsync();
            server.FailingSaves.Add(movie); await FailureOf(() => server.Service.RollbackAsync(default)); server.FailingSaves.Clear();
            await server.Service.InitializeAsync(default);
            server.Edit(movie, i => i.Overview = "Corrected"); await server.SettleAsync();
            check(server.BaselineOf("1") == Old && server.DateOf(movie) == Old, "The stored date must stay");
        }
        );
        yield return ("[004] A save that fails after the item was stored is finished later", async () =>
        {
            var (server, movie) = await WithKnownMovieAsync(); using var _ = server;
            server.FailingAfterSave.Add(movie); server.Refresh(movie, i => i.DateCreated = Recent); await server.SettleAsync();
            server.FailingAfterSave.Clear(); server.Edit(movie, i => i.Overview = "Corrected"); await server.SettleAsync();
            check(server.BaselineOf("1") == Old && server.DateOf(movie) == Old, "The stored date must stay");
            await server.Service.ReconcileAsync(default);
            check(!server.Store.Load().Writes.Values.Single().PendingWrite, "The journal entry must be closed");
            await server.Service.RollbackAsync(default); check(server.DateOf(movie) == Recent, "Rollback must still work");
        }
        );
        yield return ("[005] A date edit is kept while the item type is not selected", async () =>
        {
            var (server, movie) = await WithKnownMovieAsync(); using var _ = server;
            server.Config.IncludeMovies = false; server.Edit(movie, i => i.DateCreated = Old.AddDays(9)); await server.SettleAsync();
            check((await server.Service.PreviewAsync(default)).Count == 0, "Preview must not list items that are not selected");
            server.Config.IncludeMovies = true; await server.Service.ReconcileAsync(default);
            check(server.BaselineOf("1") == Old.AddDays(9) && server.DateOf(movie) == Old.AddDays(9), "The user's date must win");
        }
        );
        yield return ("[005] A date edit is kept while the provider IDs are missing", async () =>
        {
            var (server, movie) = await WithKnownMovieAsync(); using var _ = server;
            server.Refresh(movie, i => i.ProviderIds.Clear()); server.Edit(movie, i => i.DateCreated = Old.AddDays(9)); await server.SettleAsync();
            server.Refresh(movie, i => i.SetProviderId(MetadataProvider.Tmdb, "1")); await server.SettleAsync();
            check(server.BaselineOf("1") == Old.AddDays(9) && server.DateOf(movie) == Old.AddDays(9), "The user's date must win");
        }
        );
        yield return ("[005] The same is true after an upgrade gave the title a new Jellyfin ID", async () =>
        {
            var (server, first) = await WithKnownMovieAsync(); using var _ = server;
            server.Remove(first); var movie = server.AddMovie("1", Recent); await server.SettleAsync();
            server.Refresh(movie, i => i.ProviderIds.Clear()); server.Edit(movie, i => i.DateCreated = Old.AddDays(9)); await server.SettleAsync();
            server.Refresh(movie, i => i.SetProviderId(MetadataProvider.Tmdb, "1")); await server.SettleAsync();
            check(server.BaselineOf("1") == Old.AddDays(9) && server.DateOf(movie) == Old.AddDays(9), "The user's date must win");
        }
        );
        yield return ("[005] A date edit in a library that is not selected does not change other libraries", async () =>
        {
            var (server, movie) = await WithKnownMovieAsync(); using var _ = server; var selected = server.Config.LibraryIds;
            server.Config.LibraryIds = [.. selected, server.Unselected.Id.ToString("N")]; var copy = server.AddMovie("1", Old, server.Unselected);
            await server.Service.InitializeAsync(default); await server.SettleAsync(); server.Config.LibraryIds = selected;
            server.Edit(copy, i => i.DateCreated = Old.AddDays(9)); await server.SettleAsync(); await server.Service.ReconcileAsync(default);
            check(server.DateOf(movie) == Old && server.BaselineOf("1") == Old, "The selected copy must keep its date");
            check(server.DateOf(copy) == Old.AddDays(9), "The other copy belongs to the user");
        }
        );
        yield return ("[007] An item that is not selected never joins records of other items", async () =>
        {
            var (server, movie) = await WithKnownMovieAsync(); using var _ = server; var selected = server.Config.LibraryIds;
            server.Config.LibraryIds = [.. selected, server.Unselected.Id.ToString("N")]; var copy = server.AddMovie(null, Old.AddDays(1), server.Unselected);
            server.Refresh(copy, i => i.SetProviderId(MetadataProvider.Imdb, "tt0000001")); await server.SettleAsync();
            await server.Service.InitializeAsync(default); server.Config.LibraryIds = selected;
            server.Refresh(copy, i => i.SetProviderId(MetadataProvider.Tmdb, "1")); server.Edit(copy, i => i.DateCreated = Old.AddDays(9));
            await server.SettleAsync(); await server.Service.ReconcileAsync(default);
            check(server.Store.Load().Records.Count == 2 && server.BaselineOf("1") == Old && server.DateOf(movie) == Old, "Only the selected item counts");
        }
        );
        yield return ("[001] A file replaced while its type was not selected keeps its stored date", async () =>
        {
            var (server, movie) = await WithKnownMovieAsync(); using var _ = server;
            server.Config.IncludeMovies = false; server.Refresh(movie, i => i.DateCreated = Recent); await server.SettleAsync();
            await server.RestartAsync(); server.Config.IncludeMovies = true;
            server.Edit(movie, i => i.Overview = "Corrected"); await server.SettleAsync();
            check(server.BaselineOf("1") == Old && server.DateOf(movie) == Old, "A title edit must not replace the stored date");
        }
        );
        yield return ("[005] A date edit on a locked item counts for records that are joined later", async () =>
        {
            var (server, movie) = await WithKnownMovieAsync(); using var _ = server;
            var other = server.AddMovie(null, Old.AddDays(1)); server.Refresh(other, i => i.SetProviderId(MetadataProvider.Imdb, "tt0000001"));
            await server.SettleAsync(); server.Remove(other);
            server.Refresh(movie, i => { i.SetProviderId(MetadataProvider.Imdb, "tt0000001"); i.IsLocked = true; });
            server.Edit(movie, i => i.DateCreated = Old.AddDays(9)); await server.SettleAsync();
            server.Edit(movie, i => i.IsLocked = false); await server.SettleAsync();
            check(server.BaselineOf("1") == Old.AddDays(9) && server.DateOf(movie) == Old.AddDays(9), "The user's date must win");
        }
        );
        yield return ("[005] A date edit on a new title survives a refresh that overtakes it", async () =>
        {
            var (server, _) = await WithKnownMovieAsync(); using var disposed = server;
            var added = Guid.Empty; var outdated = Task.FromResult(string.Empty);
            await WhileBusyAsync(() =>
            {
                added = server.AddMovie("2", Recent);
                // Waits for the gate before the edit exists, so it always runs before the event of the edit.
                outdated = server.Service.ProcessEventAsync(added, Recent, ItemUpdateType.MetadataDownload, default);
                server.Edit(added, i => i.DateCreated = Old.AddDays(9));
                server.Refresh(added, i => i.DateCreated = Recent.AddDays(1));
            });
            await outdated; await server.SettleAsync(); await server.SettleAsync();
            check(server.BaselineOf("2") == Old.AddDays(9) && server.DateOf(added) == Old.AddDays(9), "The user's date must win");
        }
        );
        yield return ("[002] An older date edit does not overwrite a newer one that is being saved", async () =>
        {
            var (server, movie) = await WithKnownMovieAsync(); using var _ = server; Action finish = () => { };
            await WhileBusyAsync(() =>
            {
                server.Edit(movie, i => i.DateCreated = Old.AddDays(1)); finish = server.BeginEdit(movie, i => i.DateCreated = Old.AddDays(2));
            });
            await server.SettleAsync(); finish(); await server.SettleAsync();
            check(server.BaselineOf("1") == Old.AddDays(2) && server.DateOf(movie) == Old.AddDays(2), "The newest date must win");
            check(server.SavesByItem.Count == 0, "The plugin must not write in between");
        }
        );
        yield return ("[005] A date edit that arrives while the ledger is saved is not forgotten", async () =>
        {
            var (server, movie) = await WithKnownMovieAsync(); using var _ = server;
            server.Store.BeforeSave = () =>
            {
                server.Store.BeforeSave = null;
                server.Edit(movie, i => i.DateCreated = Old.AddDays(2)); server.Refresh(movie, i => i.DateCreated = Recent);
            };
            server.Edit(movie, i => i.DateCreated = Old.AddDays(1)); await server.SettleAsync(); await server.SettleAsync();
            check(server.BaselineOf("1") == Old.AddDays(2) && server.DateOf(movie) == Old.AddDays(2), "The newest date edit must win");
        }
        );
        yield return ("[002] The item in memory shows the restored date", async () =>
        {
            var (server, movie) = await WithKnownMovieAsync(); using var _ = server;
            server.ChangeUnseen(movie, i => i.DateCreated = Recent); server.Browse(movie); await server.Service.ReconcileAsync(default);
            server.Edit(movie, i => i.Overview = "Corrected"); await server.SettleAsync();
            check(server.BaselineOf("1") == Old && server.DateOf(movie) == Old, "The next save must not bring the replacement date back");
        }
        );
        yield return ("[007] Records that are joined while a repair is planned leave a complete ledger", async () =>
        {
            using var server = await StartAsync(); var second = server.AddMovie(null, Recent.AddDays(-10));
            server.Refresh(second, i => i.SetProviderId(MetadataProvider.Imdb, "tt0000001")); var first = server.AddMovie("1", Old);
            await server.SettleAsync(); await server.Service.InitializeAsync(default);
            server.ChangeUnseen(second, i => i.DateCreated = Recent);
            server.ChangeUnseen(first, i => { i.DateCreated = Recent.AddDays(1); i.SetProviderId(MetadataProvider.Imdb, "tt0000001"); }); // Comes after the repair.
            await server.Service.ReconcileAsync(default); await server.RestartAsync(); await server.Service.ReconcileAsync(default);
            check(server.Store.Load().Records.Count == 1, "Both IDs belong to one title");
            check(server.DateOf(first) == Old && server.DateOf(second) == Old, "Both versions must get the earliest date");
        }
        );
        yield return ("[016] A ledger that could not be read again is never written", async () =>
        {
            var (server, movie) = await WithKnownMovieAsync(); using var _ = server;
            await server.RestartAsync(); await server.Service.PreviewAsync(default); var before = File.ReadAllText(server.LedgerPath);
            server.Store.Loaded!.Records.Clear(); server.AddMovie("2", Old); await server.SettleAsync();
            check(File.ReadAllText(server.LedgerPath) == before && server.Log.Exists(l => l.StartsWith("Error", StringComparison.Ordinal)), "The good file must stay");
            await server.Service.ReconcileAsync(default); check(server.BaselineOf("1") == Old && server.BaselineOf("2") == Old, "The next run must work again");
        }
        );
        yield return ("[016] A ledger of a newer version is refused", async () =>
        {
            var (server, _) = await WithKnownMovieAsync(); using var disposed = server;
            server.ChangeLedger(l => l["Version"] = 2); await server.RestartAsync();
            check(await FailureOf(() => server.Service.PreviewAsync(default)) is InvalidDataException, "An unknown format must not be guessed");
        }
        );
        yield return ("[008] An item that was missing during Initialize is protected when it is back", async () =>
        {
            var (server, movie) = await WithKnownMovieAsync(); using var _ = server;
            server.Refresh(movie, i => i.DateCreated = Recent); await server.SettleAsync();
            server.FailingSaves.Add(movie); await FailureOf(() => server.Service.RollbackAsync(default)); server.FailingSaves.Clear();
            server.Hidden.Add(movie); await server.Service.InitializeAsync(default); server.Hidden.Clear();
            server.Refresh(movie, i => i.DateCreated = Recent.AddDays(3)); await server.SettleAsync();
            check(server.DateOf(movie) == Old, "The interrupted rollback must not block it");
        }
        );
        yield return ("[008] An interrupted rollback in a ledger of version 0.1.1.0 waits for Initialize", async () =>
        {
            var (server, movie) = await WithKnownMovieAsync(); using var _ = server;
            server.Refresh(movie, i => i.DateCreated = Recent); await server.SettleAsync();
            server.ChangeLedger(l => l["Writes"]!.AsObject().Single().Value!["PendingRollback"] = true);
            await server.RestartAsync(); server.Refresh(movie, i => i.DateCreated = Recent.AddDays(3)); await server.SettleAsync();
            check((await server.Service.PreviewAsync(default)).Single().Action == "Rollback pending" && server.DateOf(movie) == Recent.AddDays(3),
                "The rollback was requested, so the item must be left alone");
            await server.Service.InitializeAsync(default); await server.Service.ReconcileAsync(default);
            check(server.DateOf(movie) == Old, "Initialize must end it");
        }
        );
        yield return ("[008] A rollback that cannot be saved changes nothing", async () =>
        {
            var (server, movie) = await WithKnownMovieAsync(); using var _ = server;
            server.Store.FailAfter = 0; check(await FailureOf(() => server.Service.RollbackAsync(default)) is IOException, "It must fail visibly");
            server.Store.FailAfter = null; server.Refresh(movie, i => i.DateCreated = Recent); await server.SettleAsync();
            check(server.DateOf(movie) == Old, "Preservation must go on as the file says");
        }
        );
        yield return ("[008] A rollback without anything to restore still ends preservation", async () =>
        {
            var (server, movie) = await WithKnownMovieAsync(); using var _ = server;
            await server.Service.RollbackAsync(default); await server.RestartAsync();
            server.Refresh(movie, i => i.DateCreated = Recent); await server.SettleAsync();
            check(server.DateOf(movie) == Recent && server.Store.Load().InitializedScopes.Count == 0, "It must also hold after a restart");
        }
        );
        yield return ("[008] A rollback stops when the libraries are initialized again", async () =>
        {
            using var server = await StartAsync(); var movies = Enumerable.Range(1, 120).Select(n => server.AddMovie(n.ToString(), Old)).ToList();
            await server.Service.InitializeAsync(default); foreach (var movie in movies) server.ChangeUnseen(movie, i => i.DateCreated = Recent);
            await server.Service.ReconcileAsync(default); Task? initialize = null;
            server.DuringSave = _ => { initialize ??= server.Service.InitializeAsync(default); return Task.CompletedTask; };
            var result = await server.Service.RollbackAsync(default); await initialize!;
            check(result.Restored < movies.Count && movies.Exists(m => server.DateOf(m) == Old), "Later batches must not run");
            await server.Service.ReconcileAsync(default); check(movies.TrueForAll(m => server.DateOf(m) == Old), "Preservation must win");
        }
        );
        yield return ("[control] Items outside the selected libraries are never recorded or changed", async () =>
        {
            var (server, _) = await WithKnownMovieAsync(); using var disposed = server;
            var unknown = server.AddMovie("2", Old, server.Unselected); var version = server.AddMovie("1", Recent, server.Unselected);
            await server.SettleAsync(); await server.Service.InitializeAsync(default); await server.Service.ReconcileAsync(default);
            check(server.BaselineOf("2") is null && server.DateOf(version) == Recent && server.SavesByItem.Count == 0, "Only the selected library counts");
        }
        );
        yield return ("[control] Local times are converted to UTC", () =>
        {
            var before = Environment.GetEnvironmentVariable("TZ");
            try
            {
                Environment.SetEnvironmentVariable("TZ", "Asia/Tokyo"); TimeZoneInfo.ClearCachedData();
                check(IdentityBuilder.Utc(new DateTime(2026, 5, 1, 9, 0, 0, DateTimeKind.Local)) == new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc), "Nine hours");
            }
            finally { Environment.SetEnvironmentVariable("TZ", before); TimeZoneInfo.ClearCachedData(); }
            return Task.CompletedTask;
        }
        );
    }
}
