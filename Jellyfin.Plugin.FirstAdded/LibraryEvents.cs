using System.Threading.Channels;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
namespace Jellyfin.Plugin.FirstAdded;

public sealed class LibraryEvents : BackgroundService
{
    private readonly Channel<LibraryChange> _changes = Channel.CreateUnbounded<LibraryChange>(new() { SingleReader = true });
    private readonly ILibraryManager _library;
    private readonly FirstAddedService _service;
    private readonly ILogger<LibraryEvents> _logger;
    public LibraryEvents(ILibraryManager library, FirstAddedService service, ILogger<LibraryEvents> logger)
    { _library = library; _service = service; _logger = logger; }
    public override Task StartAsync(CancellationToken ct)
    {
        _library.ItemAdded += Added;
        _library.ItemUpdated += Updated;
        return base.StartAsync(ct);
    }
    private void Added(object? sender, ItemChangeEventArgs args) => Enqueue(args, ItemUpdateType.None);
    private void Updated(object? sender, ItemChangeEventArgs args) => Enqueue(args, args.UpdateReason);
    private void Enqueue(ItemChangeEventArgs args, ItemUpdateType reason)
    {
        if (args.Item is not MediaBrowser.Controller.Entities.Movies.Movie
            && args.Item is not MediaBrowser.Controller.Entities.TV.Episode) return;
        var date = IdentityBuilder.Utc(args.Item.DateCreated);
        _changes.Writer.TryWrite(new(args.Item.Id, date, _service.CaptureEdit(args.Item.Id, date, reason)));
    }
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (await _changes.Reader.WaitToReadAsync(stoppingToken).ConfigureAwait(false))
            {
                // Events that are waiting together share the ledger saves. A single event is not delayed.
                var batch = new List<LibraryChange>();
                while (batch.Count < FirstAddedService.BatchSize && _changes.Reader.TryRead(out var change)) batch.Add(change);
                try { await _service.ProcessEventsAsync(batch, stoppingToken).ConfigureAwait(false); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception ex)
                { _logger.LogError(ex, "First Added could not process {Count} library events; preservation will retry on the next run.", batch.Count); }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
    public override async Task StopAsync(CancellationToken ct)
    {
        _library.ItemAdded -= Added;
        _library.ItemUpdated -= Updated;
        _changes.Writer.TryComplete();
        // Finish the queue first: a manual date edit in it cannot be recognized any more after the restart.
        // The server ends the wait through the token when its own time limit for the shutdown is over.
        try { if (ExecuteTask is { } worker) await worker.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { _logger.LogWarning("First Added had to stop before all library events were processed."); }
        await base.StopAsync(ct).ConfigureAwait(false);
    }
    public override void Dispose()
    {
        _library.ItemAdded -= Added;
        _library.ItemUpdated -= Updated;
        base.Dispose();
    }
}
