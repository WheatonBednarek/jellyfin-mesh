using System.Security.Cryptography;
using Jellyfin.Plugin.P2PShare.Cache;
using Jellyfin.Plugin.P2PShare.Channel;
using Jellyfin.Plugin.P2PShare.Configuration;
using Jellyfin.Plugin.P2PShare.Manifest;
using Jellyfin.Plugin.P2PShare.Native;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.P2PShare.Import;

/// <summary>Copies one explicitly selected title into a real library independently of automatic imports.</summary>
public sealed class ManualSave(
    ILibraryManager library, ManifestCache manifest, NativeCatalog catalog, CacheStore store,
    StreamCoordinator streams, IHostApplicationLifetime lifetime, ILogger<ManualSave> logger)
{
    internal sealed record Choice(string Id, string Title, string Source, long Bytes, string Library, string Destination);
    internal sealed record Progress(string Id, string Title, long Bytes, long Total, bool Running, string Message);
    private sealed record Candidate(Choice Choice, StoredManifestItem Row, PeerConfig Peer, string Root);

    private readonly object _gate = new();
    private CancellationTokenSource? _active;
    private volatile Progress _status = new("", "", 0, 0, false, "");
    internal Progress Status => _status;

    internal IEnumerable<Choice> Search(string query)
    {
        var terms = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (terms.Length == 0)
        {
            return [];
        }

        return Candidates(null, terms).Select(c => c.Choice).Take(50).ToList();
    }

    private IEnumerable<Candidate> Candidates(string? id, string[] terms)
    {
        var config = Plugin.Instance!.Configuration;
        var folders = library.GetVirtualFolders(false)
            .SelectMany(f => f.Locations.Select(root => (f.Name, f.CollectionType, Root: root)))
            .Where(f => !catalog.Owns(f.Root) && Path.IsPathFullyQualified(f.Root)).ToArray();
        foreach (var peer in config.Peers.Where(p => p.Enabled))
        {
            foreach (var row in manifest.GetCurrentItems(peer.ResolvePeerId()).Where(NativeCatalog.CanIndex))
            {
                if (row.SizeBytes <= 0)
                {
                    continue;
                }

                var item = row.Item;
                var movie = row.Kind == "Movie";
                var title = movie ? (item.ProductionYear is int year ? $"{item.Name} ({year})" : item.Name)
                    : $"{item.SeriesName} S{item.ParentIndexNumber:D2}E{item.IndexNumber:D2} · {item.Name}";
                if (!terms.All(t => title.Contains(t, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                foreach (var folder in folders.Where(f => f.CollectionType ==
                    (movie ? CollectionTypeOptions.movies : CollectionTypeOptions.tvshows)))
                {
                    var plan = ImportPlanner.Preview(row, folder.Root);
                    if (!plan.IsActionable)
                    {
                        continue;
                    }

                    // A stale button cannot redirect a save after a peer or library change.
                    var key = NativeCatalog.Hash($"{row.PeerServerId}\n{row.CacheKey}\n{row.SizeBytes}\n{plan.DestinationPath}");
                    if (id is null || key == id)
                    {
                        var source = $"{peer.Name} · {SourceQuality.From(item).Label} · {item.Container}";
                        yield return new(new(key, title, source, row.SizeBytes, folder.Name, plan.DestinationPath),
                            row, peer, folder.Root);
                    }
                }
            }
        }
    }

    internal Progress Start(string id)
    {
        var candidate = Candidates(id, []).FirstOrDefault();
        if (candidate is null)
        {
            return new(id, "", 0, 0, false, "Item or library changed. Search again.");
        }

        var choice = candidate.Choice;
        lock (_gate)
        {
            if (_active is not null)
            {
                return _status;
            }

            var owned = new LocalOwnershipIndex([candidate.Row.Item], q => library.GetItemList(q),
                store.ListImportedPaths(), path => library.FindByPath(path, false), catalog.Owns);
            if (owned.Find(candidate.Row.Item) is not null || File.Exists(choice.Destination))
            {
                return _status = new(id, choice.Title, 0, choice.Bytes, false, "Already in your library.");
            }

            var cancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
            _active = cancel;
            _status = new(id, choice.Title, 0, choice.Bytes, true, "Saving");
            _ = Task.Run(() => SaveAsync(candidate, cancel.Token));
            return _status;
        }
    }

    internal void Cancel(string id)
    {
        lock (_gate)
        {
            if (_status.Id == id)
            {
                _active?.Cancel();
            }
        }
    }

    private async Task SaveAsync(Candidate candidate, CancellationToken token)
    {
        var choice = candidate.Choice;
        var row = candidate.Row;
        var result = "Save failed. Check free space, library permissions and peer availability.";
        var published = false;
        try
        {
            var cached = await store.GetRecordAsync(row.CacheKey).ConfigureAwait(false);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(3));
            await using var local = cached is { State: CacheEntryState.Complete, VerifiedAt: not null, FinalPath: { } path }
                && File.Exists(path) && new FileInfo(path).Length == choice.Bytes ? File.OpenRead(path) : null;
            using var reply = local is null ? await streams.OpenPeerRangeAsync(candidate.Peer, row.Item, 0,
                choice.Bytes, choice.Bytes, timeout.Token).ConfigureAwait(false) : null;
            await using var remote = reply is null ? null : await reply.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            await PublishAsync(local ?? remote!, candidate.Root, choice.Destination, choice.Bytes,
                row.Item.Sha256 ?? (local is null ? null : cached?.Sha256), bytes =>
                {
                    timeout.CancelAfter(TimeSpan.FromMinutes(3));
                    if (local is null)
                    {
                        StreamCoordinator.RecordRelayBytes(bytes - _status.Bytes);
                    }

                    _status = _status with { Bytes = bytes };
                }, timeout.Token).ConfigureAwait(false);
            published = true;
            library.QueueLibraryScan();
            result = $"Saved to {choice.Library}. Library scan queued.";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            result = "Save cancelled.";
        }
        catch (Exception ex)
        {
            if (published)
            {
                result = $"Saved to {choice.Library}. Run a library scan to see it.";
            }

            logger.LogWarning(ex, "Manual library save failed for {Key}", row.CacheKey);
        }
        finally
        {
            lock (_gate)
            {
                _active?.Dispose();
                _active = null;
                _status = _status with { Running = false, Message = result };
            }
        }
    }

    // Stage on the destination volume so even a large cross-device save never exposes a partial video.
    internal static async Task PublishAsync(Stream input, string root, string destination, long size,
        string? expectedHash, Action<long> progress, CancellationToken token)
    {
        var directory = new DirectoryInfo(root);
        if (!directory.Exists || directory.LinkTarget is not null || size <= 0)
        {
            throw new IOException("Library folder unavailable or invalid file size.");
        }

        var relative = Path.GetRelativePath(root, Path.GetDirectoryName(destination)!);
        foreach (var segment in relative.Split(Path.DirectorySeparatorChar))
        {
            if (segment is "" or "." or ".." || segment.StartsWith('.') || Path.IsPathRooted(segment))
            {
                throw new IOException("Invalid media directory.");
            }

            directory = new DirectoryInfo(Path.Combine(directory.FullName, segment));
            if (directory.LinkTarget is not null)
            {
                throw new IOException("Refusing to publish through a symbolic link.");
            }

            directory.Create();
        }

        var temp = Path.Combine(directory.FullName, $".mesh-{Guid.NewGuid():N}.part");
        await using var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, true);
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[256 * 1024];
            long total = 0;
            int count;
            while ((count = await input.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
            {
                if (count > size - total)
                {
                    throw new InvalidDataException("Peer sent more data than advertised.");
                }

                hash.AppendData(buffer, 0, count);
                await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                total += count;
                progress(total);
            }

            if (total != size || (!string.IsNullOrEmpty(expectedHash)
                && !string.Equals(Convert.ToHexStringLower(hash.GetHashAndReset()), expectedHash, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidDataException("Peer length or checksum mismatch.");
            }

            await output.DisposeAsync().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            File.Move(temp, destination, overwrite: false);
        }
        catch
        {
            await output.DisposeAsync().ConfigureAwait(false);
            File.Delete(temp);
            throw;
        }
    }
}
