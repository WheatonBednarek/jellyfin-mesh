using System;
using System.Net.Http;
using Jellyfin.Plugin.P2PShare.Cache;
using Jellyfin.Plugin.P2PShare.Channel;
using Jellyfin.Plugin.P2PShare.Import;
using Jellyfin.Plugin.P2PShare.Manifest;
using Jellyfin.Plugin.P2PShare.Peers;
using Jellyfin.Plugin.P2PShare.Native;
using MediaBrowser.Controller.Library;
using Jellyfin.Plugin.P2PShare.Storage;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.P2PShare;

/// <summary>
/// Registers the plugin's services with the server container.
/// </summary>
/// <remarks>
/// design-decisions §3.4: this interface requires a parameterless constructor, and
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

        // Peer transport. Configured explicitly, because the default client Jellyfin hands out is
        // wrong for this workload in a way that hangs the player.
        //
        //   * HttpClient.Timeout defaults to 100s and is an OVERALL budget covering the whole
        //     response body, so it cannot be left in place for a multi-gigabyte download, and it
        //     is not a connect timeout either.
        //   * Jellyfin's default primary handler is HappyEyeballs with a ConnectCallback that has
        //     NO ConnectTimeout (Jellyfin.Networking/HttpClientExtension.cs). Against a peer whose
        //     address is black-holed — a firewall DROP, a stopped container on a stale IP — the
        //     connect hangs indefinitely, so the stream request never returns and the user sees a
        //     spinner forever instead of an error. design-decisions §7 requires fail-fast.
        //
        // So: no overall timeout (long downloads are legitimate), a bounded connect timeout, and
        // a pooled-connection lifetime so DNS changes and a re-pointed peer are picked up.
        serviceCollection.AddHttpClient(PeerClientFactory.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                ConnectTimeout = TimeSpan.FromSeconds(10),
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                AllowAutoRedirect = false
            })
            .ConfigureHttpClient(client => client.Timeout = Timeout.InfiniteTimeSpan);

        // Peer transport and manifest handling.
        serviceCollection.AddSingleton<PeerAccessValidator>();
        serviceCollection.AddSingleton(sp => new PeerUploadLimiter(
            PeerAccessValidator.GetMaxConcurrentUploads(
                Plugin.Instance?.Configuration ?? new Configuration.PluginConfiguration())));
        serviceCollection.AddSingleton<PeerAuthenticator>();
        serviceCollection.AddSingleton<PeerClientFactory>();
        serviceCollection.AddSingleton<ManifestCache>();
        serviceCollection.AddSingleton<ManifestService>();
        serviceCollection.AddSingleton<ShareService>();

        // Cache layer. The reader coordinator is the single highest-risk component
        // (design-decisions §7), so it is a singleton owning all per-key locking.
        serviceCollection.AddSingleton<CacheStore>();
        serviceCollection.AddSingleton<StreamCoordinator>();

        // Cache hardening. Both take the store's per-key gate, so they must be the same instances the
        // store's readers are using — hence singletons, like the store.
        serviceCollection.AddSingleton<CacheVerifier>();
        serviceCollection.AddSingleton<StreamTokenService>();
        serviceCollection.AddSingleton<CacheEvictor>();

        // Import layer.
        serviceCollection.AddSingleton<ManualSave>();
        serviceCollection.AddHostedService<SaveQueueStartup>();
        serviceCollection.AddSingleton<SavePlaylistStore>();
        serviceCollection.AddScoped<SavePlaylistFilter>();
        serviceCollection.Configure<MvcOptions>(options => options.Filters.AddService<SavePlaylistFilter>());
        serviceCollection.AddSingleton<PeerTrafficFilter>();
        serviceCollection.Configure<MvcOptions>(options => options.Filters.AddService<PeerTrafficFilter>());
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

        serviceCollection.AddSingleton<ClientStreamFilter>();
        serviceCollection.Configure<MvcOptions>(options => options.Filters.AddService<ClientStreamFilter>());
        serviceCollection.AddSingleton<SharedQualityFilter>();
        serviceCollection.Configure<MvcOptions>(options => options.Filters.AddService<SharedQualityFilter>());

        serviceCollection.AddSingleton<NativeCatalog>();
        serviceCollection.AddSingleton<NativeLibraries>();

        // ApplicationHost registers the server singleton before plugins. Keep DI responsible
        // for its lifetime and only wrap that known registration shape.
        var original = serviceCollection.LastOrDefault(d => d.ServiceType == typeof(IMediaSourceManager));
        if (original?.ImplementationType is { } implementation && original.Lifetime == ServiceLifetime.Singleton)
        {
            serviceCollection.Remove(original);
            serviceCollection.AddSingleton(implementation);
            serviceCollection.AddSingleton<IMediaSourceManager>(sp => new NativeSources(
                (IMediaSourceManager)sp.GetRequiredService(implementation),
                sp.GetRequiredService<NativeCatalog>(), applicationHost, sp.GetRequiredService<StreamTokenService>()));
        }

        // Background work.
        serviceCollection.AddHostedService<PlaybackStopWatcher>();
    }
}
