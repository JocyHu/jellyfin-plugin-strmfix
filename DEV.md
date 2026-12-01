# Development on Windows

The plugin source is unchanged; only the reference-assembly paths in `src4/StrmLocalPathFix.csproj`
and `tests/*/*.csproj` are repo-relative now, so the same tree builds on Windows and on Linux.

## Prerequisites

- .NET SDK 10.0.x (`dotnet --version`), same 10.0.x runtime line Jellyfin 13 ships. No Docker.

## First-time setup: reference assemblies

`jfbin/` is git-ignored, so it is empty on a fresh clone. Copy the five Jellyfin 13 server
binaries from the machine that runs Jellyfin (Ubuntu: `/usr/lib/jellyfin/bin/`) into `jfbin/`:

```
scp <user>@<jellyfin-host>:/usr/lib/jellyfin/bin/{MediaBrowser.Controller,MediaBrowser.Providers,MediaBrowser.Model,Emby.Server.Implementations,MediaBrowser.Common}.dll .\jfbin\
```

Only those five DLLs. No `.pdb`, `.xml` or `.deps.json`, and never commit them — the repository
does not ship official Jellyfin binaries.

## Build

```powershell
.\build.ps1                                     # Release -> .\out
.\build.ps1 -Configuration Debug -Out out-dbg   # other configuration / output folder
```

`build.ps1` fails fast if any of the five assemblies is missing, prints every artifact with its
size and MD5, and asserts that both `StrmLocalPathFix.dll` and `0Harmony.dll` were produced.
`build.sh` is the Docker/Linux equivalent and is still used on the build host.

## Tests

`tests/` holds throwaway console harnesses, not an xunit suite. They are diagnostics; the
`Program.cs` files hardcode Linux container paths (`/out`, `/jfbin`, `/volume2/...`), so they run
on Linux, not on Windows.

| Project | Purpose |
| --- | --- |
| `tests/unit/rt.csproj` | Runtime assertions on both patches: prefix/postfix verdicts, remote and missing-target negatives, `.strm` left byte-identical. |
| `tests/e2e/e2e.csproj` | Loads the built plugin through a `PluginLoadContext` the way the server does. |
| `tests/load/load3.csproj` | Plugin-load test driven by a `PLUGIN_DIR` environment variable. |
| `tests/load-prod/load4.csproj` | Replicates the production `PluginManager` whitelist loading plus DI activation of the hosted service. |
| `tests/config/config.csproj` | Round-trips `PluginConfiguration` through the Jellyfin XML serializer. |
| `tests/config2/config.csproj` | Same round-trip with a second fixture set (defaults, migration, bad values). |
| `tests/security/security.csproj` | Regression corpus of hostile `.strm` payloads; everything must be denied. |
| `tests/real18/real18.csproj` | Regression against real library entries with absolute-path `.strm` files. |
| `tests/b2/b2.csproj` | Reproduces the upstream shortcut-path behaviour the patches compensate for. |
| `tests/poc2/poc.csproj` | Reproduces the ffprobe argument-injection chain, before and after the patch. |

## Deploying to a Jellyfin host

1. Build, then copy `out/StrmLocalPathFix.dll` and `out/0Harmony.dll` into the plugin folder on
   the Jellyfin host (`/var/lib/jellyfin/plugins/StrmLocalPathFix/`).
2. Fix ownership: `chown jellyfin:jellyfin /var/lib/jellyfin/plugins/StrmLocalPathFix/*.dll`.
3. Restart Jellyfin and confirm the log contains `STRMFIX ACTIVE`.

Do not copy `StrmLocalPathFix.pdb`, `.xml` or `.deps.json` there.
