using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.VersionMerge.Services;

/// <summary>Unione dopo la scansione della libreria.</summary>
public sealed class MergePostScanTask(VersionMergeService service) : ILibraryPostScanTask
{
    public async Task Run(IProgress<double> progress, CancellationToken cancellationToken)
    {
        if (Plugin.Instance!.Configuration.RunAfterLibraryScan)
        {
            await service.WaitForMetadataAsync(cancellationToken).ConfigureAwait(false);
            await service.MergeAllAsync(progress, cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>Attività pianificata di unione, ogni notte per i file aggiunti senza scansione completa.</summary>
public sealed class MergeScheduledTask(VersionMergeService service) : IScheduledTask
{
    public string Name => "Unisci versioni multiple";

    public string Key => "VersionMergeMergeAll";

    public string Description => "Unisce le versioni dello stesso film o episodio.";

    public string Category => "Version Merge";

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        await service.WaitForMetadataAsync(cancellationToken).ConfigureAwait(false);
        await service.MergeAllAsync(progress, cancellationToken).ConfigureAwait(false);
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() =>
    [
        new TaskTriggerInfo { Type = TaskTriggerInfoType.DailyTrigger, TimeOfDayTicks = TimeSpan.FromHours(4).Ticks }
    ];
}

/// <summary>Attività pianificata di separazione, solo manuale.</summary>
public sealed class SplitScheduledTask(VersionMergeService service) : IScheduledTask
{
    public string Name => "Separa tutte le versioni";

    public string Key => "VersionMergeSplitAll";

    public string Description => "Annulla tutte le unioni. Disattiva prima quella automatica, altrimenti verranno ricreate.";

    public string Category => "Version Merge";

    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
        => service.SplitAllAsync(progress, cancellationToken);

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => [];
}
