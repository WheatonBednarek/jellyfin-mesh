# Jellyfin 12.4 constraints — source evidence

Every constraint in [design-decisions.md](design-decisions.md) §3 rests on a claim about Jellyfin's
internals. This file records *where in Jellyfin's source* each one was read, so that when a
constraint looks wrong — or a Jellyfin upgrade lands — the claim can be checked against the code
instead of re-derived from scratch.

**Source:** `jellyfin/jellyfin` tag `v12.4` (tarball), matching NuGet `Jellyfin.Controller 12.4.0`.
Citations are `path:line` relative to the source root.

| design-decisions §3 | Claim about Jellyfin | Evidence at v12.4 |
|---|---|---|
| 3.1 | `SupportsDirectPlay/Transcoding/DirectStream/Probing` default `true` | `MediaBrowser.Model/Dto/MediaSourceInfo.cs:22-25` |
| 3.1, 3.3 | DirectStream disabled server-wide | `Jellyfin.Api/Helpers/MediaInfoHelper.cs:264` → `options.EnableDirectStream = false;` |
| 3.2 | `ProgressiveFileStream` refuses to seek | `CanSeek => false` (:55), `Length`/`Position`/`Seek` throw `NotSupportedException` (:61-67) |
| 3.3 | ffmpeg gets the raw URL as `-i` | `MediaBrowser.Controller/MediaEncoding/EncodingHelper.cs:1251` `GetInputArgument` |
| 3.4 | Plugin controllers auto-registered as MVC parts | `Jellyfin.Server/Extensions/ApiServiceCollectionExtensions.cs:160` `mvcBuilder.AddApplicationPart(pluginAssembly)`; `Startup.cs:73` passes `GetApiPluginAssemblies()` |
| 3.4 | `IChannel` supplies metadata only; the media source provider throws | `ChannelDynamicMediaSourceProvider.cs:40` → `throw new NotImplementedException();` |
| 3.4 | `SharedHttpStream` is prior art: hardcoded route, non-seekable | `src/Jellyfin.LiveTv/TunerHosts/SharedHttpStream.cs` |
| 3.4 | `IPluginServiceRegistrator` requires a parameterless ctor; its call site feeds the same container | Interface doc-comment; `Emby.Server.Implementations/ApplicationHost.cs:490-492` → `_pluginManager.RegisterServices(serviceCollection)`; `PluginManager.cs:226` |
| 3.5 | API keys are unconditionally administrators | `Jellyfin.Api/Auth/CustomAuthenticationHandler.cs` — `if (authorizationInfo.IsApiKey \|\| (…IsAdministrator…)) role = UserRoles.Administrator;` |
| 3.5 | `UserPolicy` ctor defaults are permissive | `MediaBrowser.Model/Users/UserPolicy.cs:58` `EnableAllFolders = true;` (:64 `EnableContentDownloading = true`, :66 `EnableRemoteAccess = true`) |
| 3.5 | Non-granted libraries are rejected server-side | `Jellyfin.Api/Controllers/ItemsController.cs:346` `&& !item.IsVisible(user)` |

## Checking these against a newer Jellyfin

The constraints are load-bearing: the plugin's pairing model, stream proxy, and channel design all
depend on them, and Jellyfin has changed this area before. In particular, admin access is an
ASP.NET **role claim** now, not the legacy `IRequiresElevation` marker — which alone invalidates
most plugin examples written for earlier versions.

When re-checking on an upgrade, confirm three things that shape the most code:

1. **`EnableAllFolders` still defaults to `true`.** If this ever flips, the pairing runbook's
   mandatory step becomes unnecessary — and until it does, omitting it exposes every library.
2. **`IPluginServiceRegistrator.RegisterServices(IServiceCollection, IServerApplicationHost)` is
   unchanged**, since `AddHostedService<T>()` from the registrator depends on the call site feeding
   the same container that hosted services are added to.
3. **DirectStream is still disabled server-wide**, because that is what makes direct play vs a full
   transcode the only two outcomes worth planning for.

The plugin targets `net10.0` to match the 12.4 packages; an assembly built against the `net9.0`
(10.11) packages will not load into a 12.x server.
