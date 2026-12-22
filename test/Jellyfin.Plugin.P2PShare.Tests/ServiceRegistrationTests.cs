using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Jellyfin.Plugin.P2PShare.Tests;

/// <summary>
/// Guards the dependency-injection wiring.
/// </summary>
/// <remarks>
/// A controller whose dependency is not registered fails only when a request first reaches it,
/// as a 500 from Jellyfin's exception middleware. That is exactly how
/// <c>PeerAccessValidator</c> shipped broken once: it was unused, so nothing exercised it, and
/// its constructor later gained a dependency that was never registered. These tests make that
/// class of mistake fail in CI instead of at runtime.
/// </remarks>
public class ServiceRegistrationTests
{
    /// <summary>
    /// Every controller in the plugin must be constructible from types the registrator registers.
    /// </summary>
    [Fact]
    public void EveryControllerDependencyIsRegistered()
    {
        var assembly = typeof(Plugin).Assembly;

        var controllerTypes = assembly.GetTypes()
            .Where(t => !t.IsAbstract && typeof(ControllerBase).IsAssignableFrom(t))
            .ToList();

        Assert.NotEmpty(controllerTypes);

        var registered = GetRegisteredServiceTypes();
        var missing = new List<string>();

        foreach (var controller in controllerTypes)
        {
            var ctor = controller.GetConstructors()
                .OrderByDescending(c => c.GetParameters().Length)
                .First();

            foreach (var parameter in ctor.GetParameters())
            {
                var type = parameter.ParameterType;

                // Framework types come from the host container, not the plugin's registrator.
                if (IsHostProvided(type))
                {
                    continue;
                }

                if (!registered.Contains(type))
                {
                    missing.Add($"{controller.Name} needs {type.Name}, which is not registered");
                }
            }
        }

        Assert.True(
            missing.Count == 0,
            "Unregistered controller dependencies (would be a runtime 500):\n  " + string.Join("\n  ", missing));
    }

    /// <summary>
    /// Every service the registrator adds must be constructible: either a concrete type, or an
    /// interface whose implementation type DI can also see.
    /// </summary>
    /// <remarks>
    /// <c>AddHostedService&lt;T&gt;()</c> legitimately registers the <c>IHostedService</c>
    /// interface and pairs it with the concrete implementation, so an interface ServiceType is
    /// only a problem when there is no ImplementationType to construct.
    /// </remarks>
    [Fact]
    public void RegisteredServicesAreConstructible()
    {
        var collection = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        new ServiceRegistrator().RegisterServices(collection, null!);

        Assert.NotEmpty(collection);

        var broken = collection
            .Where(d => d.ImplementationType is null && d.ImplementationFactory is null
                        && d.ImplementationInstance is null)
            .Select(d => d.ServiceType.Name)
            .ToList();

        Assert.True(
            broken.Count == 0,
            "Services registered with no way to construct them:\n  " + string.Join("\n  ", broken));
    }

    /// <summary>
    /// Reads the service types out of the registrator without booting a server.
    /// </summary>
    private static HashSet<Type> GetRegisteredServiceTypes()
    {
        var collection = new Microsoft.Extensions.DependencyInjection.ServiceCollection();

        // The registrator takes IServerApplicationHost, which needs no implementation to be
        // passed for a pure registration pass.
        new ServiceRegistrator().RegisterServices(collection, null!);

        return collection.Select(d => d.ServiceType).ToHashSet();
    }

    /// <summary>
    /// Types the Jellyfin host container supplies itself; the plugin must not register them.
    /// </summary>
    private static bool IsHostProvided(Type type)
    {
        var ns = type.Namespace ?? string.Empty;

        return ns.StartsWith("Microsoft.", StringComparison.Ordinal)
               || ns.StartsWith("System.", StringComparison.Ordinal)
               || ns.StartsWith("MediaBrowser.", StringComparison.Ordinal);
    }
}

/// <summary>
/// Guards the cache-persistence wiring.
/// </summary>
/// <remarks>
/// A download that writes bytes without recording a database row looks like it works — the file
/// is on disk and playback succeeds — but nothing can then detect completion, evict the entry, or
/// resume after a restart. That shipped once (a full 2.7 GB .part file with an empty
/// cache_entry table), so the call site is asserted here rather than trusted.
/// </remarks>
public class CachePersistenceWiringTests
{
    [Fact]
    public void StreamCoordinatorRecordsCacheProgress()
    {
        var source = File.ReadAllText(FindSourceFile("Cache/StreamCoordinator.cs"));

        Assert.Contains(
            "UpsertAsync",
            source,
            StringComparison.Ordinal);
    }

    [Fact]
    public void StreamCoordinatorFinalizesCompletedDownloads()
    {
        var source = File.ReadAllText(FindSourceFile("Cache/StreamCoordinator.cs"));

        Assert.Contains("FinalizeAsync", source, StringComparison.Ordinal);
    }

    /// <summary>
    /// Locates a plugin source file by walking up from the test assembly to the repository root.
    /// </summary>
    private static string FindSourceFile(string relativePath)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);

        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "Jellyfin.Plugin.P2PShare", relativePath);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        throw new FileNotFoundException($"Could not locate src/Jellyfin.Plugin.P2PShare/{relativePath} from {AppContext.BaseDirectory}");
    }
}
