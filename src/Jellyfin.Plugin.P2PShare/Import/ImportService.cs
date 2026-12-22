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
/// HANDOFF §6.3: a Jellyfin library <em>is</em> a set of folders on disk, so "watch it and it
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

        if (string.IsNullOrWhiteSpace(configuration.ImportPath))
        {
            _logger.LogInformation("No import path configured; skipping the import sweep");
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

        // Guard 1: complete and verified (HANDOFF §6.3).
        if (record.State != CacheEntryState.Complete)
        {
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
            p => string.Equals(ResolvePeerId(p), stored.PeerServerId, StringComparison.Ordinal));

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

        var plan = _planner.Plan(stored.Item, cacheKey, source, configuration.ImportPath);
        if (!plan.IsActionable)
        {
            _logger.LogWarning("Cannot import {Name}: {Reason}", stored.Name, plan.BlockingReason);
            await RecordPlanAsync(cacheKey, plan.DestinationPath, stored.PeerServerId, "blocked", plan.BlockingReason)
                .ConfigureAwait(false);
            return false;
        }

        // Dry run: record what would happen and stop. HANDOFF §6.3 asks for a diagnostic view
        // showing generated paths before committing.
        if (configuration.ImportDryRun)
        {
            _logger.LogInformation("[dry-run] Would import {Name} to {Path}", stored.Name, plan.DestinationPath);
            await RecordPlanAsync(cacheKey, plan.DestinationPath, stored.PeerServerId, "dry-run", null)
                .ConfigureAwait(false);
            return false;
        }

        Directory.CreateDirectory(plan.DestinationFolder);

        if (File.Exists(plan.DestinationPath))
        {
            // Already there: mark imported so we stop retrying it forever.
            await MarkImportedAsync(cacheKey).ConfigureAwait(false);
            return false;
        }

        // Try the link, and fall back to a copy if it genuinely fails.
        //
        // The result MUST be checked. Calling TryCreate and ignoring its return value meant a
        // failed link still logged success, marked the row imported, and left no file at all —
        // the item then vanished from every retry because "imported" is permanent. Preferring the
        // real attempt over a separate probe also removes a race: the probe creates and deletes a
        // file, and the link can still fail afterwards.
        var linked = HardLink.TryCreate(plan.DestinationPath, source);

        if (linked && File.Exists(plan.DestinationPath))
        {
            _logger.LogInformation("Hardlinked {Name} into {Path}", stored.Name, plan.DestinationPath);
        }
        else
        {
            // Cross-device, or the link was refused. Copy instead, and keep the cache file: an
            // in-flight stream may still hold that path (HANDOFF §6.3), and the cache is what
            // makes the item playable if the peer disappears.
            _logger.LogInformation(
                "Could not hardlink {Name} (target may be on another filesystem); copying to {Path}",
                stored.Name,
                plan.DestinationPath);

            await CopyFileAsync(source, plan.DestinationPath, cancellationToken).ConfigureAwait(false);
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
    /// HANDOFF §6.3: notify, don't rescan. A full scan per import is heavy;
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
        var temp = destination + ".p2pshare-partial";

        await using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, true))
        await using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024, true))
        {
            await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
        }

        // Atomic publish so a scan never sees a half-written file.
        File.Move(temp, destination, overwrite: true);
    }

    private static string ResolvePeerId(PeerConfig peer)
        => string.IsNullOrWhiteSpace(peer.ServerId) ? peer.BaseUrl : peer.ServerId;
}
