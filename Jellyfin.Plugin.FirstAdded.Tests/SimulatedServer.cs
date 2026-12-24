using System.Text.Json.Nodes;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.FirstAdded;
using Jellyfin.Plugin.FirstAdded.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>
/// Behaves like the Jellyfin 12 library manager where the plugin depends on it: queries return detached copies,
/// GetItemById returns the shared cached instance and rejects an empty ID, and a save stores the whole item and
/// raises ItemUpdated before it returns. The plugin is composed through its own service registration.
/// </summary>
public sealed class SimulatedServer : IDisposable
{
    public static readonly DateTime Old = new(2024, 2, 3, 12, 34, 56, DateTimeKind.Utc);
    public static readonly DateTime Recent = new(2026, 10, 1, 9, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan SettleTimeout = TimeSpan.FromSeconds(20);

    private readonly object _sync = new();
    private readonly Dictionary<Guid, BaseItem> _database = new();
    private readonly Dictionary<Guid, BaseItem> _cache = new();
    private readonly Dictionary<Guid, CollectionFolder> _libraryOf = new();
    private readonly HashSet<Guid> _lookedUp = new();
    private readonly string _root = Directory.CreateTempSubdirectory("first-added-server-").FullName;
    private readonly ILibraryManager _library;
    private EventHandler<ItemChangeEventArgs>? _added;
    private EventHandler<ItemChangeEventArgs>? _updated;
    private ServiceProvider _services = null!;
    private IHostedService? _worker;

    public CollectionFolder Selected { get; } = new() { Id = Guid.NewGuid() };
    public CollectionFolder Unselected { get; } = new() { Id = Guid.NewGuid() };
    public Plugin Plugin { get; private set; } = null!;
    public PluginConfiguration Config => Plugin.Configuration;
    public FirstAddedService Service { get; private set; } = null!;
    public CountingStore Store { get; private set; } = null!;
    public HashSet<Guid> FailingSaves { get; } = new();
    /// <summary>Items whose save fails when they are already stored, for example because an alternate version cannot be saved.</summary>
    public HashSet<Guid> FailingAfterSave { get; } = new();
    /// <summary>Items that Jellyfin does not know for a while, for example because their drive is not mounted.</summary>
    public HashSet<Guid> Hidden { get; } = new();
    public Func<BaseItem, Task>? DuringSave { get; set; }
    public Dictionary<Guid, int> SavesByItem { get; } = new();
    public List<string> Log { get; } = new();
    /// <summary>The largest number of complete items that one query returned.</summary>
    public int LargestQuery { get; private set; }
    public string LedgerPath => Path.Combine(_root, "first-added", "ledger.json");
    public string PreviousLedgerPath => Path.Combine(_root, "first-added", "ledger.previous.json");

    public SimulatedServer()
    {
        _library = Stub<ILibraryManager>.Create((method, arguments) =>
        {
            switch (method.Name)
            {
                case "GetItemList": return Copies((InternalItemsQuery)arguments![0]!);
                case "GetItemIds": return Matching((InternalItemsQuery)arguments![0]!).Select(i => i.Id).ToList();
                case "GetItemById": return Live((Guid)arguments![0]!);
                case "GetCollectionFolders": return new List<Folder> { _libraryOf[((BaseItem)arguments![0]!).Id] };
                case "GetVirtualFolders": return new List<VirtualFolderInfo>();
                case "add_ItemAdded": _added += (EventHandler<ItemChangeEventArgs>)arguments![0]!; return null;
                case "remove_ItemAdded": _added -= (EventHandler<ItemChangeEventArgs>)arguments![0]!; return null;
                case "add_ItemUpdated": _updated += (EventHandler<ItemChangeEventArgs>)arguments![0]!; return null;
                case "remove_ItemUpdated": _updated -= (EventHandler<ItemChangeEventArgs>)arguments![0]!; return null;
                default: return null;
            }
        });
        Compose(new PluginConfiguration { Enabled = true, LibraryIds = new() { Selected.Id.ToString("N") } });
    }

    private void Compose(PluginConfiguration configuration)
    {
        var paths = Stub<IApplicationPaths>.Create((method, _) => method.ReturnType == typeof(string) ? _root : null);
        var serializer = Stub<IXmlSerializer>.Create((method, _) =>
            method.Name.StartsWith("Deserialize", StringComparison.Ordinal) ? configuration : null);
        Plugin = new Plugin(paths, serializer);
        var services = new ServiceCollection();
        services.AddSingleton(_library).AddSingleton(paths);
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Debug).AddProvider(new ListLoggerProvider(Log)));
        new PluginServiceRegistrator().RegisterServices(services, Stub<IServerApplicationHost>.Create((_, _) => null));
        Store = new CountingStore(new LedgerStore(paths));
        services.AddSingleton<ILedgerStore>(Store);
        _services = services.BuildServiceProvider();
        Service = _services.GetRequiredService<FirstAddedService>();
    }

    public static async Task<SimulatedServer> StartAsync()
    {
        var server = new SimulatedServer();
        await server.StartWorkerAsync();
        return server;
    }
    public Task StartWorkerAsync()
    {
        _worker = _services.GetServices<IHostedService>().OfType<LibraryEvents>().Single();
        return _worker.StartAsync(default);
    }
    public async Task StopWorkerAsync()
    {
        if (_worker is { } worker) { _worker = null; await worker.StopAsync(default); }
    }
    /// <summary>An orderly restart: the worker is stopped, then everything in memory is lost.</summary>
    public async Task RestartAsync()
    {
        await StopWorkerAsync();
        var configuration = Config;
        await _services.DisposeAsync();
        lock (_sync) { _cache.Clear(); }
        Compose(configuration);
        await StartWorkerAsync();
    }

    /// <summary>Waits until the real event worker has finished everything that is queued now.</summary>
    public async Task SettleAsync()
    {
        var marker = new SimulatedMovie { Id = Guid.NewGuid(), DateCreated = Recent };
        _updated?.Invoke(this, new() { Item = marker, UpdateReason = ItemUpdateType.None });
        using var timeout = new CancellationTokenSource(SettleTimeout);
        while (true)
        {
            lock (_sync) { if (_lookedUp.Contains(marker.Id)) break; }
            await Task.Delay(2, timeout.Token);
        }
        await Gate.WaitAsync(timeout.Token); // The batch that contained the marker ends when it releases the gate.
        Gate.Release();
    }
    public static SemaphoreSlim Gate => (SemaphoreSlim)typeof(Plugin)
        .GetProperty("MutationGate", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;

    public Guid AddMovie(string? tmdb, DateTime date, CollectionFolder? library = null)
    {
        var item = new SimulatedMovie { Id = Guid.NewGuid(), Name = "Movie " + tmdb, Path = "/media/movie.mkv", DateCreated = date };
        if (tmdb is not null) item.SetProviderId(MetadataProvider.Tmdb, tmdb);
        return Insert(item, library);
    }
    public Guid AddEpisode(Guid seriesId, int season, int number, DateTime date, CollectionFolder? library = null)
        => Insert(new SimulatedEpisode
        {
            Id = Guid.NewGuid(),
            Name = "Pilot",
            SeriesName = "Example series",
            Path = "/media/episode.mkv",
            SeriesId = seriesId,
            ParentIndexNumber = season,
            IndexNumber = number,
            DateCreated = date,
        }, library);
    private Guid Insert(BaseItem item, CollectionFolder? library)
    {
        ((ISimulatedItem)item).Server = this;
        lock (_sync) { _libraryOf[item.Id] = library ?? Selected; _database[item.Id] = Copy(item); _cache[item.Id] = item; }
        _added?.Invoke(this, new() { Item = item });
        return item.Id;
    }
    public void Remove(Guid id) { lock (_sync) { _database.Remove(id); _cache.Remove(id); } }

    /// <summary>The item as the database holds it.</summary>
    public BaseItem Stored(Guid id) { lock (_sync) { return _database[id]; } }
    public DateTime DateOf(Guid id) => Stored(id).DateCreated;
    public DateTime? BaselineOf(string tmdb) => Store.Load().Records.Values
        .SingleOrDefault(r => r.Keys.Contains("movie:tmdb=" + tmdb))?.FirstAddedUtc;

    /// <summary>A save by the metadata editor.</summary>
    public void Edit(Guid id, Action<BaseItem> change) => Change(id, change, ItemUpdateType.MetadataEdit);
    /// <summary>A save by a library scan or metadata refresh, for example after the file was replaced.</summary>
    public void Refresh(Guid id, Action<BaseItem> change) => Change(id, change, ItemUpdateType.MetadataImport);
    private void Change(Guid id, Action<BaseItem> change, ItemUpdateType reason)
    {
        var item = Live(id)!;
        change(item);
        Commit(item, reason);
    }
    /// <summary>
    /// An edit whose save is still running: the shared item already has the change, the database and the plugin do not.
    /// The returned action finishes the save.
    /// </summary>
    public Action BeginEdit(Guid id, Action<BaseItem> change)
    {
        var item = Live(id)!;
        change(item);
        return () => Commit(item, ItemUpdateType.MetadataEdit);
    }
    /// <summary>Jellyfin keeps only a limited number of items in memory. The next lookup reads the item from the database.</summary>
    public void EvictCache() { lock (_sync) { _cache.Clear(); } }
    /// <summary>Loads an item into memory, as browsing does.</summary>
    public void Browse(Guid id) => Live(id);
    /// <summary>A change that raises no event, as if it was made while the plugin was not running.</summary>
    public void ChangeUnseen(Guid id, Action<BaseItem> change)
    { lock (_sync) { change(_database[id]); _cache.Remove(id); } }
    public void ChangeLedger(Action<JsonNode> change)
    {
        var ledger = JsonNode.Parse(File.ReadAllText(LedgerPath))!;
        change(ledger);
        File.WriteAllText(LedgerPath, ledger.ToJsonString());
    }

    /// <summary>The save path that UpdateToRepositoryAsync of a simulated item uses, so also the plugin's own writes.</summary>
    internal async Task SaveAsync(BaseItem item, ItemUpdateType reason, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (FailingSaves.Contains(item.Id)) throw new IOException("Simulated repository failure");
        if (DuringSave is { } duringSave) await duringSave(item);
        lock (_sync) { SavesByItem[item.Id] = SavesByItem.GetValueOrDefault(item.Id) + 1; }
        Commit(item, reason);
        if (FailingAfterSave.Contains(item.Id)) throw new IOException("Simulated failure of an alternate version");
    }
    private void Commit(BaseItem item, ItemUpdateType reason)
    {
        // Jellyfin does not put a saved copy into its cache. The cached item keeps what it had.
        lock (_sync) { _database[item.Id] = Copy(item); _cache.TryAdd(item.Id, item); }
        _updated?.Invoke(this, new() { Item = item, UpdateReason = reason });
    }
    private BaseItem? Live(Guid id)
    {
        if (id == Guid.Empty) throw new ArgumentException("Guid can't be empty", nameof(id));
        lock (_sync)
        {
            _lookedUp.Add(id);
            if (Hidden.Contains(id)) return null;
            if (_cache.TryGetValue(id, out var cached)) return cached;
            return _database.TryGetValue(id, out var stored) ? _cache[id] = Copy(stored) : null;
        }
    }
    private List<BaseItem> Matching(InternalItemsQuery query)
    {
        lock (_sync)
        {
            // Like the real database, this does not return items in the order of the requested IDs.
            var requested = query.ItemIds.ToHashSet(); var items = _database.Values.Where(i => requested.Count == 0 || requested.Contains(i.Id));
            if (query.OrderBy is [(ItemSortBy.DateCreated, var direction)])
                items = direction == SortOrder.Ascending ? items.OrderBy(i => i.DateCreated) : items.OrderByDescending(i => i.DateCreated);
            return items
                .Where(i => !Hidden.Contains(i.Id)).Where(i => query.IncludeItemTypes.Length == 0
                    || query.IncludeItemTypes.Contains(i is Movie ? BaseItemKind.Movie : BaseItemKind.Episode)).ToList();
        }
    }
    private List<BaseItem> Copies(InternalItemsQuery query)
    {
        lock (_sync)
        {
            var copies = Matching(query).Select(Copy).ToList();
            LargestQuery = Math.Max(LargestQuery, copies.Count);
            return copies;
        }
    }
    private static BaseItem Copy(BaseItem item) => ((ISimulatedItem)item).Copy();

    public void Dispose()
    {
        StopWorkerAsync().GetAwaiter().GetResult();
        _services.Dispose();
        Directory.Delete(_root, recursive: true);
    }
}

public interface ISimulatedItem
{
    SimulatedServer? Server { get; set; }
    BaseItem Copy();
}
public sealed class SimulatedMovie : Movie, ISimulatedItem
{
    public SimulatedServer? Server { get; set; }
    public BaseItem Copy() => new SimulatedMovie
    {
        Server = Server,
        Id = Id,
        Name = Name,
        Path = Path,
        DateCreated = DateCreated,
        Overview = Overview,
        IsLocked = IsLocked,
        ProviderIds = new(ProviderIds),
    };
    public override Task UpdateToRepositoryAsync(ItemUpdateType reason, CancellationToken ct) => Server!.SaveAsync(this, reason, ct);
}
public sealed class SimulatedEpisode : Episode, ISimulatedItem
{
    public SimulatedServer? Server { get; set; }
    public BaseItem Copy() => new SimulatedEpisode
    {
        Server = Server,
        Id = Id,
        Name = Name,
        Path = Path,
        DateCreated = DateCreated,
        Overview = Overview,
        IsLocked = IsLocked,
        ProviderIds = new(ProviderIds),
        SeriesId = SeriesId,
        SeriesName = SeriesName,
        ParentIndexNumber = ParentIndexNumber,
        IndexNumber = IndexNumber,
        IndexNumberEnd = IndexNumberEnd,
    };
    public override Task UpdateToRepositoryAsync(ItemUpdateType reason, CancellationToken ct) => Server!.SaveAsync(this, reason, ct);
}
public sealed class CountingStore(ILedgerStore inner) : ILedgerStore
{
    public int Saves { get; private set; }
    /// <summary>The number of saves that still succeed before every further one fails.</summary>
    public int? FailAfter { get; set; }
    public Action? BeforeSave { get; set; }
    /// <summary>The state that was read last. The plugin goes on working with this object.</summary>
    public LedgerState? Loaded { get; private set; }
    public LedgerState Load() => Loaded = inner.Load();
    public void Save(LedgerState state)
    {
        BeforeSave?.Invoke();
        if (FailAfter is { } left)
        {
            if (left == 0) throw new IOException("Simulated full disk");
            FailAfter = left - 1;
        }
        inner.Save(state);
        Saves++;
    }
}
public sealed class ListLoggerProvider(List<string> entries) : ILoggerProvider, ILogger
{
    public ILogger CreateLogger(string categoryName) => this;
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    { lock (entries) { entries.Add(level + ": " + formatter(state, exception)); } }
    public void Dispose() { }
}
