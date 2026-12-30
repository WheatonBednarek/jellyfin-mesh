using System;
using System.Security.Claims;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.P2PShare.Import;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Model.Entities;
using Xunit;

namespace Jellyfin.Plugin.P2PShare.Tests;

public class SavePlaylistTests
{
    [Fact]
    public void OnlyPrivateUnsharedVideoPlaylistOwnedByUserIsEligible()
    {
        var owner = Guid.NewGuid();
        var playlist = new Playlist { OwnerUserId = owner };
        playlist.SetMediaType(MediaType.Video);
        Assert.True(SavePlaylistStore.IsPrivateOwned(playlist, owner));
        Assert.False(SavePlaylistStore.IsPrivateOwned(playlist, Guid.NewGuid()));
        playlist.OpenAccess = true;
        Assert.False(SavePlaylistStore.IsPrivateOwned(playlist, owner));
        playlist.OpenAccess = false;
        playlist.Shares = [new PlaylistUserPermissions(Guid.NewGuid(), true)];
        Assert.False(SavePlaylistStore.IsPrivateOwned(playlist, owner));
        playlist.Shares = [];
        playlist.SetMediaType(MediaType.Audio);
        Assert.False(SavePlaylistStore.IsPrivateOwned(playlist, owner));
    }

    [Fact]
    public void ApiKeysAndAnonymousUsersCannotActAsPlaylistOwner()
    {
        var id = Guid.NewGuid();
        var claims = new[] { new Claim("Jellyfin-UserId", id.ToString()) };
        Assert.True(SavePlaylistIdentity.TryGetUser(new ClaimsPrincipal(new ClaimsIdentity(claims, "test")), out var found));
        Assert.Equal(id, found);
        Assert.False(SavePlaylistIdentity.TryGetUser(new ClaimsPrincipal(new ClaimsIdentity(claims)), out _));
        Assert.False(SavePlaylistIdentity.TryGetUser(new ClaimsPrincipal(new ClaimsIdentity(
            [.. claims, new Claim("Jellyfin-IsApiKey", "true")], "test")), out _));
    }
}
