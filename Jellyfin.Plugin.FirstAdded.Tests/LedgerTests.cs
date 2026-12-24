using System.Text.Json.Nodes;
using Jellyfin.Plugin.FirstAdded;
using Jellyfin.Plugin.FirstAdded.Configuration;
using MediaBrowser.Model.Entities;
using static SimulatedServer;

/// <summary>Identities, the ledger file, and the plugin's entry points (AUDIT-007, 016, 017, 018).</summary>
public static class LedgerTests
{
    private static async Task<Exception?> FailureOf(Func<Task> action)
    {
        try { await action(); return null; } catch (Exception ex) { return ex; }
    }

    public static IEnumerable<(string, Func<Task>)> All(Action<bool, string> check)
    {
        yield return ("[007] Initialize accepts a corrected match and frees the wrong title", async () =>
        {
            using var server = await StartAsync(); var movie = server.AddMovie("555", Old); await server.Service.InitializeAsync(default);
            server.Refresh(movie, i => i.SetProviderId(MetadataProvider.Tmdb, "777")); await server.SettleAsync();
            check((await server.Service.PreviewAsync(default)).Single().Action == "Identity conflict", "Until then the item must be skipped");
            await server.Service.InitializeAsync(default);
            check(server.BaselineOf("777") == Old && server.BaselineOf("555") is null, "The date must move to the corrected title");
            server.Remove(movie); var upgrade = server.AddMovie("777", Recent); var real = server.AddMovie("555", Recent); await server.SettleAsync();
            check(server.DateOf(upgrade) == Old, "An upgrade of the corrected title must keep its date");
            check(server.DateOf(real) == Recent, "The title of the wrong match must count as new");
        }
        );
        yield return ("[007] A corrected match keeps the stored date and the backup of a repaired item", async () =>
        {
            using var server = await StartAsync(); var movie = server.AddMovie("555", Old); await server.Service.InitializeAsync(default);
            server.Refresh(movie, i => i.DateCreated = Recent); await server.SettleAsync();
            server.Refresh(movie, i => { i.SetProviderId(MetadataProvider.Tmdb, "777"); i.DateCreated = Recent.AddDays(3); }); await server.SettleAsync();
            check(server.DateOf(movie) == Recent.AddDays(3), "A conflicting item must not be written");
            await server.Service.InitializeAsync(default); await server.Service.ReconcileAsync(default);
            check(server.DateOf(movie) == Old && server.BaselineOf("777") == Old, "The date of this item must survive the correction");
            await server.RestartAsync();
            check((await server.Service.RollbackAsync(default)).Restored == 1, "Rollback must still know the item");
        }
        );
        yield return ("[007] A match corrected to a title that is already known joins that title", async () =>
        {
            using var server = await StartAsync(); var known = server.AddMovie("777", Old); var wrong = server.AddMovie("555", Recent);
            await server.Service.InitializeAsync(default);
            server.Refresh(wrong, i => i.SetProviderId(MetadataProvider.Tmdb, "777")); await server.SettleAsync();
            await server.Service.InitializeAsync(default); await server.Service.ReconcileAsync(default);
            check(server.DateOf(wrong) == Old && server.DateOf(known) == Old, "Both versions must share the first date");
            check(server.Store.Load().Records.Count == 1, "The record of the wrong match must be gone");
        }
        );
        yield return ("[007] A record used by other items stays when one item is corrected", async () =>
        {
            using var server = await StartAsync(); server.AddMovie("555", Old); var wrong = server.AddMovie("555", Old);
            await server.Service.InitializeAsync(default);
            server.Refresh(wrong, i => i.SetProviderId(MetadataProvider.Tmdb, "777")); await server.SettleAsync();
            await server.Service.InitializeAsync(default);
            check(server.BaselineOf("555") == Old && server.BaselineOf("777") == Old, "Both titles must have their own record");
        }
        );
        yield return ("[007] Provider IDs that arrive in two steps lead to the known title", async () =>
        {
            using var server = await StartAsync(); var original = server.AddMovie("1", Old); await server.Service.InitializeAsync(default);
            server.Remove(original); var upgrade = server.AddMovie(null, Recent);
            server.Refresh(upgrade, i => i.SetProviderId(MetadataProvider.Imdb, "tt0000001")); await server.SettleAsync();
            server.Refresh(upgrade, i => i.SetProviderId(MetadataProvider.Tmdb, "1")); await server.SettleAsync();
            check(server.DateOf(upgrade) == Old, "The complete identity must restore the first date");
            await server.RestartAsync(); var state = server.Store.Load();
            check(state.Records.Count == 1 && state.Records.Values.Single().Keys.Count == 2, "Both identities must share one record");
        }
        );
        yield return ("[007] Records that several items use are joined only by Initialize", async () =>
        {
            using var server = await StartAsync(); var a = server.AddMovie("1", Old); server.AddMovie("1", Old);
            for (var n = 0; n < 2; n++)
                server.Refresh(server.AddMovie(null, Recent), i => i.SetProviderId(MetadataProvider.Imdb, "tt0000001"));
            await server.Service.InitializeAsync(default);
            server.Refresh(a, i => i.SetProviderId(MetadataProvider.Imdb, "tt0000001")); await server.SettleAsync();
            check(server.Store.Load().Records.Count == 2, "An event must not join records that others rely on");
            await server.Service.InitializeAsync(default);
            check(server.Store.Load().Records.Values.Single().FirstAddedUtc == Old, "Initialize must join them with the earliest date");
        }
        );
        yield return ("[007] Contradicting provider IDs are never joined", async () =>
        {
            using var server = await StartAsync(); var a = server.AddMovie("1", Old); var b = server.AddMovie("2", Recent);
            server.Refresh(a, i => i.SetProviderId(MetadataProvider.Imdb, "tt0000001")); server.Refresh(b, i => i.SetProviderId(MetadataProvider.Imdb, "tt0000002"));
            await server.Service.InitializeAsync(default);
            server.Refresh(b, i => i.SetProviderId(MetadataProvider.Imdb, "tt0000001")); await server.SettleAsync(); await server.Service.ReconcileAsync(default);
            check(server.Store.Load().Records.Count == 2 && server.DateOf(b) == Recent, "Two different titles must stay apart");
        }
        );
        yield return ("[016] One date in the future affects only its own title", async () =>
        {
            using var server = await StartAsync(); var bad = server.AddMovie("1", Old); var good = server.AddMovie("2", Old); await server.Service.InitializeAsync(default);
            server.ChangeLedger(l =>
            {
                foreach (var record in l["Records"]!.AsObject().Select(r => r.Value!).Where(r => r["Keys"]![0]!.GetValue<string>() == "movie:tmdb=1"))
                    record["FirstAddedUtc"] = DateTime.UtcNow.AddDays(400);
            });
            await server.RestartAsync(); server.Refresh(bad, i => i.DateCreated = Recent); server.Refresh(good, i => i.DateCreated = Recent); await server.SettleAsync();
            check(server.DateOf(good) == Old, "The other title must still be protected");
            check(server.DateOf(bad) == Recent && server.SavesByItem.GetValueOrDefault(bad) == 0, "An impossible date must never be written");
            await server.Service.InitializeAsync(default);
            check(server.BaselineOf("1") == Recent, "Initialize must replace a date that cannot be used");
        }
        );
        yield return ("[016] Dates that can only come from damage still stop everything", async () =>
        {
            using var server = await StartAsync(); server.AddMovie("1", Old); await server.Service.InitializeAsync(default);
            server.ChangeLedger(l => l["Records"]!.AsObject().First().Value!["FirstAddedUtc"] = "0001-01-01T00:00:00Z"); await server.RestartAsync();
            check(await FailureOf(() => server.Service.ReconcileAsync(default)) is InvalidDataException, "A damaged ledger must not be used");
        }
        );
        yield return ("[017] A missing ledger next to its backup is an error, not a new installation", async () =>
        {
            using var server = await StartAsync(); var movie = server.AddMovie("1", Old); await server.Service.InitializeAsync(default);
            server.Refresh(movie, i => i.DateCreated = Recent); await server.SettleAsync();
            var previous = File.ReadAllBytes(server.PreviousLedgerPath); File.Delete(server.LedgerPath); await server.RestartAsync();
            var failure = await FailureOf(() => server.Service.InitializeAsync(default));
            check(failure is InvalidDataException && failure.Message.Contains("ledger.previous.json", StringComparison.Ordinal), "The message must name the backup");
            check(!File.Exists(server.LedgerPath) && File.ReadAllBytes(server.PreviousLedgerPath).SequenceEqual(previous), "Nothing may be overwritten");
            File.Delete(server.PreviousLedgerPath);
            check((await server.Service.InitializeAsync(default)).Recorded == 1, "Without both files the plugin must start over");
        }
        );
        yield return ("[018] Entries of deleted items are dropped after the waiting time, records stay", async () =>
        {
            using var server = await StartAsync(); var movie = server.AddMovie("1", Old); await server.Service.InitializeAsync(default);
            for (var n = 0; n < 5; n++) { server.Remove(movie); movie = server.AddMovie("1", Recent.AddMinutes(n)); await server.SettleAsync(); }
            await server.Service.ReconcileAsync(default);
            check(server.Store.Load().Observations.Count == 6 && server.Store.Load().Writes.Count == 5, "Fresh entries must stay");
            server.ChangeLedger(l =>
            {
                foreach (var entry in l["Observations"]!.AsObject().Select(o => o.Value!).Where(o => o["MissingSinceUtc"] is not null))
                    entry["MissingSinceUtc"] = DateTime.UtcNow.AddDays(-31);
            });
            await server.RestartAsync(); await server.Service.ReconcileAsync(default); var state = server.Store.Load();
            check(state.Observations.Count == 1 && state.Observations.ContainsKey(movie.ToString("N"))
                && state.Writes.Count == 1 && state.Writes.ContainsKey(movie.ToString("N")), "Only the present item may be left");
            check(server.BaselineOf("1") == Old, "The first date must stay");
            server.Remove(movie); server.AddMovie("2", Old); await server.SettleAsync(); await server.Service.ReconcileAsync(default);
            server.ChangeLedger(l => l["Observations"]![movie.ToString("N")]!["MissingSinceUtc"] = DateTime.UtcNow.AddDays(-31));
            await server.RestartAsync(); await server.Service.ReconcileAsync(default);
            check(server.Store.Load().Observations.ContainsKey(movie.ToString("N")), "A record must keep its last entry"); var again = server.AddMovie("1", Recent); await server.SettleAsync();
            check(server.DateOf(again) == Old, "A title that comes back later must still get its first date");
        }
        );
        yield return ("[018] An item that comes back in time keeps its backup", async () =>
        {
            using var server = await StartAsync(); var movie = server.AddMovie("1", Old); await server.Service.InitializeAsync(default);
            server.Refresh(movie, i => i.DateCreated = Recent); await server.SettleAsync();
            server.Hidden.Add(movie); await server.Service.ReconcileAsync(default);
            check(server.Store.Load().Writes.Count == 1, "A missing item must not lose its backup at once");
            server.Hidden.Clear(); await server.Service.ReconcileAsync(default);
            check(!File.ReadAllText(server.LedgerPath).Contains("MissingSinceUtc", StringComparison.Ordinal), "The waiting time must end when the item is back");
            check((await server.Service.RollbackAsync(default)).Restored == 1, "Rollback must still work");
        }
        );
        yield return ("[control] A ledger written by version 0.1.1.0 is read and stays version 1", async () =>
        {
            using var server = await StartAsync(); var movie = server.AddMovie("1", Recent); await server.SettleAsync();
            var record = Guid.NewGuid().ToString("N"); var id = movie.ToString("N");
            Directory.CreateDirectory(Path.GetDirectoryName(server.LedgerPath)!);
            File.WriteAllText(server.LedgerPath, new JsonObject
            {
                ["Version"] = 1,
                ["InitializedScopes"] = new JsonArray(server.Selected.Id.ToString("N") + ":Movie"),
                ["Records"] = new JsonObject { [record] = new JsonObject { ["Id"] = record, ["Keys"] = new JsonArray("movie:tmdb=1"), ["FirstAddedUtc"] = Old } },
                ["Observations"] = new JsonObject { [id] = new JsonObject { ["RecordId"] = record, ["LastDateUtc"] = Old } },
                ["Writes"] = new JsonObject(),
            }.ToJsonString());
            await server.RestartAsync();
            check((await server.Service.ReconcileAsync(default)).Restored == 1 && server.DateOf(movie) == Old, "The stored date must be used");
            check(server.Store.Load().Version == 1, "Version 0.1.1.0 must still be able to read the file");
        }
        );
        yield return ("[control] Settings are validated and the scheduled task runs a sweep", async () =>
        {
            using var server = await StartAsync(); var movie = server.AddMovie("1", Old); await server.Service.InitializeAsync(default);
            check(await FailureOf(() => Task.Run(() => server.Plugin.UpdateConfiguration(new PluginConfiguration { LibraryIds = new() { "none" } }))) is ArgumentException,
                "An invalid library ID must be refused");
            var id = server.Selected.Id;
            server.Plugin.UpdateConfiguration(new PluginConfiguration { Enabled = true, LibraryIds = new() { id.ToString("D"), id.ToString("N") } });
            check(server.Config.LibraryIds.Single() == id.ToString("N"), "Library IDs must be stored once and in one form");
            server.ChangeUnseen(movie, i => i.DateCreated = Recent);
            await new PreserveDatesTask(server.Service).ExecuteAsync(new Progress<double>(), default);
            check(server.DateOf(movie) == Old, "The task must restore the date");
        }
        );
    }
}
