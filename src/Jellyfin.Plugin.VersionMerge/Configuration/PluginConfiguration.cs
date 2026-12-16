using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.VersionMerge.Configuration;

/// <summary>Impostazioni salvate dal server in XML.</summary>
public class PluginConfiguration : BasePluginConfiguration
{
    public bool MergeEpisodes { get; set; } = true;

    public bool MergeMovies { get; set; } = true;

    /// <summary>Esegue l'unione al termine di ogni scansione completa della libreria.</summary>
    public bool RunAfterLibraryScan { get; set; } = true;

    /// <summary>Permette di unire elementi che stanno in librerie diverse.</summary>
    public bool MergeAcrossLibraries { get; set; }

    /// <summary>Usa come versione principale quella a risoluzione più bassa invece che più alta.</summary>
    public bool PreferLowestResolution { get; set; }

    /// <summary>Differenza di durata massima, in percentuale. 0 disattiva il controllo.</summary>
    public int MaxRuntimeDifferencePercent { get; set; } = 25;

    /// <summary>Id delle librerie da ignorare.</summary>
    public string[] ExcludedLibraryIds { get; set; } = [];

    /// <summary>Id dei singoli video da non unire.</summary>
    public string[] ExcludedItemIds { get; set; } = [];
}
