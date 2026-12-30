using System.Security.Cryptography;
using System.Text.Json;
using Jellyfin.Plugin.P2PShare.Storage;
using Jellyfin.Plugin.P2PShare.Cache;
using Jellyfin.Plugin.P2PShare.Channel;
using Jellyfin.Plugin.P2PShare.Configuration;
using Jellyfin.Plugin.P2PShare.Manifest;
using Jellyfin.Plugin.P2PShare.Native;
using Jellyfin.Plugin.P2PShare.Peers;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.P2PShare.Import;

/// <summary>Copies one explicitly selected title into a real library independently of automatic imports.</summary>
public sealed class ManualSave(
    ILibraryManager library, ManifestCache manifest, NativeCatalog catalog, CacheStore store,
    StreamCoordinator streams, IHostApplicationLifetime lifetime, ILogger<ManualSave> logger,
    PluginPaths paths, ILibraryMonitor monitor)
{
    internal sealed record Choice(string Id, string Title, string Source, long Bytes, string Library, string Destination, string Quality);
    internal sealed record Progress(string Id, string Title, long Bytes, long Total, bool Running, string Message,
        string State = "Failed", string Library = "", string Destination = "", string Root = "", Guid? ItemId = null, string? SourceKey = null);
    private sealed record QueueFile(int Version, List<Progress> Jobs);
    private sealed record Candidate(Choice Choice, StoredManifestItem Row, PeerConfig Peer, string Root);

    private readonly object _gate = new();
    private readonly List<Progress> _jobs = [];
    private CancellationTokenSource? _active;
    private string? _activeId;
    private bool _initialized;
    private bool _workerRunning;
    private string QueuePath => Path.Combine(paths.DataFolder, "save-queue.json");
    internal Progress Status { get { StartQueue(); lock (_gate) { return _jobs.FirstOrDefault(j => j.State == "Saving") ?? _jobs.LastOrDefault() ?? new("", "", 0, 0, false, ""); } } }
    internal IReadOnlyList<Progress> Queue { get { lock (_gate) { return _jobs.ToArray(); } } }

    /// <summary>Recovers interrupted saves and starts waiting jobs after the server starts.</summary>
    public void StartQueue()
    {
        lock (_gate)
        {
            if (_initialized) return;
            if (File.Exists(QueuePath))
            {
                var saved = JsonSerializer.Deserialize<QueueFile>(File.ReadAllText(QueuePath))
                    ?? throw new InvalidDataException("Invalid save queue.");
                if (saved.Version != 1) throw new InvalidDataException("Unsupported save queue version.");
                _jobs.Clear();
                _jobs.AddRange(saved.Jobs);
                for (var i = 0; i < _jobs.Count; i++)
                {
                    var job = _jobs[i];
                    if (job.State != "Saving") continue;
                    CleanupPartial(job);
                    _jobs[i] = job with { Running = false, State = "Failed", Message = "Save interrupted. Retry to start again." };
                }
                Persist();
            }
            _initialized = true;
            Wake();
        }
    }

    private void Persist()
    {
        var temp = QueuePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(new QueueFile(1, _jobs)));
        File.Move(temp, QueuePath, true);
    }

    private void Wake()
    {
        if (_workerRunning || lifetime.ApplicationStopping.IsCancellationRequested || !_jobs.Any(j => j.State == "Queued")) return;
        _workerRunning = true;
        _ = Task.Run(async () =>
        {
            try { await ProcessQueueAsync().ConfigureAwait(false); }
            catch (Exception ex)
            {
                // In particular, a full config volume must not strand the worker
                // forever or start the next download without a durable record.
                lock (_gate)
                {
                    _active?.Dispose();
                    _active = null;
                    _activeId = null;
                    _workerRunning = false;
                    _initialized = false;
                }
                logger.LogError(ex, "Save queue paused. Check the plugin data directory.");
            }
        });
    }

    private static string PartialPath(Progress job) => Path.Combine(Path.GetDirectoryName(job.Destination)!, $".mesh-{job.Id}.part");

    private void CleanupPartial(Progress job)
    {
        // Only remove our exact staging name beneath its recorded, non-symlink library root.
        try
        {
            var parent = Path.GetDirectoryName(job.Destination);
            var root = job.Root;
            if (!Path.IsPathFullyQualified(root) || parent is null
                || !parent.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                || job.Id.Length != 32 || !job.Id.All(Uri.IsHexDigit)) return;
            var dir = new DirectoryInfo(root);
            if (dir.LinkTarget is not null) return;
            foreach (var segment in Path.GetRelativePath(root, parent).Split(Path.DirectorySeparatorChar))
            {
                if (segment is "" or "." or ".." || segment.StartsWith('.')) return;
                dir = new DirectoryInfo(Path.Combine(dir.FullName, segment));
                if (dir.LinkTarget is not null) return;
            }
            if (File.Exists(PartialPath(job))) File.Delete(PartialPath(job));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not remove interrupted save staging file for {Id}", job.Id);
        }
    }

    internal IEnumerable<Choice> Search(string query)
    {
        var terms = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (terms.Length == 0)
        {
            return [];
        }

        return Candidates(null, terms).Select(c => c.Choice).Take(50).ToList();
    }

    private IEnumerable<Candidate> Candidates(string? id, string[] terms, StoredManifestItem? selected = null)
    {
        var config = Plugin.Instance!.Configuration;
        var folders = library.GetVirtualFolders(false)
            .SelectMany(f => f.Locations.Select(root => (f.Name, f.CollectionType, Root: root)))
            .Where(f => !catalog.Owns(f.Root) && Path.IsPathFullyQualified(f.Root)).ToArray();
        foreach (var peer in config.Peers.Where(p => p.Enabled && PeerSavePolicy.Permitted(p)))
        {
            if (selected is not null && peer.ResolvePeerId() != selected.PeerServerId) continue;
            if (selected is not null && manifest.GetPlaybackItem(selected.CacheKey, [peer]) is null) continue;
            IEnumerable<StoredManifestItem> rows = selected is null ? manifest.GetCurrentItems(peer.ResolvePeerId()) : [selected];
            foreach (var row in rows.Where(NativeCatalog.CanIndex))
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
                        var source = $"{peer.Name} · {item.Container}";
                        yield return new(new(key, title, source, row.SizeBytes, folder.Name, plan.DestinationPath, SourceQuality.From(item).Details),
                            row, peer, folder.Root);
                    }
                }
            }
        }
    }

    internal IEnumerable<Choice> Item(Guid itemId)
    {
        var item = library.GetItemById(itemId);
        var row = item is Movie or Episode ? catalog.Resolve(item.Path) : null;
        if (row is null) return [];
        return Candidates(null, [], row)
            .Select(c => c.Choice).ToArray();
    }

    internal Progress StartItem(Guid itemId)
    {
        var item = library.GetItemById(itemId);
        if (item is not (Movie or Episode) || catalog.Resolve(item.Path) is not { } row)
            return new("", "", 0, 0, false, "Choose one shared movie or episode.");

        var choices = Item(itemId).ToArray();
        if (choices.Length == 1) return Start(choices[0].Id);

        // A native client only confirms the playlist edit. Keep a visible action in
        // Transfers instead of silently picking a disk or losing the request.
        StartQueue();
        lock (_gate)
        {
            var id = NativeCatalog.Hash($"choose/{itemId:N}");
            var message = choices.Length > 1 ? "Choose a destination library."
                : "No destination available. Check the owner's save policy and your local libraries.";
            var job = new Progress(id, choices.FirstOrDefault()?.Title ?? item.Name, 0, row.SizeBytes,
                false, message, "NeedsLibrary", ItemId: itemId, SourceKey: row.CacheKey);
            _jobs.RemoveAll(j => j.Id == id && j.State == "NeedsLibrary");
            _jobs.Add(job);
            Persist();
            return job;
        }
    }

    internal bool Dismiss(string id)
    {
        StartQueue();
        lock (_gate)
        {
            if (_jobs.RemoveAll(j => j.Id == id && j.State is not ("Queued" or "Saving")) == 0) return false;
            Persist();
            return true;
        }
    }

    internal Progress Start(string id)
    {
        StartQueue();
        lock (_gate)
        {
            var existing = _jobs.FirstOrDefault(j => j.Id == id);
            if (existing?.State == "Saved")
            {
                if (File.Exists(existing.Destination)) return existing with { Message = "Already in your library." };
                _jobs.Remove(existing);
            }
            else if (existing is not null) return existing;
            var candidate = Candidates(id, []).FirstOrDefault();
            if (candidate is null) return new(id, "", 0, 0, false, "Item or library changed. Search again.");
            var c = candidate.Choice;
            existing = _jobs.FirstOrDefault(j => j.Destination == c.Destination && j.State is "Queued" or "Saving");
            if (existing is not null) return existing;
            _jobs.RemoveAll(j => j.State == "NeedsLibrary" && j.SourceKey == candidate.Row.CacheKey);
            var job = new Progress(c.Id, c.Title, 0, c.Bytes, false, "Queued", "Queued", c.Library, c.Destination, candidate.Root);
            _jobs.Add(job);
            Persist();
            Wake();
            return job;
        }
    }

    internal Progress Retry(string id)
    {
        StartQueue();
        lock (_gate)
        {
            var index = _jobs.FindIndex(j => j.Id == id);
            if (index < 0) return new(id, "", 0, 0, false, "Save not found.");
            var job = _jobs[index];
            if (job.State is not ("Failed" or "Cancelled")) return job;
            var duplicate = _jobs.FirstOrDefault(j => j.Destination == job.Destination && j.State is "Queued" or "Saving");
            if (duplicate is not null) return duplicate;
            _jobs.RemoveAt(index);
            job = job with { Bytes = 0, Running = false, State = "Queued", Message = "Queued" };
            _jobs.Add(job);
            Persist();
            Wake();
            return job;
        }
    }

    internal Progress Cancel(string id)
    {
        StartQueue();
        lock (_gate)
        {
            var index = _jobs.FindIndex(j => j.Id == id);
            if (index < 0) return new(id, "", 0, 0, false, "Save not found.");
            var job = _jobs[index];
            if (job.State == "Queued")
            {
                job = job with { State = "Cancelled", Message = "Save cancelled." };
                _jobs[index] = job;
                Persist();
            }
            else if (_activeId == id) _active?.Cancel();
            return job;
        }
    }

    private async Task ProcessQueueAsync()
    {
        while (true)
        {
            Progress job;
            CancellationTokenSource cancel;
            lock (_gate)
            {
                var index = _jobs.FindIndex(j => j.State == "Queued");
                if (index < 0 || lifetime.ApplicationStopping.IsCancellationRequested)
                {
                    _workerRunning = false;
                    return;
                }
                job = _jobs[index] with { State = "Saving", Running = true, Message = "Saving" };
                _jobs[index] = job;
                Persist();
                cancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
                _active = cancel;
                _activeId = job.Id;
            }
            await SaveAsync(job, cancel.Token).ConfigureAwait(false);
            lock (_gate)
            {
                cancel.Dispose();
                _active = null;
                _activeId = null;
            }
        }
    }

    private async Task SaveAsync(Progress job, CancellationToken token)
    {
        var result = "Save failed. Check free space, library permissions and peer availability.";
        var state = "Failed";
        var published = false;
        try
        {
            var candidate = Candidates(job.Id, []).FirstOrDefault()
                ?? throw new InvalidOperationException("Item or library changed. Search again.");
            var choice = candidate.Choice;
            var row = candidate.Row;
            var owned = new LocalOwnershipIndex([row.Item], q => library.GetItemList(q),
                store.ListImportedPaths(), path => library.FindByPath(path, false), catalog.Owns);
            if (owned.Find(row.Item) is not null || File.Exists(choice.Destination))
                throw new InvalidOperationException("Already in your library.");
            // Check before contacting the peer. The final atomic move remains
            // the authority if another writer consumes space while we transfer.
            if (new DriveInfo(candidate.Root).AvailableFreeSpace < choice.Bytes)
                throw new InvalidOperationException($"Not enough space in {choice.Library} for this original.");
            CleanupPartial(job);
            var cached = await store.GetRecordAsync(row.CacheKey).ConfigureAwait(false);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(3));
            await using var local = cached is { State: CacheEntryState.Complete, VerifiedAt: not null, FinalPath: { } path }
                && File.Exists(path) && new FileInfo(path).Length == choice.Bytes ? File.OpenRead(path) : null;
            await using var remote = local is null ? new SaveRangeStream(streams, candidate.Peer, row.Item, choice.Bytes) : null;
            var lastPersist = DateTime.UtcNow;
            long previous = 0;
            await PublishAsync((Stream?)local ?? remote!, candidate.Root, choice.Destination, choice.Bytes,
                row.Item.Sha256 ?? (local is null ? null : cached?.Sha256), bytes =>
                {
                    timeout.CancelAfter(TimeSpan.FromMinutes(3));
                    if (local is null) StreamCoordinator.RecordRelayBytes(bytes - previous);
                    previous = bytes;
                    lock (_gate)
                    {
                        var index = _jobs.FindIndex(j => j.Id == job.Id);
                        _jobs[index] = _jobs[index] with { Bytes = bytes };
                        if (DateTime.UtcNow - lastPersist >= TimeSpan.FromSeconds(1))
                        {
                            Persist();
                            lastPersist = DateTime.UtcNow;
                        }
                    }
                }, timeout.Token, job.Id).ConfigureAwait(false);
            published = true;
            state = "Saved";
            result = $"Saved to {choice.Library}.";
            try
            {
                monitor.ReportFileSystemChanged(choice.Destination);
                // The monitor cannot discover a new show under an unindexed empty root.
                // Ask Jellyfin to scan when no existing series or movie folder can receive the event.
                var top = Path.GetRelativePath(candidate.Root, choice.Destination).Split(Path.DirectorySeparatorChar)[0];
                if (library.FindByPath(Path.Combine(candidate.Root, top), true) is null)
                    library.QueueLibraryScan();
            }
            catch (Exception ex) { logger.LogWarning(ex, "Could not notify library monitor for {Path}", choice.Destination); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            result = lifetime.ApplicationStopping.IsCancellationRequested ? "Save interrupted. Retry to start again." : "Save cancelled.";
            state = lifetime.ApplicationStopping.IsCancellationRequested ? "Failed" : "Cancelled";
        }
        catch (Exception ex)
        {
            if (ex is InvalidOperationException) result = ex.Message;
            if (ex is InvalidDataException or EndOfStreamException) result = "Incomplete or inconsistent original. Sync the server and retry.";
            if (ex is OperationCanceledException or HttpRequestException) result = "The peer stopped responding. Retry when it is available.";
            if (published) { state = "Saved"; result = $"Saved to {job.Library}."; }
            logger.LogWarning(ex, "Manual library save failed for {Id}", job.Id);
        }
        finally
        {
            lock (_gate)
            {
                var index = _jobs.FindIndex(j => j.Id == job.Id);
                _jobs[index] = _jobs[index] with { Running = false, State = state, Message = result };
                Persist();
            }
        }
    }

    // Stage on the destination volume so even a large cross-device save never exposes a partial video.
    internal static Task PublishAsync(Stream input, string root, string destination, long size,
        string? expectedHash, Action<long> progress, CancellationToken token)
        => PublishAsync(input, root, destination, size, expectedHash, progress, token, null);

    private static async Task PublishAsync(Stream input, string root, string destination, long size,
        string? expectedHash, Action<long> progress, CancellationToken token, string? jobId)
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

        var temp = Path.Combine(directory.FullName, $".mesh-{jobId ?? Guid.NewGuid().ToString("N")}.part");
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
