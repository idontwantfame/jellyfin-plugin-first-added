using System.Globalization;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.FirstAdded;

/// <param name="Kind">Movie or Episode.</param>
/// <param name="Keys">IDs that belong to this title only.</param>
public sealed record ItemIdentity(string Kind, List<string> Keys)
{
    /// <summary>A weaker ID of the same title, which it may have been recorded with before it got the better ones.</summary>
    public string? FormerKey { get; init; }
    /// <summary>An ID that other titles can have too. It only leads an item back to the record that it already uses.</summary>
    public string? SharedKey { get; init; }
}

public static class IdentityBuilder
{
    public static ItemIdentity? Build(BaseItem item, ILibraryManager library) => Build(item, library, out _);

    /// <param name="item">The movie or episode.</param>
    /// <param name="library">Finds the series of an episode.</param>
    /// <param name="problem">Why the item cannot be identified, as part of a sentence for Preview.</param>
    public static ItemIdentity? Build(BaseItem item, ILibraryManager library, out string? problem)
    {
        problem = item.IsVirtualItem ? "it is only a placeholder" : string.IsNullOrWhiteSpace(item.Path) ? "no file path" : null;
        if (problem is not null) return null;
        var identity = item switch
        {
            Movie => ForMovie(item),
            Episode episode => ForEpisode(episode, library, out problem),
            _ => null,
        };
        if (identity is null) problem ??= "no usable provider ID";
        return identity;
    }
    private static ItemIdentity? ForMovie(BaseItem item)
    {
        var keys = new List<string>();
        AddProviderKeys(keys, "movie", item);
        return Create("Movie", keys);
    }
    private static ItemIdentity? ForEpisode(Episode episode, ILibraryManager library, out string? problem)
    {
        problem = null;
        if (episode.IndexNumber is not { } first || episode.ParentIndexNumber is not { } season || first < 0 || season < 0)
        {
            problem = "no season or episode number";
            return null;
        }
        var last = episode.IndexNumberEnd ?? first;
        if (last < first)
        {
            problem = "the episode range is invalid";
            return null;
        }
        var number = string.Create(CultureInfo.InvariantCulture, $":s{season}:e{first}") + (last == first ? string.Empty
            : string.Create(CultureInfo.InvariantCulture, $"-e{last}"));
        var keys = new List<string>();
        // Jellyfin rejects an empty ID with an exception, and loose episode files have no series.
        if (episode.SeriesId != Guid.Empty && library.GetItemById(episode.SeriesId) is Series series)
            AddProviderKeys(keys, "episode:series", series);
        keys = keys.ConvertAll(key => key + number);
        if (last > first)
        {
            // The IDs of a combined file may describe only its first episode, so only the same range is the same title.
            if (keys.Count == 0) problem = "a combined file needs a series with provider IDs";
            return Create("Episode", keys);
        }
        AddProviderKeys(keys, "episode", episode);
        if (keys.Find(key => key.StartsWith(EpisodeImdb, StringComparison.Ordinal)) is not { } imdb) return Create("Episode", keys);
        // Several episodes can share an IMDb ID, for example the segments of a cartoon. It counts only if there is no
        // better ID, and then together with the number. Version 0.1.2.0 recorded it alone.
        var numbered = NumberedImdb + imdb[EpisodeImdb.Length..] + number;
        keys.Remove(imdb);
        return keys.Count == 0 ? Create("Episode", [numbered], shared: imdb) : Create("Episode", keys, former: numbered, shared: imdb);
    }
    private const string EpisodeImdb = "episode:imdb=";
    private const string NumberedImdb = "episode:imdb-number=";

    private static ItemIdentity? Create(string kind, List<string> keys, string? former = null, string? shared = null)
        => keys.Count == 0 ? null : new(kind, keys.Order(StringComparer.Ordinal).ToList()) { FormerKey = former, SharedKey = shared };
    private static void AddProviderKeys(List<string> keys, string kind, BaseItem item)
    {
        foreach (var provider in new[] { MetadataProvider.Tmdb, MetadataProvider.Tvdb })
        {
            var value = item.GetProviderId(provider);
            if (ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0)
                keys.Add(kind + ":" + provider.ToString().ToLowerInvariant() + "=" + id.ToString(CultureInfo.InvariantCulture));
        }
        var imdb = item.GetProviderId(MetadataProvider.Imdb)?.Trim().ToLowerInvariant();
        if (imdb is { Length: > 2 } && imdb.StartsWith("tt", StringComparison.Ordinal) && imdb[2..].All(char.IsAsciiDigit))
            keys.Add(kind + ":imdb=" + imdb);
    }
    public static bool Compatible(IEnumerable<string> existing, IEnumerable<string> incoming)
    {
        var byNamespace = existing.GroupBy(k => k[..k.LastIndexOf('=')], StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
        return incoming.All(k => !byNamespace.TryGetValue(k[..k.LastIndexOf('=')], out var known) || known.Contains(k));
    }
    public static DateTime Utc(DateTime date) => date.Kind == DateTimeKind.Local ? date.ToUniversalTime()
        : DateTime.SpecifyKind(date, DateTimeKind.Utc);
}
