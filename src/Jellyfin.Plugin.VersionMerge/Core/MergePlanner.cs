using System.Globalization;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.VersionMerge.Core;

public enum VideoKind
{
    Movie,
    Episode
}

/// <summary>Dati di un video necessari per decidere le unioni, senza dipendere dal server.</summary>
public sealed record Candidate
{
    public required Guid Id { get; init; }

    public required VideoKind Kind { get; init; }

    public string Path { get; init; } = string.Empty;

    public string Name { get; init; } = string.Empty;

    public string LibraryId { get; init; } = string.Empty;

    /// <summary>ID esterni del film, oppure della serie se il video è un episodio.</summary>
    public IReadOnlyDictionary<string, string> ProviderIds { get; init; } = new Dictionary<string, string>();

    public Guid SeriesId { get; init; }

    public string SeriesName { get; init; } = string.Empty;

    public int? SeriesYear { get; init; }

    public int? Season { get; init; }

    public int? Episode { get; init; }

    public int? EpisodeEnd { get; init; }

    public long? RunTimeTicks { get; init; }
}

public sealed record PlannerOptions
{
    public bool MergeAcrossLibraries { get; init; }

    public int MaxRuntimeDifferencePercent { get; init; }
}

/// <summary>Gruppo di video che rappresentano la stessa opera.</summary>
/// <param name="Title">Titolo leggibile.</param>
/// <param name="Items">Versioni trovate.</param>
/// <param name="SkipReason">Motivo per cui il gruppo non va unito, oppure null.</param>
public sealed record VersionGroup(string Title, IReadOnlyList<Candidate> Items, string? SkipReason);

/// <summary>Riconosce quali video sono versioni della stessa opera. Logica pura, senza effetti.</summary>
public static partial class MergePlanner
{
    private static readonly string[] _identityProviders = ["Tmdb", "Tvdb", "Imdb"];

    public static IReadOnlyList<VersionGroup> FindGroups(IEnumerable<Candidate> candidates, PlannerOptions options)
    {
        var all = candidates.DistinctBy(c => c.Id).ToList();
        var groups = new List<VersionGroup>();

        var movies = all.Where(c => c.Kind == VideoKind.Movie).ToList();
        foreach (var scope in movies.GroupBy(c => Scope(c, options)))
        {
            groups.AddRange(ClusterByProviderIds(scope.ToList(), c => c.ProviderIds)
                .Where(cluster => cluster.Count > 1)
                .Select(cluster => Build(cluster[0].Name, cluster, options)));
        }

        var episodes = all.Where(c => c.Kind == VideoKind.Episode).Select(WithNumbersFromPath).ToList();
        foreach (var scope in episodes.GroupBy(c => Scope(c, options)))
        {
            foreach (var series in ClusterSeries(scope.ToList()))
            {
                var sameNumber = series
                    .Where(c => c.Season.HasValue && c.Episode.HasValue)
                    .GroupBy(c => (c.Season, c.Episode, End: c.EpisodeEnd ?? c.Episode))
                    .Where(g => g.Count() > 1);
                groups.AddRange(sameNumber.Select(g => Build(EpisodeTitle(g.First()), g.ToList(), options)));
            }
        }

        return groups.OrderBy(g => g.Title, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Ricava stagione ed episodio dal nome del file quando il server non li ha.</summary>
    public static (int Season, int Episode, int? End)? ParseNumbers(string path)
    {
        // Separatori gestiti a mano: i percorsi del NAS usano "/", i test girano anche su Windows.
        var fileName = path[(path.LastIndexOfAny(['/', '\\']) + 1)..];
        var match = EpisodeNumberRegex().Match(fileName);
        if (!match.Success)
        {
            return null;
        }

        static int Parse(Group g) => int.Parse(g.Value, CultureInfo.InvariantCulture);
        return (Parse(match.Groups["s"]), Parse(match.Groups["e"]), match.Groups["end"].Success ? Parse(match.Groups["end"]) : null);
    }

    [GeneratedRegex(@"(?<![a-z0-9])s(?<s>\d{1,4})[ ._-]?e(?<e>\d{1,4})(?:-?e(?<end>\d{1,4})|-(?<end>\d{1,4})(?![\dpi]))?(?!\d)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EpisodeNumberRegex();

    private static Candidate WithNumbersFromPath(Candidate c)
    {
        if (c.Season.HasValue && c.Episode.HasValue)
        {
            return c;
        }

        return ParseNumbers(c.Path) is { } n ? c with { Season = n.Season, Episode = n.Episode, EpisodeEnd = n.End } : c;
    }

    private static string Scope(Candidate c, PlannerOptions options) => options.MergeAcrossLibraries ? string.Empty : c.LibraryId;

    private static string EpisodeTitle(Candidate c)
    {
        var title = string.Create(CultureInfo.InvariantCulture, $"{c.SeriesName} S{c.Season:00}E{c.Episode:00}");
        return c.EpisodeEnd is { } end && end != c.Episode ? string.Create(CultureInfo.InvariantCulture, $"{title}-E{end:00}") : title;
    }

    private static VersionGroup Build(string title, List<Candidate> items, PlannerOptions options)
    {
        string? reason = null;
        var runtimes = items.Where(i => i.RunTimeTicks > 0).Select(i => i.RunTimeTicks!.Value).ToList();
        if (options.MaxRuntimeDifferencePercent > 0 && runtimes.Count > 1)
        {
            var max = runtimes.Max();
            var difference = (max - runtimes.Min()) * 100d / max;
            if (difference > options.MaxRuntimeDifferencePercent)
            {
                reason = string.Create(CultureInfo.InvariantCulture, $"Durate troppo diverse ({difference:0}%)");
            }
        }

        return new VersionGroup(title, items, reason);
    }

    /// <summary>Raggruppa gli episodi per serie, anche quando la serie è divisa in più cartelle.</summary>
    private static IEnumerable<List<Candidate>> ClusterSeries(List<Candidate> episodes)
    {
        // Un rappresentante per serie: gli episodi della stessa serie condividono gli ID.
        var bySeries = episodes
            .Where(c => c.SeriesId != Guid.Empty) // serie ancora ignota: si riprova al prossimo giro
            .GroupBy(c => c.SeriesId)
            .ToDictionary(g => g.First().Id, g => g.ToList());
        var representatives = bySeries.Values.Select(g => g[0]).ToList();

        var clusters = ClusterByProviderIds(representatives, c => c.ProviderIds);

        // Senza ID esterni, nome e anno identici bastano solo se l'anno è noto.
        var merged = clusters
            .Select((cluster, index) => (cluster, index))
            .GroupBy(x => x.cluster.Count == 1 && IdentityIds(x.cluster[0].ProviderIds).Count == 0
                    && x.cluster[0].SeriesYear.HasValue && x.cluster[0].SeriesName.Length > 0
                ? string.Create(CultureInfo.InvariantCulture, $"{x.cluster[0].SeriesName.Trim().ToUpperInvariant()}|{x.cluster[0].SeriesYear}")
                : string.Create(CultureInfo.InvariantCulture, $"#{x.index}"));

        return merged.Select(g => g.SelectMany(x => x.cluster).SelectMany(r => bySeries[r.Id]).ToList());
    }

    /// <summary>
    /// Unisce gli elementi che condividono almeno un ID esterno e non ne hanno altri in conflitto.
    /// </summary>
    private static List<List<Candidate>> ClusterByProviderIds(
        List<Candidate> items,
        Func<Candidate, IReadOnlyDictionary<string, string>> idsOf)
    {
        var clusters = new List<(List<Candidate> Items, Dictionary<string, string> Ids)>();

        // Ordine stabile: prima chi ha più ID, così i conflitti emergono subito.
        foreach (var item in items.OrderByDescending(i => IdentityIds(idsOf(i)).Count).ThenBy(i => i.Id))
        {
            var ids = IdentityIds(idsOf(item));
            var target = clusters.FindIndex(c => Matches(c.Ids, ids));
            if (target < 0)
            {
                clusters.Add(([item], ids));
                continue;
            }

            clusters[target].Items.Add(item);
            foreach (var (provider, value) in ids)
            {
                clusters[target].Ids.TryAdd(provider, value);
            }
        }

        return clusters.Select(c => c.Items).ToList();
    }

    private static bool Matches(Dictionary<string, string> a, Dictionary<string, string> b)
    {
        var shared = a.Keys.Where(b.ContainsKey).ToList();
        return shared.Count > 0 && shared.TrueForAll(k => string.Equals(a[k], b[k], StringComparison.OrdinalIgnoreCase));
    }

    private static Dictionary<string, string> IdentityIds(IReadOnlyDictionary<string, string> ids)
        => _identityProviders
            .Select(p => (Provider: p, Value: ids.FirstOrDefault(i => string.Equals(i.Key, p, StringComparison.OrdinalIgnoreCase)).Value))
            .Where(x => !string.IsNullOrWhiteSpace(x.Value) && x.Value != "0")
            .ToDictionary(x => x.Provider, x => x.Value.Trim());
}
