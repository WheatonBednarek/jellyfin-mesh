# §4 Constraint Re-verification — Jellyfin v12.4

**Date:** 2026-12-21
**Source:** `jellyfin/jellyfin` tag `v12.4` (tarball), matching NuGet `Jellyfin.Controller 12.4.0`.
**Why:** HANDOFF §13 requires re-verifying §4 on any Jellyfin upgrade. The handoff pinned
commit `248e0dbf` (10.10-era); the project now targets **12.4.0 / net10.0**, a two-major-version jump.

## Result: every load-bearing §4 claim holds unchanged

| § | Claim | Status at v12.4 | Evidence |
|---|---|---|---|
| 4.1 | `SupportsDirectPlay/Transcoding/DirectStream/Probing` default `true` | **Confirmed** | `MediaBrowser.Model/Dto/MediaSourceInfo.cs:22-25` |
| 4.1 | DirectStream disabled server-wide | **Confirmed** | `Jellyfin.Api/Helpers/MediaInfoHelper.cs:264` → `options.EnableDirectStream = false;` |
| 4.2 | `ProgressiveFileStream` refuses to seek | **Confirmed** | `CanSeek => false` (:55), `Length`/`Position`/`Seek` throw `NotSupportedException` (:61-67) |
| 4.3 | ffmpeg gets the raw URL as `-i` | **Confirmed** | `MediaBrowser.Controller/MediaEncoding/EncodingHelper.cs:1251` `GetInputArgument` |
| 4.4 | Plugin controllers auto-registered as MVC parts | **Confirmed** | `Jellyfin.Server/Extensions/ApiServiceCollectionExtensions.cs:160` `mvcBuilder.AddApplicationPart(pluginAssembly)`; `Startup.cs:73` passes `GetApiPluginAssemblies()` |
| 4.4 | `IChannel` supplied metadata only; media source provider throws | **Confirmed** | `ChannelDynamicMediaSourceProvider.cs:40` → `throw new NotImplementedException();` |
| 4.4 | `SharedHttpStream` is prior art (hardcoded route, non-seekable) | **Confirmed** | `src/Jellyfin.LiveTv/TunerHosts/SharedHttpStream.cs` |
| 4.5 | `IPluginServiceRegistrator` requires parameterless ctor; call site feeds the same container | **Confirmed** | Interface doc-comment states it; `Emby.Server.Implementations/ApplicationHost.cs:490-492` → `_pluginManager.RegisterServices(serviceCollection)`; `PluginManager.cs:226` |
| 4.6 | API keys are unconditionally administrators | **Confirmed verbatim** | `Jellyfin.Api/Auth/CustomAuthenticationHandler.cs` — `if (authorizationInfo.IsApiKey \|\| (…IsAdministrator…)) role = UserRoles.Administrator;` |
| 4.6 | `UserPolicy` ctor defaults are permissive | **Confirmed** | `MediaBrowser.Model/Users/UserPolicy.cs:58` `EnableAllFolders = true;` (:64 `EnableContentDownloading = true`, :66 `EnableRemoteAccess = true`) |
| 4.6 | Non-granted libraries rejected | **Confirmed** | `Jellyfin.Api/Controllers/ItemsController.cs:346` `&& !item.IsVisible(user)` |

## Translation notes for the net10.0 / 12.x line

- The **auth model is unchanged**: admin is still a role claim, API keys still cannot be scoped.
  The pairing design (one non-admin user per peer) remains the only correct approach.
- `IPluginServiceRegistrator.RegisterServices(IServiceCollection, IServerApplicationHost)` signature is
  unchanged, so `AddHostedService<T>()` from the registrator still works.
- **`EnableAllFolders = false` remains mandatory** — the default is still `true`, which would expose
  every library to a peer.

## One correction to the handoff's package guidance

The handoff targets `net9.0` (Jellyfin 10.10/10.11 packages target `net9.0`). The **12.4.0 packages
target `net10.0`**. Projects here therefore target `net10.0`. Building against `10.11.11` (net9.0)
would produce an assembly the 12.x server will not load.
