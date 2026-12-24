using System.Text.Json;
using Jellyfin.Plugin.FirstAdded;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using static SimulatedServer;

/// <summary>Which files count as the same title, and how Preview explains the others (pull requests 1, 2, 3 and 7).</summary>
public static class MatchingTests
{
    private const string SharedImdb = "tt0012001";

    private static TestEpisode Combined(this Fixture f, Series series, int season, int first, int last, DateTime date)
    {
        var item = f.Episode(series, season, first, date); item.IndexNumberEnd = last; return item;
    }
    private static TestEpisode WithImdb(this TestEpisode item, string imdb = SharedImdb)
    {
        item.SetProviderId(MetadataProvider.Imdb, imdb); return item;
    }
    private static Series SeriesWithoutIds(this Fixture f)
    {
        var series = f.Series("1"); series.ProviderIds.Clear(); return series;
    }
    /// <summary>A ledger as version 0.1.2.0 wrote it for an episode that had only an IMDb ID.</summary>
    private static void SaveOldLedger(this Fixture f, params TestEpisode[] seenItems)
    {
        var state = new LedgerState(); var record = new AddedRecord { Keys = ["episode:imdb=" + SharedImdb], FirstAddedUtc = Old };
        state.Records.Add(record.Id, record); state.InitializedScopes.Add(f.Folder.Id.ToString("N") + ":Episode");
        foreach (var item in seenItems) state.Observations[item.Id.ToString("N")] = new() { RecordId = record.Id, LastDateUtc = Old };
        f.Store.Save(state); f.Restart();
    }

    public static IEnumerable<(string, Func<Task>)> All(Action<bool, string> check)
        => CombinedFiles(check).Concat(SharedImdbIds(check)).Concat(OldestFirst(check)).Concat(PreviewReasons(check));

    private static IEnumerable<(string, Func<Task>)> CombinedFiles(Action<bool, string> check)
    {
        yield return ("[PR 1] A combined file keeps its date when the same range is replaced", async () =>
        {
            using var f = new Fixture(); var series = f.Series("310"); var original = f.Combined(series, 1, 1, 3, Old);
            original.SetProviderId(MetadataProvider.Tmdb, "9910"); await f.Service.InitializeAsync(default); f.Restart(); f.Items.Remove(original);
            var upgrade = f.Combined(series, 1, 1, 3, Recent); upgrade.SetProviderId(MetadataProvider.Tmdb, "9911");
            var others = new[] { f.Combined(series, 1, 1, 2, Recent), f.Combined(series, 2, 1, 3, Recent), f.Combined(f.Series("311"), 1, 1, 3, Recent) };
            await f.Service.ReconcileAsync(default);
            check(upgrade.DateCreated == Old && upgrade.Writes == 1, "The same range must keep its date");
            check(others.All(o => o.DateCreated == Recent && o.Writes == 0), "Another range, season or series must stay new");
            check((await f.Service.RollbackAsync(default)).Restored == 1 && upgrade.DateCreated == Recent, "Rollback must work for combined files");
        }
        );
        yield return ("[PR 1] Splitting or merging files never passes a date on", async () =>
        {
            using var f = new Fixture(); var series = f.Series("320"); var combined = f.Combined(series, 1, 1, 2, Old);
            combined.SetProviderId(MetadataProvider.Tmdb, "9920"); var third = f.Episode(series, 1, 3, Old); var fourth = f.Episode(series, 1, 4, Old);
            await f.Service.InitializeAsync(default); f.Items.Remove(combined); f.Items.Remove(third); f.Items.Remove(fourth);
            var first = f.Episode(series, 1, 1, Recent); first.SetProviderId(MetadataProvider.Tmdb, "9920");
            var parts = new[] { first, f.Episode(series, 1, 2, Recent), f.Combined(series, 1, 3, 4, Recent) };
            await f.Service.ReconcileAsync(default);
            check(parts.All(p => p.DateCreated == Recent && p.Writes == 0), "Split and merged files must stay new");
        }
        );
        yield return ("[PR 1] A range that changes in place is a conflict until Initialize accepts it", async () =>
        {
            using var f = new Fixture(); var item = f.Combined(f.Series("350"), 1, 1, 2, Old); await f.Service.InitializeAsync(default);
            item.IndexNumberEnd = 3; item.DateCreated = Recent;
            check(await f.Event(item) == "Identity conflict" && item.Writes == 0, "Another range is another title");
            item.IndexNumberEnd = 2; check(await f.Event(item) == "Restored" && item.DateCreated == Old, "The recorded range must still count");
            item.IndexNumberEnd = 3; await f.Service.InitializeAsync(default); item.DateCreated = Recent;
            check(await f.Event(item) == "Restored" && item.DateCreated == Old, "Initialize must accept the new range");
        }
        );
        yield return ("[PR 1] A combined file without series IDs or with a reversed range is skipped", async () =>
        {
            using var f = new Fixture(); var loose = f.Combined(f.SeriesWithoutIds(), 1, 1, 2, Old).WithImdb();
            var reversed = f.Combined(f.Series("331"), 1, 3, 2, Old);
            var orphan = f.Combined(f.Series("332"), 1, 1, 2, Old); orphan.SeriesId = Guid.Empty;
            await f.Service.InitializeAsync(default); await f.Service.ReconcileAsync(default);
            check(f.Store.Load().Records.Count == 0 && new[] { loose, reversed, orphan }.All(i => i.Writes == 0), "Its own IDs may describe only the first episode");
        }
        );
    }

    private static IEnumerable<(string, Func<Task>)> SharedImdbIds(Action<bool, string> check)
    {
        yield return ("[PR 2] Episodes that share an IMDb ID keep their own dates", async () =>
        {
            using var f = new Fixture(); var series = f.Series("120");
            var first = f.Episode(series, 1, 1, Old).WithImdb(); var second = f.Episode(series, 1, 2, Old.AddDays(1)).WithImdb();
            check((await f.Service.InitializeAsync(default)).Recorded == 2, "Both episodes must be recorded");
            f.Items.Remove(first); f.Items.Remove(second); f.Restart();
            var upgrades = new[] { f.Episode(series, 1, 2, Recent).WithImdb(), f.Episode(series, 1, 1, Recent).WithImdb() };
            await f.Service.ReconcileAsync(default);
            check(upgrades[0].DateCreated == Old.AddDays(1) && upgrades[1].DateCreated == Old, "Each upgrade must get its own date");
        }
        );
        yield return ("[PR 2] Without series IDs, the IMDb ID counts together with the episode number", async () =>
        {
            using var f = new Fixture(); var series = f.SeriesWithoutIds(); var first = f.Episode(series, 1, 1, Old).WithImdb();
            await f.Service.InitializeAsync(default); f.Items.Remove(first);
            var upgrade = f.Episode(series, 1, 1, Recent).WithImdb(); var newEpisode = f.Episode(series, 1, 2, Recent).WithImdb();
            await f.Service.ReconcileAsync(default);
            check(upgrade.DateCreated == Old, "An upgrade must keep its date");
            check(newEpisode.DateCreated == Recent && newEpisode.Writes == 0, "A new episode must stay new");
        }
        );
        yield return ("[PR 2] An episode keeps its record when better IDs arrive later", async () =>
        {
            using var f = new Fixture(); var series = f.SeriesWithoutIds(); var item = f.Episode(series, 1, 1, Old).WithImdb();
            await f.Service.InitializeAsync(default); series.SetProviderId(MetadataProvider.Tvdb, "77"); item.DateCreated = Recent;
            check(await f.Event(item) == "Restored" && item.DateCreated == Old, "The same item must stay with its record");
            f.Items.Remove(item); var upgrade = f.Episode(series, 1, 1, Recent);
            check(await f.Event(upgrade) == "Restored" && upgrade.DateCreated == Old, "The better ID must be learned");
            check(f.Store.Load().Records.Count == 1, "There must be one record");
        }
        );
        yield return ("[PR 2] A replacement with better IDs than the original keeps the date", async () =>
        {
            using var f = new Fixture(); var series = f.SeriesWithoutIds(); var item = f.Episode(series, 1, 1, Old).WithImdb();
            await f.Service.InitializeAsync(default); f.Items.Remove(item);
            var upgrade = f.Episode(series, 1, 1, Recent).WithImdb(); upgrade.SetProviderId(MetadataProvider.Tvdb, "5");
            var other = f.Episode(series, 1, 2, Recent).WithImdb(); other.SetProviderId(MetadataProvider.Tvdb, "6");
            await f.Service.ReconcileAsync(default);
            check(upgrade.DateCreated == Old && other.DateCreated == Recent, "Only the same episode number may get the date");
            f.Items.Remove(upgrade); var next = f.Episode(series, 1, 1, Recent); next.SetProviderId(MetadataProvider.Tvdb, "5");
            check(await f.Event(next) == "Restored" && next.DateCreated == Old && f.Store.Load().Records.Count == 2, "The better ID must be learned");
        }
        );
        yield return ("[PR 2] An upgrade that first has only its IMDb ID gets its date when the other IDs arrive", async () =>
        {
            using var f = new Fixture(); var series = f.Series("78"); var item = f.Episode(series, 1, 1, Old).WithImdb();
            await f.Service.InitializeAsync(default); f.Items.Remove(item); series.ProviderIds.Clear();
            var upgrade = f.Episode(series, 1, 1, Recent).WithImdb(); await f.Event(upgrade);
            series.SetProviderId(MetadataProvider.Tvdb, "78"); await f.Service.ReconcileAsync(default);
            check(upgrade.DateCreated == Old && f.Store.Load().Records.Count == 1, "The records must be joined with the first date");
        }
        );
        yield return ("[PR 2] A ledger of version 0.1.2.0 keeps the dates of its IMDb-only episodes", async () =>
        {
            using var f = new Fixture(); var series = f.SeriesWithoutIds(); var item = f.Episode(series, 1, 1, Recent).WithImdb(); f.SaveOldLedger(item);
            check(await f.Event(item) == "Restored" && item.DateCreated == Old, "A known item must keep its record");
            f.Items.Remove(item); var upgrade = f.Episode(series, 1, 1, Recent).WithImdb(); var other = f.Episode(series, 1, 2, Recent).WithImdb();
            await f.Service.ReconcileAsync(default);
            check(upgrade.DateCreated == Old && other.DateCreated == Recent, "The episode number must be learned from the known item");
        }
        );
        yield return ("[PR 2] A known item of a 0.1.2.0 ledger keeps its record when better IDs arrive, a new one does not get it", async () =>
        {
            using var f = new Fixture(); var series = f.SeriesWithoutIds(); var item = f.Episode(series, 1, 1, Recent).WithImdb(); f.SaveOldLedger(item);
            series.SetProviderId(MetadataProvider.Tvdb, "79"); var other = f.Episode(series, 1, 2, Recent).WithImdb();
            check(await f.Event(other) == "Recorded" && other.DateCreated == Recent, "The IMDb ID alone must not pass the date on");
            check(await f.Event(item) == "Restored" && item.DateCreated == Old, "The known item must stay with its record");
        }
        );
        yield return ("[PR 2] Episodes that version 0.1.2.0 put into one record can be separated", async () =>
        {
            using var f = new Fixture(); var series = f.SeriesWithoutIds();
            var first = f.Episode(series, 1, 1, Old).WithImdb(); var second = f.Episode(series, 1, 2, Old).WithImdb(); f.SaveOldLedger(first, second);
            await f.Service.ReconcileAsync(default);
            var row = (await f.Service.PreviewAsync(default)).Single(r => r.ItemId == second.Id.ToString("N"));
            check(row.Action == "Identity conflict", "The second episode must be reported");
            await f.Service.InitializeAsync(default); second.DateCreated = Recent; await f.Event(second, ItemUpdateType.MetadataEdit);
            check(f.Store.Load().Records.Count == 2 && first.DateCreated == Old && second.DateCreated == Recent, "Initialize must give it its own record");
        }
        );
        yield return ("[PR 2] A journal without an observation still finds its record", async () =>
        {
            using var f = new Fixture(); var item = f.Episode(f.SeriesWithoutIds(), 1, 1, Recent).WithImdb(); f.SaveOldLedger();
            var state = f.Store.Load(); var id = item.Id.ToString("N");
            state.Writes[id] = new() { ItemId = id, RecordId = state.Records.Keys.Single(), OriginalDateUtc = Recent, PreviousDateUtc = Recent, AppliedDateUtc = Old, PendingWrite = true };
            f.Store.Save(state); f.Restart(); await f.Service.ReconcileAsync(default);
            check(item.DateCreated == Old && f.Store.Load().Records.Count == 1, "The interrupted write must be finished");
        }
        );
    }

    private static IEnumerable<(string, Func<Task>)> OldestFirst(Action<bool, string> check)
    {
        yield return ("[PR 7] A sweep that finds several copies of a new title records the earliest date", async () =>
        {
            foreach (var position in new[] { 0, 70, 139 })
            {
                using var server = new SimulatedServer(); await server.Service.InitializeAsync(default);
                var copies = Enumerable.Range(0, 140).Select(n => server.AddMovie("1", n == position ? Old : Recent.AddMinutes(-n))).ToList();
                var locked = server.AddMovie("1", Old.AddDays(-2)); server.ChangeUnseen(locked, i => i.IsLocked = true);
                await server.Service.ReconcileAsync(default);
                check(server.BaselineOf("1") == Old && copies.TrueForAll(c => server.DateOf(c) == Old), $"The oldest copy is number {position}");
                check(server.DateOf(locked) == Old.AddDays(-2), "A locked copy must not count or change");
                var later = server.AddMovie("1", Old.AddDays(-1)); await server.Service.ReconcileAsync(default);
                check(server.DateOf(later) == Old && server.BaselineOf("1") == Old, "A recorded date must not change later");
            }
        }
        );
        yield return ("[PR 7] The same is true for copies that are reported together", async () =>
        {
            using var server = await StartAsync(); await server.Service.InitializeAsync(default); var copies = new List<Guid>();
            await Gate.WaitAsync();
            try
            {
                server.AddMovie("9", Recent); await Task.Delay(50); // The worker waits with this one, so the next ones share a batch.
                copies.Add(server.AddMovie("1", Recent)); copies.Add(server.AddMovie("1", Old));
            }
            finally { Gate.Release(); }
            await server.SettleAsync(); await server.SettleAsync();
            check(server.BaselineOf("1") == Old && copies.TrueForAll(c => server.DateOf(c) == Old), "The earliest date must count");
        }
        );
    }

    private static IEnumerable<(string, Func<Task>)> PreviewReasons(Action<bool, string> check)
    {
        yield return ("[PR 3] Preview explains skipped items of the selected libraries", async () =>
        {
            using var server = new SimulatedServer(); var known = server.AddMovie("1", Old); var saves = server.Store.Saves;
            var noIds = server.AddMovie(null, Old); var noPath = server.AddMovie("2", Old); server.ChangeUnseen(noPath, i => i.Path = "");
            var noNumber = server.AddEpisode(Guid.Empty, 1, 1, Old); server.ChangeUnseen(noNumber, i => i.IndexNumber = null);
            var reversed = server.AddEpisode(Guid.Empty, 1, 3, Old); server.ChangeUnseen(reversed, i => ((Episode)i).IndexNumberEnd = 2);
            var noSeries = server.AddEpisode(Guid.Empty, 1, 1, Old); server.ChangeUnseen(noSeries, i => ((Episode)i).IndexNumberEnd = 2);
            var elsewhere = server.AddMovie(null, Old, server.Unselected);
            var rows = (await server.Service.PreviewAsync(default)).ToDictionary(r => Guid.Parse(r.ItemId));
            check(rows.Count == 6 && !rows.ContainsKey(elsewhere) && rows[known].Reason is null, "Only selected items belong into the list");
            foreach (var (id, reason) in new[] { (noIds, "no usable provider ID"), (noPath, "no file path"), (noNumber, "no season or episode number"),
                (reversed, "the episode range is invalid"), (noSeries, "a combined file needs a series with provider IDs") })
                check(rows[id].Action == "Skipped" && rows[id].Reason == reason, $"Expected \"{reason}\", but got \"{rows[id].Reason}\"");
            server.Config.IncludeEpisodes = false;
            check((await server.Service.PreviewAsync(default)).Count == 3 && server.Store.Saves == saves, "Item types count, and Preview never saves");
        }
        );
        yield return ("[PR 3] Preview and the log tell why an identity conflicts", async () =>
        {
            using var server = await StartAsync(); var moved = server.AddMovie("1", Old); var both = server.AddMovie("2", Old); server.AddMovie("3", Old);
            server.Refresh(both, i => i.SetProviderId(MetadataProvider.Imdb, "tt0000002")); await server.SettleAsync(); await server.Service.InitializeAsync(default);
            server.Refresh(moved, i => i.SetProviderId(MetadataProvider.Tmdb, "99"));
            var other = server.AddMovie("4", Recent); server.Refresh(other, i => i.SetProviderId(MetadataProvider.Imdb, "tt0000002")); await server.SettleAsync();
            var rows = (await server.Service.PreviewAsync(default)).ToDictionary(r => Guid.Parse(r.ItemId));
            check(rows[moved] is { Action: "Identity conflict", Reason: "its provider IDs have changed since it was recorded" }, "A changed match must be named");
            check(rows[both].Reason is null && rows[other] is { Action: "Identity conflict", Reason: "its provider IDs contradict a recorded title" }, "A contradiction must be named");
            var third = rows.Values.Single(r => r.CurrentDateUtc == Old && r.ItemId != moved.ToString("N") && r.ItemId != both.ToString("N"));
            server.Refresh(Guid.Parse(third.ItemId), i => i.SetProviderId(MetadataProvider.Imdb, "tt0000002")); await server.SettleAsync();
            check((await server.Service.PreviewAsync(default)).Single(r => r.ItemId == third.ItemId).Reason == "its provider IDs contradict a recorded title",
                "An added ID of another title is a contradiction, not a changed match");
            check(server.Log.Exists(l => l.StartsWith("Warning", StringComparison.Ordinal) && l.Contains("have changed since it was recorded", StringComparison.Ordinal)), "The log must say it too");
        }
        );
        yield return ("[PR 3] Rows without a reason look as before", () =>
        {
            check(!JsonSerializer.Serialize(new DatePreview("id", "Name", Old, Old, "Keep")).Contains("Reason", StringComparison.Ordinal), "The field must be left out");
            return Task.CompletedTask;
        }
        );
    }
}
