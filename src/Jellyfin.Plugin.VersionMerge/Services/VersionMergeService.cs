using Jellyfin.Data.Enums;
using Jellyfin.Plugin.VersionMerge.Configuration;
using Jellyfin.Plugin.VersionMerge.Core;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.VersionMerge.Services;

public sealed record VersionInfo(Guid Id, string Path, int? Width, bool IsPrimary);

/// <summary>Stato di un gruppo, usato sia per l'anteprima sia per l'elenco delle unioni.</summary>
/// <param name="Status">"pending", "merged", "skipped" oppure "native" (unito da Jellyfin, non separabile da qui).</param>
public sealed record GroupInfo(string Title, string Status, string? Reason, IReadOnlyList<VersionInfo> Versions);

public sealed record RunResult(int Merged, int AlreadyMerged, int Skipped, int Repaired, int Failed);

public sealed record ExcludedItem(Guid Id, string Path);

/// <summary>Legge la libreria, applica le unioni e le separa. Non tocca mai i file.</summary>
public sealed class VersionMergeService(ILibraryManager library, ILogger<VersionMergeService> logger) : IDisposable
{
    private const int MaxAttempts = 4;

    /// <summary>Dopo questo tempo senza progressi l'analisi dei file rimasti è considerata ferma.</summary>
    private static readonly TimeSpan _metadataStall = TimeSpan.FromSeconds(90);

    private readonly SemaphoreSlim _lock = new(1, 1);

    private static PluginConfiguration Config => Plugin.Instance!.Configuration;

    public void Dispose() => _lock.Dispose();

    /// <summary>Mostra cosa farebbe l'unione, senza scrivere nulla.</summary>
    public IReadOnlyList<GroupInfo> Preview()
        => FindGroups(Config).Select(Describe).ToList();

    /// <summary>
    /// Aspetta che il server finisca di analizzare i file nuovi. Alcune versioni, come la 10.11.0,
    /// dichiarano conclusa la scansione quando l'analisi è ancora in corso.
    /// </summary>
    public async Task WaitForMetadataAsync(CancellationToken cancellationToken)
    {
        var pending = QueryVideos().Where(v => v.DateLastRefreshed == DateTime.MinValue).Select(v => v.Id).ToList();
        var lastProgress = DateTime.UtcNow;
        while (pending.Count > 0 && DateTime.UtcNow - lastProgress < _metadataStall)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
            if (pending.RemoveAll(id => FindItem(id) is not { } item || item.DateLastRefreshed != DateTime.MinValue) > 0)
            {
                lastProgress = DateTime.UtcNow;
            }
        }

        if (pending.Count > 0)
        {
            logger.LogWarning("{Count} video non ancora analizzati da Jellyfin: verranno ricontrollati al prossimo giro", pending.Count);
        }
    }

    public async Task<RunResult> MergeAllAsync(IProgress<double>? progress, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var repaired = await RepairOrphansAsync(cancellationToken).ConfigureAwait(false);
            var groups = FindGroups(Config);
            int merged = 0, already = 0, skipped = 0, failed = 0;

            for (var i = 0; i < groups.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var group = groups[i];
                var videos = Load(group);

                if (group.SkipReason is not null)
                {
                    skipped++;
                    logger.LogInformation("Saltato {Title}: {Reason}", group.Title, group.SkipReason);
                }
                else if (videos.Count < 2 || IsMerged(videos))
                {
                    already++;
                }
                else
                {
                    try
                    {
                        await MergeAsync(videos, cancellationToken).ConfigureAwait(false);
                        merged++;
                        logger.LogInformation("Unite {Count} versioni di {Title}", videos.Count, group.Title);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // Un gruppo problematico non deve fermare gli altri: verrà ritentato al prossimo giro.
                        failed++;
                        logger.LogError(ex, "Unione non riuscita per {Title}", group.Title);
                    }
                }

                progress?.Report(100d * (i + 1) / groups.Count);
            }

            logger.LogInformation(
                "Unione completata: {Merged} unite, {Already} già unite, {Skipped} saltate, {Repaired} riparate, {Failed} errori",
                merged,
                already,
                skipped,
                repaired,
                failed);
            return new RunResult(merged, already, skipped, repaired, failed);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Separa il gruppo che contiene il video indicato.</summary>
    /// <returns>Gli id dei video coinvolti, vuoto se il video non era unito.</returns>
    public async Task<IReadOnlyList<Guid>> SplitAsync(Guid itemId, bool exclude, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (FindItem(itemId) is not Video video)
            {
                return [];
            }

            var primary = ServerCompat.GetPrimaryId(video) is { } id && FindItem(id) is Video p ? p : video;
            var members = await SplitGroupAsync(primary, cancellationToken).ConfigureAwait(false);
            if (exclude && members.Count > 0)
            {
                Config.ExcludedItemIds = Config.ExcludedItemIds
                    .Union(members.Select(m => m.ToString("N")), StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                Plugin.Instance!.SaveConfiguration();
            }

            return members;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Separa tutte le unioni manuali o create da plugin. Le versioni gestite dal server restano.</summary>
    public async Task<int> SplitAllAsync(IProgress<double>? progress, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await RepairOrphansAsync(cancellationToken).ConfigureAwait(false);
            var primaryIds = QueryVideos()
                .Where(v => !ServerCompat.IsServerManaged(library, v))
                .Select(ServerCompat.GetPrimaryId)
                .OfType<Guid>()
                .Distinct()
                .ToList();

            var count = 0;
            for (var i = 0; i < primaryIds.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (FindItem(primaryIds[i]) is Video primary
                    && (await SplitGroupAsync(primary, cancellationToken).ConfigureAwait(false)).Count > 0)
                {
                    count++;
                }

                progress?.Report(100d * (i + 1) / primaryIds.Count);
            }

            logger.LogInformation("Separati {Count} gruppi", count);
            return count;
        }
        finally
        {
            _lock.Release();
        }
    }

    public IReadOnlyList<ExcludedItem> GetExclusions()
        => Config.ExcludedItemIds
            .Select(s => Guid.TryParse(s, out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty)
            .Select(id => new ExcludedItem(id, FindItem(id)?.Path ?? "(non più in libreria)"))
            .ToList();

    public void RemoveExclusion(Guid itemId)
    {
        Config.ExcludedItemIds = Config.ExcludedItemIds
            .Where(s => !Guid.TryParse(s, out var id) || id != itemId)
            .ToArray();
        Plugin.Instance!.SaveConfiguration();
    }

    private async Task MergeAsync(List<Video> videos, CancellationToken cancellationToken)
    {
        var primary = ChoosePrimary(videos);

        // Porta con sé anche le versioni già collegate ai membri, comprese quelle unite a mano.
        var members = videos
            .Concat(videos.SelectMany(LinkedVersionsOf))
            .Where(v => v.Id != primary.Id)
            .DistinctBy(v => v.Id)
            .ToList();

        // Il principale va scritto per primo: se il server si ferma a metà resta al massimo un doppione
        // visibile, mai un video nascosto dietro un principale che non lo conosce.
        ServerCompat.SetPrimaryId(primary, null);
        primary.LinkedAlternateVersions = members.Select(ServerCompat.CreateLink).ToArray();
        await SaveAsync(primary, cancellationToken).ConfigureAwait(false);

        foreach (var member in members)
        {
            ServerCompat.SetPrimaryId(member, primary.Id);
            member.LinkedAlternateVersions = [];
            await SaveAsync(member, cancellationToken).ConfigureAwait(false);
            await ServerCompat.RerouteReferencesAsync(library, member.Id, primary.Id).ConfigureAwait(false);
        }
    }

    private async Task<IReadOnlyList<Guid>> SplitGroupAsync(Video primary, CancellationToken cancellationToken)
    {
        var members = LinkedVersionsOf(primary).ToList();
        if (members.Count == 0)
        {
            return [];
        }

        // Ordine inverso rispetto all'unione, per lo stesso motivo: prima tornano visibili le versioni.
        foreach (var member in members)
        {
            ServerCompat.SetPrimaryId(member, null);
            member.LinkedAlternateVersions = [];
            await SaveAsync(member, cancellationToken).ConfigureAwait(false);
        }

        primary.LinkedAlternateVersions = [];
        await SaveAsync(primary, cancellationToken).ConfigureAwait(false);
        logger.LogInformation("Separate {Count} versioni di {Path}", members.Count + 1, primary.Path);
        return members.Select(m => m.Id).Prepend(primary.Id).ToList();
    }

    /// <summary>Rende di nuovo visibili i video che puntano a un principale sparito o che non li elenca.</summary>
    private async Task<int> RepairOrphansAsync(CancellationToken cancellationToken)
    {
        var repaired = 0;
        foreach (var id in QueryVideos().Where(IsOrphan).Select(v => v.Id).ToList())
        {
            if (FindItem(id) is not Video video || !IsOrphan(video))
            {
                continue;
            }

            logger.LogWarning("Collegamento rotto, lo riparo: {Path}", video.Path);
            ServerCompat.SetPrimaryId(video, null);
            await SaveAsync(video, cancellationToken).ConfigureAwait(false);
            repaired++;
        }

        return repaired;
    }

    private bool IsOrphan(Video video)
    {
        if (ServerCompat.GetPrimaryId(video) is not { } primaryId || ServerCompat.IsServerManaged(library, video))
        {
            return false;
        }

        return FindItem(primaryId) is not Video primary
            || primary.Id == video.Id
            || LinkedVersionsOf(primary).All(v => v.Id != video.Id);
    }

    /// <summary>Vero se c'è un solo principale e tutti gli altri vi sono collegati nei due sensi.</summary>
    private bool IsMerged(List<Video> videos)
    {
        var heads = videos.Where(v => ServerCompat.GetPrimaryId(v) is null).ToList();
        if (heads.Count != 1)
        {
            // Nessun principale nel gruppo: sono tutti versioni dello stesso video esterno al gruppo.
            return heads.Count == 0 && videos.Select(ServerCompat.GetPrimaryId).Distinct().Count() == 1;
        }

        var linked = LinkedVersionsOf(heads[0]).Select(v => v.Id).ToHashSet();
        return videos.Where(v => v.Id != heads[0].Id)
            .All(v => ServerCompat.GetPrimaryId(v) == heads[0].Id && linked.Contains(v.Id));
    }

    private Video ChoosePrimary(List<Video> videos)
    {
        // Un principale esistente resta tale: cambiarlo sposterebbe collezioni e playlist senza motivo.
        var ordered = videos
            .OrderByDescending(v => ServerCompat.GetPrimaryId(v) is null
                && (LinkedVersionsOf(v).Any() || ServerCompat.HasLocalVersions(library, v)))
            .ThenBy(v => v.Video3DFormat.HasValue || v.VideoType != VideoType.VideoFile);

        return (Config.PreferLowestResolution
                ? ordered.ThenBy(v => WidthOf(v) ?? int.MaxValue)
                : ordered.ThenByDescending(v => WidthOf(v) ?? 0))
            .ThenBy(v => v.Path, StringComparer.Ordinal)
            .First();
    }

    private List<VersionGroup> FindGroups(PluginConfiguration config)
    {
        var excludedItems = config.ExcludedItemIds.Select(ParseId).ToHashSet();
        var excludedLibraries = config.ExcludedLibraryIds.Select(ParseId).ToHashSet();
        var libraries = library.GetVirtualFolders()
            .SelectMany(f => f.Locations.Select(l => (Location: l, Id: ParseId(f.ItemId))))
            .OrderByDescending(x => x.Location.Length)
            .ToList();

        var series = new Dictionary<Guid, Series?>();
        var candidates = new List<Candidate>();
        foreach (var video in QueryVideos())
        {
            var wanted = video is Episode ? config.MergeEpisodes : config.MergeMovies;
            if (!wanted || excludedItems.Contains(video.Id) || !IsAnalyzed(video))
            {
                continue;
            }

            var libraryId = libraries.FirstOrDefault(l => IsInside(video.Path, l.Location)).Id;
            if (libraryId == Guid.Empty || excludedLibraries.Contains(libraryId))
            {
                continue;
            }

            candidates.Add(ToCandidate(video, libraryId, series));
        }

        return MergePlanner.FindGroups(
                candidates,
                new PlannerOptions
                {
                    MergeAcrossLibraries = config.MergeAcrossLibraries,
                    MaxRuntimeDifferencePercent = config.MaxRuntimeDifferencePercent
                })
            .ToList();
    }

    private Candidate ToCandidate(Video video, Guid libraryId, Dictionary<Guid, Series?> seriesCache)
    {
        var candidate = new Candidate
        {
            Id = video.Id,
            Kind = video is Episode ? VideoKind.Episode : VideoKind.Movie,
            Path = video.Path,
            Name = video.Name ?? string.Empty,
            LibraryId = libraryId.ToString("N"),
            RunTimeTicks = video.RunTimeTicks,
            ProviderIds = video.ProviderIds ?? []
        };

        if (video is not Episode episode)
        {
            return candidate;
        }

        // Subito dopo una scansione il campo può essere ancora vuoto: in quel caso vale la cartella.
        var seriesId = episode.SeriesId != Guid.Empty ? episode.SeriesId : episode.FindSeriesId();
        if (!seriesCache.TryGetValue(seriesId, out var series))
        {
            series = FindItem(seriesId) as Series;
            seriesCache[seriesId] = series;
        }

        return candidate with
        {
            SeriesId = seriesId,
            SeriesName = series?.Name ?? episode.SeriesName ?? string.Empty,
            SeriesYear = series?.ProductionYear,
            ProviderIds = series?.ProviderIds ?? [],
            Season = episode.ParentIndexNumber,
            Episode = episode.IndexNumber,
            EpisodeEnd = episode.IndexNumberEnd
        };
    }

    private IEnumerable<Video> QueryVideos()
    {
        var query = new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Episode],
            IsVirtualItem = false,
            Recursive = true,
            GroupByPresentationUniqueKey = false
        };
        ServerCompat.IncludeHiddenVersions(query);

        return ServerCompat.GetItemList(library, query)
            .OfType<Video>()
            .Where(v => v is Movie or Episode
                && v.ExtraType is null
                && v.IsFileProtocol
                && !string.IsNullOrEmpty(v.Path));
    }

    /// <summary>Riprende gli oggetti condivisi del server ed esclude le versioni gestite da lui.</summary>
    private List<Video> Load(VersionGroup group)
        => group.Items
            .Select(c => FindItem(c.Id))
            .OfType<Video>()
            .Where(v => !ServerCompat.IsServerManaged(library, v))
            .ToList();

    private IEnumerable<Video> LinkedVersionsOf(Video video)
        => ServerCompat.GetLinkedVersions(library, video)
            .Select(v => FindItem(v.Id))
            .OfType<Video>()
            .Where(v => v.Id != video.Id);

    private GroupInfo Describe(VersionGroup group)
    {
        var videos = Load(group);
        var native = videos.Count < 2;
        var merged = native || IsMerged(videos);
        var status = native ? "native" : merged ? "merged" : group.SkipReason is null ? "pending" : "skipped";
        var primaryId = merged
            ? videos.Find(v => ServerCompat.GetPrimaryId(v) is null)?.Id
            : status == "pending" ? ChoosePrimary(videos).Id : null;

        var versions = group.Items
            .Select(c => new VersionInfo(c.Id, c.Path, FindItem(c.Id) is Video v ? WidthOf(v) : null, c.Id == primaryId))
            .OrderByDescending(v => v.IsPrimary)
            .ThenByDescending(v => v.Width ?? 0)
            .ToList();
        return new GroupInfo(group.Title, status, status == "skipped" ? group.SkipReason : null, versions);
    }

    /// <summary>Come GetItemById, che però lancia un'eccezione con un id vuoto.</summary>
    private BaseItem? FindItem(Guid id) => id == Guid.Empty ? null : library.GetItemById(id);

    private static int? WidthOf(Video video)
        => video.Width > 0 ? video.Width : video.GetDefaultVideoStream()?.Width;

    /// <summary>Falso finché mancano i dati del file: deciderebbe senza conoscere durata e risoluzione.</summary>
    private static bool IsAnalyzed(Video video) => video.RunTimeTicks > 0 || video.DateLastRefreshed != DateTime.MinValue;

    private static Guid ParseId(string? value) => Guid.TryParse(value, out var id) ? id : Guid.Empty;

    private static bool IsInside(string path, string folder)
    {
        var root = folder.TrimEnd('/', '\\');
        return path.Length > root.Length
            && path.StartsWith(root, StringComparison.OrdinalIgnoreCase)
            && path[root.Length] is '/' or '\\';
    }

    /// <summary>Salva con qualche nuovo tentativo: SQLite può essere occupato, per esempio durante una scansione.</summary>
    private async Task SaveAsync(Video video, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await video.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (attempt < MaxAttempts && IsDatabaseBusy(ex))
            {
                logger.LogWarning("Database occupato, riprovo ({Attempt}/{Max})", attempt, MaxAttempts);
                await Task.Delay(TimeSpan.FromSeconds(attempt * 2), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static bool IsDatabaseBusy(Exception? ex)
    {
        for (; ex is not null; ex = ex.InnerException)
        {
            if (ex.Message.Contains("database is locked", StringComparison.OrdinalIgnoreCase)
                || ex.Message.Contains("database table is locked", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
