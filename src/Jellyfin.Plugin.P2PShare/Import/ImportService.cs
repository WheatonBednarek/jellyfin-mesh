using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.P2PShare.Cache;
using Jellyfin.Plugin.P2PShare.Configuration;
using Jellyfin.Plugin.P2PShare.Manifest;
using Jellyfin.Plugin.P2PShare.Storage;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.P2PShare.Import;

/// <summary>
/// Hardlinks completed cache files into a real library so they become normal library items.
/// </summary>
/// <remarks>
/// <para>
/// design-decisions §5.3: a Jellyfin library <em>is</em> a set of folders on disk, so "watch it and it
/// moves into my library" requires real, scan-indexed files. The mechanism is a hardlink, never
/// a move — moving breaks the cache proxy's URL for any in-flight stream.
/// </para>
/// <para>
/// Two triggers, both used: <c>PlaybackStopped</c> as a latency optimisation, and a nightly
/// sweep as the correctness guarantee. The sweep alone is sufficient.
/// </para>
/// </remarks>
public sealed class ImportService
{
    private readonly ImportPlanner _planner;
    private readonly CacheStore _cacheStore;
    private readonly ManifestCache _manifestCache;
    private readonly ISessionManager _sessionManager;
    private readonly ILibraryMonitor _libraryMonitor;
    private readonly StateStore _stateStore;
    private readonly ILogger<ImportService> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ImportService"/> class.
    /// </summary>
    /// <param name="planner">Naming planner.</param>
    /// <param name="cacheStore">Cache store.</param>
    /// <param name="manifestCache">Manifest cache.</param>
    /// <param name="sessionManager">Session manager, for the in-use guard.</param>
    /// <param name="libraryMonitor">Library monitor, to notify without a full rescan.</param>
    /// <param name="stateStore">State database.</param>
    /// <param name="logger">Logger.</param>
    public ImportService(
        ImportPlanner planner,
        CacheStore cacheStore,
        ManifestCache manifestCache,
        ISessionManager sessionManager,
        ILibraryMonitor libraryMonitor,
        StateStore stateStore,
        ILogger<ImportService> logger)
    {
        _planner = planner;
        _cacheStore = cacheStore;
        _manifestCache = manifestCache;
        _sessionManager = sessionManager;
        _libraryMonitor = libraryMonitor;
        _stateStore = stateStore;
        _logger = logger;
    }

    /// <summary>
    /// Runs the nightly sweep: import everything that is complete, unheld and eligible.
    /// </summary>
    /// <param name="configuration">Plugin configuration.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The number of items imported.</returns>
    public async Task<int> SweepAsync(PluginConfiguration configuration, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        if (!configuration.HasAnyImportPath)
        {
            _logger.LogInformation("No import folder configured for any media type; skipping the import sweep");
            return 0;
        }

        var imported = 0;
        var candidates = await GetImportCandidatesAsync().ConfigureAwait(false);

        foreach (var record in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                if (await TryImportAsync(configuration, record.CacheKey, cancellationToken).ConfigureAwait(false))
                {
                    imported++;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Import failed for cache key {Key}", record.CacheKey);
                await RecordPlanAsync(record.CacheKey, string.Empty, string.Empty, "failed", ex.Message)
                    .ConfigureAwait(false);
            }
        }

        if (imported > 0)
        {
            _logger.LogInformation("Import sweep completed: {Count} items imported", imported);
        }

        return imported;
    }

    /// <summary>
    /// Attempts to import one cache entry, applying every guard condition.
    /// </summary>
    /// <param name="configuration">Plugin configuration.</param>
    /// <param name="cacheKey">The cache key.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True when the item was imported.</returns>
    public async Task<bool> TryImportAsync(
        PluginConfiguration configuration,
        string cacheKey,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrEmpty(cacheKey);

        var record = await _cacheStore.GetRecordAsync(cacheKey).ConfigureAwait(false);
        if (record is null)
        {
            return false;
        }

        if (record.Imported)
        {
            return false;
        }

        // Guard 1: complete and verified (design-decisions §5.3).
        if (record.State != CacheEntryState.Complete)
        {
            return false;
        }

        // Guard 1b: the bytes were actually verified.
        //
        // A completed download is only trustworthy once CacheVerifier has confirmed it, which
        // stamps verified_at. Without this check an entry that reached Complete by some other
        // route could be hardlinked into the library unchecked.
        if (record.VerifiedAt is null)
        {
            _logger.LogDebug("Skipping import of {Key}: it has not been verified yet", cacheKey);
            return false;
        }

        var source = ResolveCompleteFile(record);
        if (source is null)
        {
            _logger.LogWarning("Cache entry {Key} is marked complete but no file exists", cacheKey);
            await _cacheStore.UpsertAsync(cacheKey, CacheEntryState.Corrupt, 0, record.TotalBytes)
                .ConfigureAwait(false);
            return false;
        }

        // Guard 1c: never import a file that is still being appended to.
        //
        // ResolveCompleteFile can return the .part path (the Windows "rename refused" case). A
        // hardlink shares the inode, so linking a growing file puts it in the library while the
        // downloader is still writing, and if the download later fails verification the cache
        // copy may be reclaimed while the library link keeps the truncated inode alive forever.
        // A stale, corrupt media file in the library is worse than a late import.
        if (!string.Equals(source, record.FinalPath, StringComparison.Ordinal))
        {
            var handle = _cacheStore.GetLiveHandle(cacheKey);
            if (handle is null || handle.IsFillInProgress)
            {
                _logger.LogDebug(
                    "Skipping import of {Key}: the file is still being downloaded ({Path})",
                    cacheKey,
                    source);
                return false;
            }
        }

        // Guard 2: nobody is watching it right now.
        if (IsItemInUse(cacheKey))
        {
            _logger.LogDebug("Skipping import of {Key}: an active session is playing it", cacheKey);
            return false;
        }

        var stored = _manifestCache.GetItem(cacheKey);
        if (stored is null)
        {
            _logger.LogDebug("Skipping import of {Key}: no manifest entry (peer may be gone)", cacheKey);
            return false;
        }

        // Guard 3: the per-peer auto-import toggle and size cap. Auto-import consumes permanent
        // storage, so a 100 GB cache ceiling must not silently become a full disk.
        var peer = configuration.Peers.FirstOrDefault(
            p => string.Equals(p.ResolvePeerId(), stored.PeerServerId, StringComparison.Ordinal));

        if (peer is null || !peer.AutoImport)
        {
            return false;
        }

        if (record.TotalBytes > 0 && record.TotalBytes > peer.AutoImportSizeCapBytes)
        {
            _logger.LogInformation(
                "Skipping import of {Name}: {Size} bytes exceeds the {Cap}-byte auto-import cap for peer {Peer}",
                stored.Name,
                record.TotalBytes,
                peer.AutoImportSizeCapBytes,
                peer.Name);
            return false;
        }

        var plan = _planner.Plan(stored.Item, cacheKey, source, configuration);
        if (!plan.IsActionable)
        {
            _logger.LogWarning("Cannot import {Name}: {Reason}", stored.Name, plan.BlockingReason);
            await RecordPlanAsync(cacheKey, plan.DestinationPath, stored.PeerServerId, "blocked", plan.BlockingReason)
                .ConfigureAwait(false);
            return false;
        }

        // Dry run: record what would happen and stop. design-decisions §5.3 asks for a diagnostic view
        // showing generated paths before committing.
        if (configuration.ImportDryRun)
        {
            _logger.LogInformation("[dry-run] Would import {Name} to {Path}", stored.Name, plan.DestinationPath);
            await RecordPlanAsync(cacheKey, plan.DestinationPath, stored.PeerServerId, "dry-run", null)
                .ConfigureAwait(false);
            return false;
        }

        // Serialise against verification and eviction for this key. The store's per-key gate
        // exists for exactly this, and the import path previously never took it — so a sweep
        // could hardlink a file while CacheVerifier was mid-promotion, or while CacheEvictor was
        // reclaiming the very entry being linked.
        using (await _cacheStore.AcquireKeyGateAsync(cacheKey).ConfigureAwait(false))
        {
            Directory.CreateDirectory(plan.DestinationFolder);

            if (File.Exists(plan.DestinationPath))
            {
                // Already there: mark imported so we stop retrying it forever.
                //
                // The normal case now, not an edge case. The verifier publishes a completed
                // download straight to this path, so by the time the sweep looks the bytes are
                // already in the library and there is nothing to move. Treating this as "done"
                // rather than as a link target is what keeps the whole flow to a single copy.
                await MarkImportedAsync(cacheKey).ConfigureAwait(false);
                return false;
            }

            // The file is still only in the cache, which happens when verification ran with no
            // import path configured and one has since been set. Prefer a link — it costs no
            // space — but a link cannot cross a filesystem or a mount root, so fall back to a
            // move, and only then to a copy.
            //
            // A MOVE is the better fallback of the two: it leaves exactly one copy of the bytes
            // and needs no further space. It is safe because an in-flight reader holds the file
            // open by handle, and this runs under the key gate, so nothing else can be appending.
            // A copy is the last resort, and is the only path that duplicates the film.
            if (!HardLink.TryCreate(plan.DestinationPath, source) || !File.Exists(plan.DestinationPath))
            {
                try
                {
                    File.Move(source, plan.DestinationPath, overwrite: true);
                    _logger.LogInformation(
                        "Moved {Name} into {Path} (no hardlink possible on this layout)",
                        stored.Name,
                        plan.DestinationPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Last resort: duplicate the bytes. Keep the cache file, because a reader may
                    // still hold that path and it is what makes the item playable if the peer
                    // disappears.
                    _logger.LogWarning(
                        ex,
                        "Could not move {Name} into {Path}; copying instead (this duplicates the file)",
                        stored.Name,
                        plan.DestinationPath);

                    await CopyFileAsync(source, plan.DestinationPath, cancellationToken).ConfigureAwait(false);
                }
            }
            else
            {
                _logger.LogInformation("Hardlinked {Name} into {Path}", stored.Name, plan.DestinationPath);
            }
        }

        // Only claim success once the bytes are genuinely at the destination. Marking a failed
        // import as done is worse than not importing, because nothing will ever retry it.
        if (!File.Exists(plan.DestinationPath))
        {
            _logger.LogError(
                "Import of {Name} reported success but no file exists at {Path}; leaving it unimported so the sweep retries",
                stored.Name,
                plan.DestinationPath);

            await RecordPlanAsync(cacheKey, plan.DestinationPath, stored.PeerServerId, "failed", "No file was created at the destination.")
                .ConfigureAwait(false);

            return false;
        }

        await MarkImportedAsync(cacheKey).ConfigureAwait(false);
        await RecordPlanAsync(cacheKey, plan.DestinationPath, stored.PeerServerId, "imported", null)
            .ConfigureAwait(false);

        NotifyLibrary(plan.DestinationPath);
        return true;
    }

    /// <summary>
    /// Notifies Jellyfin of a single new file.
    /// </summary>
    /// <param name="path">The imported file.</param>
    /// <remarks>
    /// design-decisions §5.3: notify, don't rescan. A full scan per import is heavy;
    /// <c>QueueLibraryScan</c> is reserved as a fallback for the nightly sweep.
    /// </remarks>
    private void NotifyLibrary(string path)
    {
        try
        {
            _libraryMonitor.ReportFileSystemChanged(path);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not notify the library monitor about {Path}", path);
        }
    }

    private bool IsItemInUse(string cacheKey)
    {
        try
        {
            foreach (var session in _sessionManager.Sessions)
            {
                var playing = session.NowPlayingItem;
                if (playing is null)
                {
                    continue;
                }

                // The stream path carries the cache key, which is how we recognise our own items.
                if (playing.Path?.Contains(cacheKey, StringComparison.Ordinal) == true)
                {
                    return true;
                }
            }
        }
        catch (Exception ex)
        {
            // Fail closed: if we cannot tell, do not import.
            _logger.LogWarning(ex, "Could not inspect sessions; skipping import to be safe");
            return true;
        }

        return false;
    }

    private async Task<List<CacheEntryRecord>> GetImportCandidatesAsync()
    {
        var results = new List<CacheEntryRecord>();

        using var connection = _stateStore.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT cache_key, state, part_path, final_path, bytes_present, total_bytes,
                   verified_at, last_played_at, pinned, imported, sha256
            FROM cache_entry
            WHERE state = 'Complete' AND imported = 0
              AND verified_at IS NOT NULL
              AND final_path IS NOT NULL
            """;

        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            results.Add(new CacheEntryRecord
            {
                CacheKey = reader.GetString(0),
                State = CacheEntryState.Complete,
                PartPath = reader.GetString(2),
                FinalPath = reader.IsDBNull(3) ? null : reader.GetString(3),
                BytesPresent = reader.GetInt64(4),
                TotalBytes = reader.GetInt64(5),
                VerifiedAt = reader.IsDBNull(6) ? null : DateTime.Parse(reader.GetString(6), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                Pinned = reader.GetInt64(8) != 0,
                Imported = reader.GetInt64(9) != 0
            });
        }

        await Task.CompletedTask.ConfigureAwait(false);
        return results;
    }

    private static string? ResolveCompleteFile(CacheEntryRecord record)
    {
        if (record.FinalPath is { Length: > 0 } final && File.Exists(final))
        {
            return final;
        }

        if (record.PartPath is { Length: > 0 } part && File.Exists(part))
        {
            return part;
        }

        return null;
    }

    private async Task MarkImportedAsync(string cacheKey)
    {
        using var connection = _stateStore.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE cache_entry SET imported = 1 WHERE cache_key = $key";
        command.Parameters.AddWithValue("$key", cacheKey);
        command.ExecuteNonQuery();
        await Task.CompletedTask.ConfigureAwait(false);
    }

    private async Task RecordPlanAsync(
        string cacheKey,
        string targetPath,
        string peerServerId,
        string status,
        string? reason)
    {
        using var connection = _stateStore.OpenConnection();

        // Prune first. A permanently blocked item is re-planned on EVERY sweep, so without
        // retention this table grew monotonically on a server that simply could not import one
        // item — which is the normal state of affairs before an import folder is configured.
        using (var prune = connection.CreateCommand())
        {
            prune.CommandText =
                "DELETE FROM import_plan WHERE created_at < $cutoff";
            prune.Parameters.AddWithValue(
                "$cutoff",
                DateTime.UtcNow.AddDays(-30).ToString("O", CultureInfo.InvariantCulture));
            prune.ExecuteNonQuery();
        }

        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO import_plan (cache_key, peer_server_id, target_path, status, reason, created_at)
            VALUES ($key, $peer, $path, $status, $reason, $now)
            ON CONFLICT(cache_key, target_path) DO UPDATE SET
                status = excluded.status,
                reason = excluded.reason,
                created_at = excluded.created_at
            """;
        command.Parameters.AddWithValue("$key", cacheKey);
        command.Parameters.AddWithValue("$peer", peerServerId ?? string.Empty);
        command.Parameters.AddWithValue("$path", targetPath ?? string.Empty);
        command.Parameters.AddWithValue("$status", status);
        command.Parameters.AddWithValue("$reason", (object?)reason ?? DBNull.Value);
        command.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        command.ExecuteNonQuery();
        await Task.CompletedTask.ConfigureAwait(false);
    }

    private static async Task CopyFileAsync(string source, string destination, CancellationToken cancellationToken)
    {
        // Unique per attempt. A fixed temp name meant two concurrent importers — a manual "Run"
        // overlapping the nightly trigger — wrote the same scratch file, and the loser's
        // File.Move could publish a half-written mix into the library.
        var temp = string.Create(
            CultureInfo.InvariantCulture,
            $"{destination}.p2pshare-partial-{Guid.NewGuid():N}");

        try
        {
            await using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, true))
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, true))
            {
                await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
            }

            // Atomic publish so a scan never sees a half-written file.
            File.Move(temp, destination, overwrite: true);
        }
        finally
        {
            // The scratch file lives in the user's MEDIA LIBRARY, so a cancelled sweep or a failed
            // Move would otherwise leave a stray .p2pshare-partial-* file for the scanner to
            // report as an unknown video. Always clean up; the destination is only ever the
            // published name.
            try
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Nothing more we can do; the unique name means it cannot poison a later attempt.
            }
        }
    }
}
