using static SimulatedServer;

/// <summary>What counts as a manual date edit, and that such an edit is never lost (AUDIT-001, 005, 006, 015).</summary>
public static class ManualEditTests
{
    public static IEnumerable<(string, Func<Task>)> All(Action<bool, string> check)
    {
        yield return ("[001] A title edit on an item that still waits for its repair keeps the stored date", async () =>
        {
            using var server = await StartAsync(); var movie = server.AddMovie("1", Old); await server.Service.InitializeAsync(default);
            server.Config.Enabled = false;
            server.Refresh(movie, i => i.DateCreated = Recent); await server.SettleAsync();
            server.Edit(movie, i => i.Overview = "Corrected text"); await server.SettleAsync();
            server.Config.Enabled = true; await server.Service.ReconcileAsync(default);
            check(server.BaselineOf("1") == Old, "An edit that leaves the date alone must not replace the stored date");
            check(server.DateOf(movie) == Old && server.Stored(movie).Overview == "Corrected text", "The date must be restored and the text kept");
        }
        );
        yield return ("[001] The same title edit after a restart keeps the stored date", async () =>
        {
            using var server = await StartAsync(); var movie = server.AddMovie("1", Old); await server.Service.InitializeAsync(default);
            server.Config.Enabled = false;
            server.Refresh(movie, i => i.DateCreated = Recent); await server.SettleAsync();
            await server.RestartAsync();
            server.Edit(movie, i => i.Overview = "Corrected text"); await server.SettleAsync();
            server.Config.Enabled = true; await server.Service.ReconcileAsync(default);
            check(server.BaselineOf("1") == Old && server.DateOf(movie) == Old, "The date seen before the restart must be remembered");
        }
        );
        yield return ("[001] Unlocking an item in the editor keeps the stored date", async () =>
        {
            using var server = await StartAsync(); var movie = server.AddMovie("1", Old); await server.Service.InitializeAsync(default);
            server.Edit(movie, i => i.IsLocked = true); await server.SettleAsync();
            server.Refresh(movie, i => i.DateCreated = Recent); await server.SettleAsync();
            check(server.DateOf(movie) == Recent, "A locked item must not be written");
            server.Edit(movie, i => i.IsLocked = false); await server.SettleAsync();
            check(server.BaselineOf("1") == Old && server.DateOf(movie) == Old, "Removing the lock is not a date edit");
        }
        );
        yield return ("[001] Another save right after a refresh, while a sweep is busy, keeps the stored date", async () =>
        {
            using var server = await StartAsync(); var movie = server.AddMovie("1", Old); var other = server.AddMovie("2", Old);
            await server.Service.InitializeAsync(default); server.ChangeUnseen(other, i => i.DateCreated = Recent);
            server.DuringSave = item =>
            {
                if (item.Id != other) return Task.CompletedTask;
                server.Refresh(movie, i => i.DateCreated = Recent);
                server.Edit(movie, i => i.Overview = "Translated");
                return Task.CompletedTask;
            };
            await server.Service.ReconcileAsync(default); await server.SettleAsync();
            check(server.BaselineOf("1") == Old && server.DateOf(movie) == Old, "The refreshed date must not be taken for a manual one");
        }
        );
        yield return ("[015] A title edit that returns the date in milliseconds is not a date edit", async () =>
        {
            using var server = await StartAsync(); var movie = server.AddMovie("1", Old.AddTicks(1234567)); await server.Service.InitializeAsync(default);
            server.Refresh(movie, i => i.DateCreated = Recent); await server.SettleAsync();
            server.Edit(movie, i =>
            {
                i.Overview = "Corrected text";
                i.DateCreated = new(i.DateCreated.Ticks / TimeSpan.TicksPerMillisecond * TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);
            });
            await server.SettleAsync();
            check(!server.Store.Load().Writes.Values.Single().ManualOverride, "The web editor's rounding must not end the ownership of the date");
            check((await server.Service.RollbackAsync(default)).Restored == 1 && server.DateOf(movie) == Recent, "Rollback must still undo the change");
        }
        );
        yield return ("[006] Setting a date back to the one restored earlier is kept", async () =>
        {
            using var server = await StartAsync(); var movie = server.AddMovie("1", Old); await server.Service.InitializeAsync(default);
            server.Refresh(movie, i => i.DateCreated = Recent); await server.SettleAsync();
            server.Edit(movie, i => i.DateCreated = Old.AddDays(30)); await server.SettleAsync();
            check(server.BaselineOf("1") == Old.AddDays(30), "The first manual date must become the baseline");
            server.Edit(movie, i => i.DateCreated = Old); await server.SettleAsync(); await server.Service.ReconcileAsync(default);
            check(server.DateOf(movie) == Old && server.BaselineOf("1") == Old, "The second manual date must win, although the plugin once wrote it");
        }
        );
        yield return ("[005] A date edit that is queued behind a sweep survives a normal restart", async () =>
        {
            using var server = await StartAsync(); var movie = server.AddMovie("1", Old); var other = server.AddMovie("2", Old);
            await server.Service.InitializeAsync(default); server.ChangeUnseen(other, i => i.DateCreated = Recent);
            var edited = new TaskCompletionSource();
            server.DuringSave = async item =>
            {
                if (item.Id != other || edited.Task.IsCompleted) return;
                server.Edit(movie, i => i.DateCreated = Old.AddDays(9)); edited.SetResult();
                await Task.Delay(100);
            };
            var sweep = server.Service.ReconcileAsync(default); await edited.Task;
            var stop = server.StopWorkerAsync(); await sweep; await stop;
            await server.RestartAsync(); await server.Service.ReconcileAsync(default);
            check(server.DateOf(movie) == Old.AddDays(9) && server.BaselineOf("1") == Old.AddDays(9), "Shutdown must finish the queued edit");
        }
        );
        yield return ("[005] A date edit made while preservation is disabled is kept", async () =>
        {
            using var server = await StartAsync(); var movie = server.AddMovie("1", Old); await server.Service.InitializeAsync(default);
            server.Config.Enabled = false; server.Edit(movie, i => i.DateCreated = Old.AddDays(9)); await server.SettleAsync();
            await server.RestartAsync(); server.Config.Enabled = true; await server.Service.ReconcileAsync(default);
            check(server.DateOf(movie) == Old.AddDays(9) && server.BaselineOf("1") == Old.AddDays(9), "Enabling must not undo the user's date");
        }
        );
        yield return ("[005] A date edit between rollback and the next Initialize is kept", async () =>
        {
            using var server = await StartAsync(); var movie = server.AddMovie("1", Old); await server.Service.InitializeAsync(default);
            await server.Service.RollbackAsync(default);
            server.Edit(movie, i => i.DateCreated = Old.AddDays(9)); await server.SettleAsync();
            await server.Service.InitializeAsync(default); await server.Service.ReconcileAsync(default);
            check(server.DateOf(movie) == Old.AddDays(9), "Initialize must not bring back the date from before the edit");
        }
        );
        yield return ("[005] A date edit saved together with the metadata lock is kept", async () =>
        {
            using var server = await StartAsync(); var movie = server.AddMovie("1", Old); await server.Service.InitializeAsync(default);
            server.Edit(movie, i => { i.DateCreated = Old.AddDays(9); i.IsLocked = true; }); await server.SettleAsync();
            check(server.SavesByItem.GetValueOrDefault(movie) == 0, "A locked item must not be written");
            server.Edit(movie, i => i.IsLocked = false); await server.SettleAsync(); await server.Service.ReconcileAsync(default);
            check(server.DateOf(movie) == Old.AddDays(9) && server.BaselineOf("1") == Old.AddDays(9), "The date must survive the unlock");
        }
        );
        yield return ("[005] A date edit on a replacement that was not processed yet is kept", async () =>
        {
            using var server = await StartAsync(); var original = server.AddMovie("1", Old); await server.Service.InitializeAsync(default);
            server.Remove(original); await Gate.WaitAsync();
            Guid replacement;
            try { replacement = server.AddMovie("1", Recent); server.Edit(replacement, i => i.DateCreated = Old.AddDays(9)); }
            finally { Gate.Release(); }
            await server.SettleAsync(); await server.Service.ReconcileAsync(default);
            check(server.DateOf(replacement) == Old.AddDays(9) && server.BaselineOf("1") == Old.AddDays(9), "The user's date must win over the stored one");
        }
        );
        yield return ("[005] A date edit that a file replacement overtakes is applied to the new file", async () =>
        {
            using var server = await StartAsync(); var movie = server.AddMovie("1", Old); await server.Service.InitializeAsync(default);
            await Gate.WaitAsync();
            try { server.Edit(movie, i => i.DateCreated = Old.AddDays(9)); server.Refresh(movie, i => i.DateCreated = Recent); }
            finally { Gate.Release(); }
            await server.SettleAsync();
            check(server.BaselineOf("1") == Old.AddDays(9) && server.DateOf(movie) == Old.AddDays(9), "The edit must become the baseline and be restored");
        }
        );
        yield return ("[002] A date edit is recognized while an older event of the item is processed", async () =>
        {
            using var server = await StartAsync(); var movie = server.AddMovie("1", Old); await server.Service.InitializeAsync(default);
            for (var round = 1; round <= 150; round++)
            {
                server.Refresh(movie, i => i.Overview = "Refreshed"); Thread.SpinWait(round * 40);
                server.Edit(movie, i => i.DateCreated = Old.AddDays(round)); await server.SettleAsync();
            }
            check(server.BaselineOf("1") == Old.AddDays(150) && server.DateOf(movie) == Old.AddDays(150), "The last edit must win");
            check(server.SavesByItem.Count == 0 && server.Store.Load().Writes.Count == 0, "An edit needs no write by the plugin");
        }
        );
        yield return ("[control] Date edits are recognized before and after a restart", async () =>
        {
            using var server = await StartAsync(); var movie = server.AddMovie("1", Old); await server.Service.InitializeAsync(default);
            server.Edit(movie, i => i.DateCreated = Old.AddDays(3)); await server.SettleAsync();
            check(server.BaselineOf("1") == Old.AddDays(3), "A date edit must become the baseline");
            await server.RestartAsync(); server.Edit(movie, i => i.DateCreated = Old.AddDays(4)); await server.SettleAsync();
            check(server.BaselineOf("1") == Old.AddDays(4) && server.SavesByItem.Count == 0, "Also as the first save after a restart");
            server.Config.RespectManualDateEdits = false; server.Edit(movie, i => i.DateCreated = Old.AddDays(5)); await server.SettleAsync();
            check(server.BaselineOf("1") == Old.AddDays(4) && server.DateOf(movie) == Old.AddDays(4), "The setting must still enforce stored dates");
        }
        );
        yield return ("[control] The plugin's own writes are never taken for manual edits", async () =>
        {
            using var server = await StartAsync(); var movie = server.AddMovie("1", Old); await server.Service.InitializeAsync(default);
            server.Refresh(movie, i => i.DateCreated = Recent); await server.SettleAsync();
            check(!server.Store.Load().Writes.Values.Single().ManualOverride, "A restore must stay owned by the plugin");
            await server.Service.RollbackAsync(default); await server.SettleAsync();
            check(server.DateOf(movie) == Recent && server.BaselineOf("1") == Old, "A rollback must not replace the stored date");
            await server.Service.InitializeAsync(default); await server.Service.ReconcileAsync(default);
            check(server.DateOf(movie) == Old, "Initializing again must resume with the stored date");
        }
        );
    }
}
