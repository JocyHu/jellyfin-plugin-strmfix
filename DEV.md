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

`tests/` holds throwaway console harnesses, not an xunit suite. They are diagnostics. Output and
assembly folders resolve from the repository root (`out/`, `jfbin/`) and can be redirected with
the `STRMFIX_OUT` / `STRMFIX_JFBIN` environment variables, so they run on both Windows and Linux.
Fixtures are created under the system temp directory; `tests/unit` additionally accepts
`STRMFIX_TESTROOT` (or a `tests/.testroot` file, first line = root path) to run against a real
library tree.

Note: `dotnet run` may fail on a machine where the native apphost cannot create its working
directory. Every `Program.cs` harness is therefore runnable via `dotnet <project>/bin/.../<name>.dll`
and `tests/unit/rt.csproj`, `tests/e2e/e2e.csproj` and `tests/load-prod/load4.csproj` set
`<UseAppHost>false</UseAppHost>` for that reason.

`tests/load/load3.csproj` and `tests/load-prod/load4.csproj` need the plugin directory in
`PLUGIN_DIR` (for load-prod, point it at `out/`). Both resolve the reference assemblies from
`STRMFIX_JFBIN` when it is set, otherwise from `/jfbin` if that exists (the Linux build container),
otherwise from the repository's `jfbin/`.

| Project | Purpose |
| --- | --- |
| `tests/unit/rt.csproj` | Runtime assertions on all three patches: prefix/postfix verdicts, stale-row repair, extension whitelist, remote and missing-target verdicts (default publishes the path, `RequireExistingTarget=true` restores the old gate, unstat-able target keeps upstream `Size`), `.strm` left byte-identical. |
| `tests/e2e/e2e.csproj` | Loads the built plugin through a `PluginLoadContext` the way the server does. |
| `tests/load/load3.csproj` | Plugin-load test driven by a `PLUGIN_DIR` environment variable. |
| `tests/load-prod/load4.csproj` | Replicates the production `PluginManager` whitelist loading plus DI activation of the hosted service. |
| `tests/config/config.csproj` | Round-trips `PluginConfiguration` through the Jellyfin XML serializer. |
| `tests/config2/config.csproj` | Same round-trip with a second fixture set (defaults, migration, bad values, JSON). |
| `tests/security/security.csproj` | Regression corpus of hostile `.strm` payloads and non-media targets; everything must be denied. |
| `tests/real18/real18.csproj` | Regression against real library entries with absolute-path `.strm` files. |
| `tests/b2/b2.csproj` | Reproduces the upstream shortcut-path behaviour the patches compensate for. |
| `tests/poc2/poc.csproj` | Reproduces the ffprobe argument-injection chain, before and after the patch. |

## Privacy check

```powershell
.\tools\check-privacy.ps1
```

Scans the working tree against a built-in denylist (private paths, RFC1918 hosts, credential
shapes, library identifiers) and exits `1` on any hit. Machine-specific patterns can be added to
`tools/privacy-denylist.txt` (git-ignored; see `tools/privacy-denylist.example.txt`). The script
never fails open: a missing, unreadable or empty denylist is an error, not a pass.

## Deploying to a Jellyfin host

1. Build, then copy `out/StrmLocalPathFix.dll` and `out/0Harmony.dll` into the plugin folder on
   the Jellyfin host (`/var/lib/jellyfin/plugins/StrmLocalPathFix/`).
2. Fix ownership: `chown jellyfin:jellyfin /var/lib/jellyfin/plugins/StrmLocalPathFix/*.dll`.
3. Restart Jellyfin and confirm the log contains `STRMFIX ACTIVE`.

Do not copy `StrmLocalPathFix.pdb`, `.xml` or `.deps.json` there.
