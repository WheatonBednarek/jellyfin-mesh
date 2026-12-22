using System;
using Jellyfin.Plugin.P2PShare.Cache;
using Jellyfin.Plugin.P2PShare.Channel;
using Jellyfin.Plugin.P2PShare.Import;
using Jellyfin.Plugin.P2PShare.Manifest;
using Jellyfin.Plugin.P2PShare.Peers;
using Jellyfin.Plugin.P2PShare.Storage;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.P2PShare;

/// <summary>
/// Registers the plugin's services with the server container.
/// </summary>
/// <remarks>
/// HANDOFF §4.5: this interface requires a parameterless constructor, and
/// <c>ApplicationHost.RegisterServices</c> feeds the same <see cref="IServiceCollection"/> that
/// <c>Startup.ConfigureServices</c> later adds hosted services to — so <c>AddHostedService</c>
/// from here works.
/// </remarks>
public class ServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        ArgumentNullException.ThrowIfNull(serviceCollection);

        // Paths and persistence.
        serviceCollection.AddSingleton<PluginPaths>();
        serviceCollection.AddSingleton<StateStore>();
        serviceCollection.AddSingleton<CachePathResolver>();

        // Peer transport and manifest handling.
        serviceCollection.AddSingleton<PeerAccessValidator>();
        serviceCollection.AddSingleton<PeerAuthenticator>();
        serviceCollection.AddSingleton<PeerClientFactory>();
        serviceCollection.AddSingleton<ManifestCache>();
        serviceCollection.AddSingleton<ManifestService>();
        serviceCollection.AddSingleton<ShareService>();

        // Cache layer. The reader coordinator is the single highest-risk component
        // (HANDOFF §8), so it is a singleton owning all per-key locking.
        serviceCollection.AddSingleton<CacheStore>();
        serviceCollection.AddSingleton<StreamCoordinator>();

        // Cache hardening (HANDOFF §10 phase 5). Both take the store's per-key gate, so they must
        // be the same instances the store's readers are using — hence singletons, like the store.
        serviceCollection.AddSingleton<CacheVerifier>();
        serviceCollection.AddSingleton<StreamTokenService>();
        serviceCollection.AddSingleton<CacheEvictor>();

        // Import layer.
        serviceCollection.AddSingleton<ImportPlanner>();
        serviceCollection.AddSingleton<ImportService>();

        // Remote items surface through a channel.
        //
        // Registering the concrete type is NOT enough. In Jellyfin 12.x, ChannelManager takes
        // IEnumerable<IChannel> by constructor injection
        // (src/Jellyfin.LiveTv/Channels/ChannelManager.cs:81), so the implementation must be
        // registered AGAINST the IChannel service type to be discovered. Registering only
        // PeerChannel leaves "My Media" empty with no error anywhere.
        //
        // IRequiresMediaInfoCallback is registered separately because ChannelManager resolves
        // that capability by its own interface, not through IChannel.
        serviceCollection.AddSingleton<PeerChannel>();
        serviceCollection.AddSingleton<IChannel>(sp => sp.GetRequiredService<PeerChannel>());
        serviceCollection.AddSingleton<IRequiresMediaInfoCallback>(sp => sp.GetRequiredService<PeerChannel>());

        // Background work.
        serviceCollection.AddHostedService<PlaybackStopWatcher>();
    }
}
