using Jellyfin.Plugin.VersionMerge.Configuration;
using Jellyfin.Plugin.VersionMerge.Services;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.VersionMerge;

/// <summary>Punto di ingresso del plugin.</summary>
public sealed class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    public static Plugin? Instance { get; private set; }

    public override string Name => "Version Merge";

    public override string Description => "Unisce le versioni multiple di film ed episodi, anche in cartelle diverse.";

    public override Guid Id => new("6f0c2b0e-6d0b-4a53-9b5e-2f6f3c1d7a48");

    public IEnumerable<PluginPageInfo> GetPages() =>
    [
        new PluginPageInfo
        {
            Name = Name,
            EmbeddedResourcePath = "Jellyfin.Plugin.VersionMerge.Web.config.html"
        }
    ];
}

/// <summary>Registra i servizi del plugin nel server.</summary>
public sealed class ServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
        => serviceCollection.AddSingleton<VersionMergeService>();
}
