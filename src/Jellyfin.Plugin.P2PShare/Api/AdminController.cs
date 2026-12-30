using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.P2PShare.Cache;
using Jellyfin.Plugin.P2PShare.Configuration;
using Jellyfin.Plugin.P2PShare.Import;
using Jellyfin.Plugin.P2PShare.Manifest;
using Jellyfin.Plugin.P2PShare.Peers;
using Jellyfin.Plugin.P2PShare.Native;
using Jellyfin.Plugin.P2PShare.Storage;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.P2PShare.Api;

/// <summary>
/// Administrative endpoints for status, diagnostics, manual sync and cache management.
/// </summary>
/// <remarks>
/// These are local administrative routes, not peer-facing, so they require elevation
/// (design-decisions §3.5: admin is a role claim; <c>Policies.RequiresElevation</c> is the policy that
/// checks it).
/// </remarks>
[ApiController]
[Authorize(Policy = Policies.RequiresElevation)]
[Route("P2PShare")]
public class AdminController : ControllerBase
{
    private readonly NativeLibraries _libraries;
    private readonly ManifestService _manifestService;
    private readonly ManifestCache _manifestCache;
    private readonly CacheStore _cacheStore;
    private readonly ImportService _importService;
    private readonly ImportPlanner _importPlanner;
    private readonly StateStore _stateStore;
    private readonly ILogger<AdminController> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="AdminController"/> class.
    /// </summary>
    /// <param name="manifestService">Manifest sync.</param>
    /// <param name="manifestCache">Manifest storage.</param>
    /// <param name="cacheStore">Cache store.</param>
    /// <param name="importService">Import service.</param>
    /// <param name="importPlanner">Import naming planner.</param>
    /// <param name="stateStore">State database.</param>
    /// <param name="logger">Logger.</param>
    public AdminController(
        NativeLibraries libraries,
        ManifestService manifestService,
        ManifestCache manifestCache,
        CacheStore cacheStore,
        ImportService importService,
        ImportPlanner importPlanner,
        StateStore stateStore,
        ILogger<AdminController> logger)
    {
        _libraries = libraries;
        _manifestService = manifestService;
        _manifestCache = manifestCache;
        _cacheStore = cacheStore;
        _importService = importService;
        _importPlanner = importPlanner;
        _stateStore = stateStore;
        _logger = logger;
    }

    /// <summary>
    /// Gets upstream fetch counters, for diagnosing request efficiency.
    /// </summary>
    /// <returns>Fetch call count and total bytes pulled from peers.</returns>
    [HttpGet("Diagnostics/Fetches")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<object> GetFetchStats()
    {
        var (calls, bytes) = StreamCoordinator.FetchStats;
        return Ok(new
        {
            FetchCalls = calls,
            BytesFetched = bytes,
            ReadAheadFailures = StreamCoordinator.ReadAheadFailures
        });
    }

    /// <summary>Count locally indexed shared videos and their primary images.</summary>
    [HttpGet("Coverage")]
    public IActionResult Coverage() => Ok(_libraries.Coverage());

    /// <summary>
    /// Gets a compact status summary for the configuration page.
    /// </summary>
    /// <returns>Cache usage and peer counts.</returns>
    [HttpGet("Status")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<StatusResponse> GetStatus()
    {
        var configuration = Plugin.Instance?.Configuration ?? new PluginConfiguration();

        var used = _cacheStore.GetCurrentSizeBytes(configuration);
        var cachedItems = CountCacheEntries();

        return new StatusResponse
        {
            CacheUsedBytes = used,
            CacheLimitBytes = configuration.CacheLimitBytes,
            CachedItemCount = cachedItems,
            PeerCount = configuration.Peers.Count(p => p.Enabled),
            SharingEnabled = PeerAccessValidator.IsSharingEnabled(configuration),
            ImportPaths = configuration.ImportPaths ?? new List<ImportPathEntry>(),
            ImportDryRun = configuration.ImportDryRun
        };
    }

    /// <summary>
    /// Pulls manifests from every configured peer immediately.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A per-peer outcome summary.</returns>
    [HttpPost("Sync")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<SyncResponse>> Sync(CancellationToken cancellationToken)
    {
        var configuration = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var peers = PeerAccessValidator.GetEnabledPeers(configuration);
        var results = new List<PeerSyncResult>();

        foreach (var peer in peers)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var name = string.IsNullOrWhiteSpace(peer.Name) ? peer.BaseUrl : peer.Name;
            var id = peer.ResolvePeerId();
            try
            {
                var ok = await _manifestService.SyncPeerAsync(peer, cancellationToken).ConfigureAwait(false);
                id = peer.ResolvePeerId();
                var count = _manifestCache.CurrentCount(id);

                results.Add(new PeerSyncResult
                {
                    Name = name,
                    ServerId = id,
                    Success = ok,
                    ItemCount = count,
                    Message = ok ? "Synced." : "Unreachable, or the credentials were rejected."
                });
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // One bad peer must not abort the whole sync (design-decisions §10).
                _logger.LogWarning(ex, "Manual sync failed for peer {Peer}", name);
                await _manifestCache.MarkUnreachableAsync(id, ex.Message).ConfigureAwait(false);
                results.Add(new PeerSyncResult
                {
                    Name = name,
                    ServerId = id,
                    Success = false,
                    ItemCount = _manifestCache.CurrentCount(id),

                    // A classified message, never ex.Message: raw exception text from the HTTP
                    // stack carries absolute filesystem paths, internal hostnames and ports into
                    // an API response. The detail stays in the log for the operator.
                    Message = "Sync failed. See the server log for details."
                });
            }
        }

        var message = await _libraries.SyncAsync(configuration, cancellationToken).ConfigureAwait(false);
        return new SyncResponse { Peers = results, Libraries = message };
    }

    /// <summary>
    /// Gets per-peer sync state.
    /// </summary>
    /// <returns>One row per configured peer.</returns>
    [HttpGet("Peers/Status")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<IReadOnlyList<PeerStatusResponse>> GetPeerStatus()
    {
        var configuration = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var rows = new List<PeerStatusResponse>();

        foreach (var peer in configuration.Peers)
        {
            var id = peer.ResolvePeerId();
            var summary = _manifestCache.GetPeerSummary(id);

            rows.Add(new PeerStatusResponse
            {
                Name = string.IsNullOrWhiteSpace(peer.Name) ? peer.BaseUrl : peer.Name,
                ServerId = id,
                Enabled = peer.Enabled,
                HasToken = !string.IsNullOrEmpty(peer.AccessToken),
                ItemCount = _manifestCache.CurrentCount(id),
                LastItemSeenUtc = summary.LastItemSeenUtc,
                LastSyncUtc = summary.LastSyncUtc
            });
        }

        return Ok(rows);
    }

    /// <summary>
    /// Shows where each completed download <em>would</em> be imported.
    /// </summary>
    /// <returns>The planned import paths, flagged as actionable or blocked.</returns>
    /// <remarks>
    /// design-decisions §5.3 asks for a dry-run/diagnostic view showing generated paths before
    /// committing. This is that view: it touches no files.
    /// </remarks>
    [HttpGet("Import/Plan")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<IReadOnlyList<ImportPlanResponse>> GetImportPlan()
    {
        var configuration = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var rows = new List<ImportPlanResponse>();

        foreach (var record in GetCompleteEntries())
        {
            var stored = _manifestCache.GetItem(record.CacheKey);
            if (stored is null)
            {
                rows.Add(new ImportPlanResponse
                {
                    CacheKey = record.CacheKey,
                    Name = "(unknown — peer no longer advertises this item)",
                    BlockingReason = "No manifest entry."
                });

                continue;
            }

            var source = ResolveCompleteFile(record);
            if (source is null)
            {
                rows.Add(new ImportPlanResponse
                {
                    CacheKey = record.CacheKey,
                    Name = stored.Name,
                    BlockingReason = "The cached file is missing from disk."
                });

                continue;
            }

            // The planner resolves the destination from the item's own media kind, so a dry run
            // reports exactly where that type's files are configured to go.
            var plan = _importPlanner.Plan(stored.Item, record.CacheKey, source, configuration);

            rows.Add(new ImportPlanResponse
            {
                CacheKey = record.CacheKey,
                Name = stored.Name,
                SourcePath = source,
                DestinationPath = plan.DestinationPath,
                IsActionable = plan.IsActionable,
                AlreadyImported = record.Imported,
                BlockingReason = plan.BlockingReason
            });
        }

        return Ok(rows);
    }

    /// <summary>
    /// Runs the import process immediately.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>How many items were imported.</returns>
    [HttpPost("Import/Run")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<ImportRunResponse>> RunImport(CancellationToken cancellationToken)
    {
        var configuration = Plugin.Instance?.Configuration ?? new PluginConfiguration();

        if (!configuration.HasAnyImportPath)
        {
            return BadRequest("No import folder is configured for any media type.");
        }

        var imported = await _importService.SweepAsync(configuration, cancellationToken).ConfigureAwait(false);

        return new ImportRunResponse
        {
            ImportedCount = imported,
            DryRun = configuration.ImportDryRun,
            Message = configuration.ImportDryRun
                ? "Dry run is on, so nothing was written. The plan endpoint shows what would happen."
                : string.Create(CultureInfo.InvariantCulture, $"Imported {imported} item(s).")
        };
    }

    private int CountCacheEntries()
    {
        using var connection = _stateStore.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM cache_entry";
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private List<CacheEntryRecord> GetCompleteEntries()
    {
        var results = new List<CacheEntryRecord>();

        using var connection = _stateStore.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT cache_key, state, part_path, final_path, bytes_present, total_bytes,
                   verified_at, last_played_at, pinned, imported, sha256
            FROM cache_entry
            WHERE state = 'Complete'
            ORDER BY last_played_at DESC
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

        return results;
    }

    private static string? ResolveCompleteFile(CacheEntryRecord record)
    {
        if (record.FinalPath is { Length: > 0 } final && System.IO.File.Exists(final))
        {
            return final;
        }

        return record.PartPath is { Length: > 0 } part && System.IO.File.Exists(part) ? part : null;
    }
}

/// <summary>Status summary for the configuration page.</summary>
public class StatusResponse
{
    /// <summary>Gets or sets bytes currently used by the cache.</summary>
    public long CacheUsedBytes { get; set; }

    /// <summary>Gets or sets the configured cache ceiling.</summary>
    public long CacheLimitBytes { get; set; }

    /// <summary>Gets or sets how many items are cached.</summary>
    public int CachedItemCount { get; set; }

    /// <summary>Gets or sets how many peers are enabled.</summary>
    public int PeerCount { get; set; }

    /// <summary>Gets or sets a value indicating whether sharing is enabled.</summary>
    public bool SharingEnabled { get; set; }

    /// <summary>Gets or sets the import folder.</summary>
    /// <summary>Gets or sets the configured import folder per media kind.</summary>
    public List<ImportPathEntry> ImportPaths { get; set; } = new();

    /// <summary>Gets or sets a value indicating whether imports are dry-run only.</summary>
    public bool ImportDryRun { get; set; }
}

/// <summary>Result of a manual sync.</summary>
public class SyncResponse
{
    /// <summary>Gets or sets the per-peer outcomes.</summary>
    public List<PeerSyncResult> Peers { get; set; } = new();

    /// <summary>Gets or sets the native library refresh result.</summary>
    public string? Libraries { get; set; }
}

/// <summary>Outcome for a single peer.</summary>
public class PeerSyncResult
{
    /// <summary>Gets or sets the peer's display name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the peer server id.</summary>
    public string ServerId { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether the sync succeeded.</summary>
    public bool Success { get; set; }

    /// <summary>Gets or sets how many items are known from this peer.</summary>
    public int ItemCount { get; set; }

    /// <summary>Gets or sets a human-readable outcome.</summary>
    public string Message { get; set; } = string.Empty;
}

/// <summary>Sync state for one peer.</summary>
public class PeerStatusResponse
{
    /// <summary>Gets or sets the display name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the peer server id.</summary>
    public string ServerId { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether the peer is enabled.</summary>
    public bool Enabled { get; set; }

    /// <summary>Gets or sets a value indicating whether a token is cached.</summary>
    public bool HasToken { get; set; }

    /// <summary>Gets or sets how many items are known from this peer.</summary>
    public int ItemCount { get; set; }

    /// <summary>Gets or sets when an item was last seen from this peer.</summary>
    public DateTime? LastItemSeenUtc { get; set; }

    /// <summary>Gets or sets the time of the last successful sync.</summary>
    public DateTime? LastSyncUtc { get; set; }
}

/// <summary>A planned import destination.</summary>
public class ImportPlanResponse
{
    /// <summary>Gets or sets the cache key.</summary>
    public string CacheKey { get; set; } = string.Empty;

    /// <summary>Gets or sets the item name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the cached source file.</summary>
    public string? SourcePath { get; set; }

    /// <summary>Gets or sets the planned destination.</summary>
    public string? DestinationPath { get; set; }

    /// <summary>Gets or sets a value indicating whether the plan can proceed.</summary>
    public bool IsActionable { get; set; }

    /// <summary>Gets or sets a value indicating whether the item is already imported.</summary>
    public bool AlreadyImported { get; set; }

    /// <summary>Gets or sets why the plan cannot proceed.</summary>
    public string? BlockingReason { get; set; }
}

/// <summary>Result of a manual import run.</summary>
public class ImportRunResponse
{
    /// <summary>Gets or sets how many items were imported.</summary>
    public int ImportedCount { get; set; }

    /// <summary>Gets or sets a value indicating whether this was a dry run.</summary>
    public bool DryRun { get; set; }

    /// <summary>Gets or sets a human-readable summary.</summary>
    public string Message { get; set; } = string.Empty;
}
