using System;
using System.Collections.Generic;
using Jellyfin.Plugin.P2PShare.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.P2PShare;

/// <summary>
/// The P2P Share plugin: lets independent Jellyfin instances share media lazily.
/// </summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    /// <summary>
    /// Initializes a new instance of the <see cref="Plugin"/> class.
    /// </summary>
    /// <param name="applicationPaths">Jellyfin's path provider.</param>
    /// <param name="xmlSerializer">Jellyfin's XML serializer.</param>
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    /// <summary>
    /// Gets the live plugin instance.
    /// </summary>
    /// <remarks>
    /// Jellyfin constructs one plugin instance; several components need access to the
    /// current configuration without a DI round trip.
    /// </remarks>
    public static Plugin? Instance { get; private set; }

    /// <inheritdoc />
    public override string Name => "P2P Share";

    /// <inheritdoc />
    public override string Description =>
        "Share media between independent Jellyfin instances: browse a peer's granted libraries "
        + "as a channel, play items by downloading-while-streaming, and cache them locally.";

    /// <inheritdoc />
    public override Guid Id => Guid.Parse("7f3a1c62-9d84-4b21-8e57-2c6d0f9a4b13");

    /// <inheritdoc />
    public IEnumerable<PluginPageInfo> GetPages()
    {
        var ns = GetType().Namespace;
        return new[]
        {
            new PluginPageInfo
            {
                Name = "P2PShare",
                DisplayName = "P2P Share",
                EmbeddedResourcePath = string.Format(
                    System.Globalization.CultureInfo.InvariantCulture,
                    "{0}.Configuration.configPage.html",
                    ns),
                EnableInMainMenu = true,
                MenuSection = "server",
                MenuIcon = "share"
            }
        };
    }
}
