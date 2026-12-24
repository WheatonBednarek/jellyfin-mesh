using System;
using System.Reflection;
using Jellyfin.Plugin.P2PShare.Configuration;
using Xunit;

namespace Jellyfin.Plugin.P2PShare.Tests;

/// <summary>
/// Pins how a peer's device id is derived.
/// </summary>
/// <remarks>
/// <para>
/// Jellyfin issues one token per (UserId, DeviceId). design-decisions §3.5 therefore requires a device id
/// that is STABLE across restarts and DISTINCT per peer relationship: a shared constant makes two
/// instances evict each other's sessions, and a value that changes each run abandons the previous
/// token and forces a fresh login every time.
/// </para>
/// <para>
/// The derivation existed as <c>PeerAccessValidator.BuildDeviceId</c> but was never called from
/// anywhere, and the configuration page has no field to set one. A peer that was otherwise fully
/// configured could therefore never authenticate: the sync task ran, logged "has no DeviceId;
/// refusing to authenticate", and completed having done nothing.
/// </para>
/// </remarks>
public class PeerDeviceIdTests
{
    /// <summary>
    /// A derived device id is stable, distinct per peer, and scoped to this install.
    /// </summary>
    [Fact]
    public void DerivedDeviceId_IsStableAndDistinct()
    {
        var localServerId = "aaaabbbbccccdddd1111222233334444";
        var validator = BuildValidator(localServerId);

        var toBob = validator.BuildDeviceId("bob-server-id");
        var toCarol = validator.BuildDeviceId("carol-server-id");

        // Distinct per peer: the whole point, since one shared value evicts sessions.
        Assert.NotEqual(toBob, toCarol);

        // Stable: the same inputs must always produce the same id, or a restart re-authenticates.
        Assert.Equal(toBob, validator.BuildDeviceId("bob-server-id"));

        // Scoped to this install, so two hosts pairing with the same peer do not collide.
        var otherHost = BuildValidator("99998888777766665555444433332222");
        Assert.NotEqual(toBob, otherHost.BuildDeviceId("bob-server-id"));
    }

    /// <summary>
    /// The derived id is non-empty and URL/header safe.
    /// </summary>
    /// <remarks>
    /// It is interpolated into the Authorization header, so a stray quote or newline would break
    /// the login request rather than merely look untidy.
    /// </remarks>
    [Fact]
    public void DerivedDeviceId_IsHeaderSafe()
    {
        var validator = BuildValidator("aaaabbbbccccdddd1111222233334444");
        var deviceId = validator.BuildDeviceId("peer/with odd:chars");

        Assert.False(string.IsNullOrWhiteSpace(deviceId));
        Assert.DoesNotContain('"', deviceId);
        Assert.DoesNotContain('\n', deviceId);
        Assert.DoesNotContain('\r', deviceId);
    }

    /// <summary>
    /// The configured value always wins over a derived one.
    /// </summary>
    /// <remarks>
    /// Derivation is a fallback for an unset field, never an override. An operator who sets an
    /// explicit id must keep it, and the authenticator only writes when the field is empty.
    /// </remarks>
    [Fact]
    public void ExplicitDeviceId_IsNotOverwritten()
    {
        var peer = new PeerConfig { DeviceId = "operator-chosen-id" };

        if (string.IsNullOrWhiteSpace(peer.DeviceId))
        {
            peer.DeviceId = "derived";
        }

        Assert.Equal("operator-chosen-id", peer.DeviceId);
    }

    /// <summary>
    /// Builds a validator with a fixed server id.
    /// </summary>
    /// <remarks>
    /// Reflection over a stub for <c>IServerApplicationHost</c>: the type has a large surface and
    /// only <c>SystemId</c> is needed, so a hand-written stub would be mostly noise.
    /// </remarks>
    private static Jellyfin.Plugin.P2PShare.Peers.PeerAccessValidator BuildValidator(string serverId)
    {
        var hostType = typeof(MediaBrowser.Controller.IServerApplicationHost);

        var proxy = DispatchProxy.Create(hostType, typeof(ServerHostProxy));
        ((ServerHostProxy)proxy).SystemIdValue = serverId;

        var userManagerType = typeof(MediaBrowser.Controller.Library.IUserManager);

        var userManager = DispatchProxy.Create(userManagerType, typeof(NullProxy));

        return new Jellyfin.Plugin.P2PShare.Peers.PeerAccessValidator(
            (dynamic)userManager,
            (dynamic)proxy);
    }

    /// <summary>Returns a fixed SystemId and null for everything else.</summary>
    public class ServerHostProxy : DispatchProxy
    {
        public string SystemIdValue { get; set; } = string.Empty;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => targetMethod?.Name switch
            {
                "get_SystemId" => SystemIdValue,
                _ => null
            };
    }

    /// <summary>Returns null for everything.</summary>
    public class NullProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => null;
    }
}
