using System.Text.Json;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.P2PShare.Storage;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Model.Playlists;

namespace Jellyfin.Plugin.P2PShare.Import;

/// <summary>Stores an explicit per-user link to the private save playlist.</summary>
public sealed class SavePlaylistStore(PluginPaths paths, IPlaylistManager playlists)
{
    internal const string PlaylistName = "Save to my server";
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _path = Path.Combine(paths.DataFolder, "save-playlists.json");

    private Dictionary<Guid, Guid> Read() => File.Exists(_path)
        ? JsonSerializer.Deserialize<Dictionary<Guid, Guid>>(File.ReadAllText(_path)) ?? new()
        : new();

    private void Write(Dictionary<Guid, Guid> links)
    {
        var temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(links));
        File.Move(temp, _path, true);
    }

    internal static bool IsPrivateOwned(Playlist? playlist, Guid userId) =>
        playlist is not null && playlist.OwnerUserId == userId && !playlist.OpenAccess && playlist.Shares.Count == 0
        && playlist.PlaylistMediaType == MediaType.Video;

    internal async Task<Guid?> Get(Guid userId)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!Read().TryGetValue(userId, out var id)) return null;
            return IsPrivateOwned(playlists.GetPlaylistForUser(id, userId), userId) ? id : null;
        }
        finally { _gate.Release(); }
    }

    internal async Task<Guid> Enable(Guid userId)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var links = Read();
            if (links.TryGetValue(userId, out var existing)
                && IsPrivateOwned(playlists.GetPlaylistForUser(existing, userId), userId)) return existing;
            var created = await playlists.CreatePlaylist(new PlaylistCreationRequest
            {
                Name = PlaylistName, UserId = userId, MediaType = MediaType.Video, Public = false, Users = []
            }).ConfigureAwait(false);
            var id = Guid.Parse(created.Id);
            if (!IsPrivateOwned(playlists.GetPlaylistForUser(id, userId), userId))
                throw new InvalidOperationException("Created playlist is not private and owned by this user.");
            links[userId] = id;
            Write(links);
            return id;
        }
        finally { _gate.Release(); }
    }

    internal async Task Disable(Guid userId)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var links = Read();
            if (links.Remove(userId)) Write(links);
        }
        finally { _gate.Release(); }
    }
}
