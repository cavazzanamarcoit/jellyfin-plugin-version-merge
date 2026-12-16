using System.Globalization;
using System.Reflection;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.VersionMerge.Services;

/// <summary>Unico punto in cui le API delle versioni di Jellyfin supportate differiscono.</summary>
internal static class ServerCompat
{
    // Alcuni NAS (TerraMaster) distribuiscono come "10.11.0" uno stadio di sviluppo precedente, in cui
    // GetItemList restituisce List invece di IReadOnlyList. Una chiamata diretta lì non si risolve.
    private static readonly MethodInfo _getItemList =
        typeof(ILibraryManager).GetMethod("GetItemList", [typeof(InternalItemsQuery)])
        ?? throw new MissingMethodException(nameof(ILibraryManager), "GetItemList");

    public static IEnumerable<BaseItem> GetItemList(ILibraryManager library, InternalItemsQuery query)
        => (IEnumerable<BaseItem>)_getItemList.Invoke(library, BindingFlags.DoNotWrapExceptions, null, [query], null)!;

    /// <summary>Attivazione giornaliera. Il tipo del campo Type era una stringa, poi è diventato un enum.</summary>
    public static TaskTriggerInfo CreateDailyTrigger(TimeSpan timeOfDay)
    {
        const string Daily = "DailyTrigger";
        var trigger = new TaskTriggerInfo { TimeOfDayTicks = timeOfDay.Ticks };
        var type = typeof(TaskTriggerInfo).GetProperty("Type")!;
        type.SetValue(trigger, type.PropertyType == typeof(string) ? Daily : Enum.Parse(type.PropertyType, Daily));
        return trigger;
    }

#if JELLYFIN_12
    public static Guid? GetPrimaryId(Video video)
        => video.PrimaryVersionId is { } id && id != Guid.Empty ? id : null;

    public static void SetPrimaryId(Video video, Guid? id) => video.SetPrimaryVersionId(id);

    public static IEnumerable<Video> GetLinkedVersions(ILibraryManager library, Video video)
        => library.GetLinkedAlternateVersions(video);

    /// <summary>Le versioni "locali" appartengono al server, che le ricrea a ogni scansione.</summary>
    public static bool IsServerManaged(ILibraryManager library, Video video)
        => video.OwnerId != Guid.Empty
            || (GetPrimaryId(video) is { } id
                && library.GetItemById(id) is Video primary
                && library.GetLocalAlternateVersionIds(primary).Contains(video.Id));

    public static bool HasLocalVersions(ILibraryManager library, Video video)
        => library.GetLocalAlternateVersionIds(video).Any();

    public static void IncludeHiddenVersions(InternalItemsQuery query) => query.IncludeOwnedItems = true;

    public static LinkedChild CreateLink(Video video)
        => new() { ItemId = video.Id, Type = LinkedChildType.LinkedAlternateVersion };

    public static Task RerouteReferencesAsync(ILibraryManager library, Guid from, Guid to)
        => library.RerouteLinkedChildReferencesAsync(from, to);
#else
    public static Guid? GetPrimaryId(Video video)
        => Guid.TryParse(video.PrimaryVersionId, out var id) && id != Guid.Empty ? id : null;

    public static void SetPrimaryId(Video video, Guid? id)
        => video.SetPrimaryVersionId(id?.ToString("N", CultureInfo.InvariantCulture));

    public static IEnumerable<Video> GetLinkedVersions(ILibraryManager library, Video video)
        => video.GetLinkedAlternateVersions();

    public static bool IsServerManaged(ILibraryManager library, Video video) => video.OwnerId != Guid.Empty;

    public static bool HasLocalVersions(ILibraryManager library, Video video) => video.LocalAlternateVersions.Length > 0;

    public static void IncludeHiddenVersions(InternalItemsQuery query)
    {
        // In 10.11 basta non raggruppare per PresentationUniqueKey.
    }

    public static LinkedChild CreateLink(Video video) => new() { ItemId = video.Id, Path = video.Path };

    public static Task RerouteReferencesAsync(ILibraryManager library, Guid from, Guid to) => Task.CompletedTask;
#endif
}
