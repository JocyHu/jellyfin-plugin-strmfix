<#
.SYNOPSIS
    Build the StrmLocalPathFix plugin on Windows (no Docker required).

.DESCRIPTION
    Windows counterpart of build.sh. Where build.sh mounts the reference assemblies into a
    container at /jfbin and lets MSBuild find them by absolute path, this script relies on the
    repo-relative $(JfBinDir) property in src4/StrmLocalPathFix.csproj, so the reference DLLs
    simply have to sit in <repo>\jfbin\.

    CopyLocalLockFileAssemblies=true is required: Lib.Harmony is a PackageReference and a plain
    "dotnet build" would leave 0Harmony.dll out of the output folder.

.EXAMPLE
    .\build.ps1
    .\build.ps1 -Configuration Debug -Out out-debug
    .\build.ps1 -EmitDebugSymbols        # keep the .pdb (local debugging only; never deploy it)
#>
[CmdletBinding()]
param(
    [string]$Src = 'src4',
    [string]$Out = 'out',
    [string]$Configuration = 'Release',

    # Emit a portable .pdb next to the plugin. Off by default: the plugin is loaded into Jellyfin's
    # collectible PluginLoadContext, where a .pdb next to the assembly breaks 0Harmony resolution
    # (see README "手动安装"), so the file has no deployment path. It is also the only artifact that
    # still carries the absolute build-machine path once PathMap has been applied.
    [switch]$EmitDebugSymbols
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$RepoRoot = $PSScriptRoot
$JfBin    = Join-Path $RepoRoot 'jfbin'

# Jellyfin 13 assemblies the plugin compiles against. Private=false in the csproj means they are
# never copied to the output folder, so they must exist somewhere for the build to resolve.
$RequiredJfAssemblies = @(
    'MediaBrowser.Controller.dll'
    'MediaBrowser.Providers.dll'
    'MediaBrowser.Model.dll'
    'Emby.Server.Implementations.dll'
    'MediaBrowser.Common.dll'
)

# ---------------------------------------------------------------- prerequisites
$Dotnet = $null
$dotnetCmd = Get-Command dotnet -ErrorAction SilentlyContinue
if ($dotnetCmd) { $Dotnet = $dotnetCmd.Source }
if (-not $Dotnet) {
    $fallback = Join-Path $env:ProgramFiles 'dotnet\dotnet.exe'
    if (Test-Path -LiteralPath $fallback) { $Dotnet = $fallback }
}
if (-not $Dotnet) {
    throw "dotnet not found. Install the .NET 10 SDK (https://dotnet.microsoft.com/download) and make sure 'dotnet' is on PATH."
}

$missing = @()
foreach ($dll in $RequiredJfAssemblies) {
    $path = Join-Path $JfBin $dll
    if (-not (Test-Path -LiteralPath $path)) { $missing += $dll }
}
if ($missing.Count -gt 0) {
    $listing = ($missing | ForEach-Object { "    - $_" }) -join [Environment]::NewLine
    throw @"
Missing Jellyfin reference assemblies in $JfBin :
$listing

These are the Jellyfin 13 server binaries. Copy them from a Jellyfin install:

    scp <user>@<jellyfin-host>:/usr/lib/jellyfin/bin/{MediaBrowser.Controller,MediaBrowser.Providers,MediaBrowser.Model,Emby.Server.Implementations,MediaBrowser.Common}.dll .\jfbin\

i.e. from Ubuntu's /usr/lib/jellyfin/bin/ into this repo's jfbin\ directory.
Those 5 DLLs are the compile-time references. tests\unit additionally needs the 3 assemblies
they pull in at runtime: Jellyfin.Extensions.dll, Jellyfin.Data.dll and
Jellyfin.Database.Implementations.dll. Copy the .dll files only - no .pdb, .xml or .deps.json.
jfbin\ is git-ignored on purpose: the official Jellyfin binaries never enter this repository.
"@
}

# ---------------------------------------------------------------- resolve project
$srcPath = if ([System.IO.Path]::IsPathRooted($Src)) { $Src } else { Join-Path $RepoRoot $Src }
if (-not (Test-Path -LiteralPath $srcPath)) { throw "Source not found: $srcPath" }

if (Test-Path -LiteralPath $srcPath -PathType Leaf) {
    $project = (Resolve-Path -LiteralPath $srcPath).Path
} else {
    $projects = @(Get-ChildItem -LiteralPath $srcPath -Filter '*.csproj' -File)
    if ($projects.Count -eq 0) { throw "No .csproj found in $srcPath" }
    if ($projects.Count -gt 1) {
        throw "More than one .csproj in ${srcPath}: $(($projects.Name) -join ', '). Pass -Src <path-to-csproj>."
    }
    $project = $projects[0].FullName
}

$outPath = if ([System.IO.Path]::IsPathRooted($Out)) { $Out } else { Join-Path $RepoRoot $Out }

# ---------------------------------------------------------------- build
Write-Host "dotnet   : $Dotnet" -ForegroundColor DarkGray
Write-Host "project  : $project" -ForegroundColor DarkGray
Write-Host "out      : $outPath" -ForegroundColor DarkGray
Write-Host "config   : $Configuration" -ForegroundColor DarkGray
$jfbinDlls = @(Get-ChildItem -LiteralPath $JfBin -Filter '*.dll' -File -ErrorAction SilentlyContinue).Count
Write-Host "jfbin    : $JfBin ($jfbinDlls DLLs; $($RequiredJfAssemblies.Count) required for the build)" -ForegroundColor DarkGray

# ---------------------------------------------------------------- determinism / privacy
# The published DLL must not carry the build machine's directory layout. Two separate sources used
# to leak it:
#   1. the CodeView debug directory (a full path to the .pdb under obj\Release\...), which is why
#      DebugType=none is the default here, and
#   2. the assembly's own PDB/source references, which PathMap rewrites to a stable virtual root.
# Both are pinned below so a rebuild on another machine (or in CI) produces the same bytes.
$gitHead = $null
$gitDirty = $false
$gitDirtyCount = 0
$gitCmd = Get-Command git -ErrorAction SilentlyContinue
if ($gitCmd) {
    try {
        $gitHead = (& $gitCmd.Source -C $RepoRoot rev-parse HEAD 2>$null)
        if ($LASTEXITCODE -ne 0) { $gitHead = $null }
        if ($gitHead) {
            # A dirty tree still reports HEAD, so without this check InformationalVersion would name a
            # commit whose bytes are not what got compiled -- the "version string proves the artifact"
            # property silently breaks. Tracked modifications are enough to detect that: untracked
            # files never enter the build, so -untracked-files=no keeps out\, jfbin\ and the local
            # privacy denylist from marking every single build dirty.
            #
            # The tree is marked, not rejected: this script is also the local iteration loop, and a
            # hard failure would only teach people to bypass it. A "+dirty" revision keeps the
            # provenance claim honest and is loud enough that such an artifact is never shipped.
            $dirtyEntries = @(& $gitCmd.Source -C $RepoRoot status --porcelain --untracked-files=no 2>$null)
            if ($LASTEXITCODE -eq 0 -and $dirtyEntries.Count -gt 0) {
                $gitDirty = $true
                $gitDirtyCount = $dirtyEntries.Count
            }
        }
    } catch {
        $gitHead = $null
        $gitDirty = $false
        $gitDirtyCount = 0
    }
}
if ($gitHead) { $gitHead = $gitHead.Trim() }

# SourceRevisionId pins InformationalVersion to "<Version>+<commit>" from the commit itself instead
# of whatever stale value happens to sit in obj\...\AssemblyInfo.cs from a previous build.
$buildProps = @(
    '-p:CopyLocalLockFileAssemblies=true'
    "-p:PathMap=$RepoRoot=/src"
    '-p:ContinuousIntegrationBuild=true'
)
if ($gitHead) {
    # The dirty marker goes into SourceRevisionId too, so InformationalVersion itself reads
    # "<Version>+<sha>+dirty". Printing the warning alone would still leave two different byte
    # sequences carrying the same version string; this way the string cannot lie about provenance.
    $revisionLabel = if ($gitDirty) { "$gitHead+dirty" } else { $gitHead }
    $buildProps += "-p:SourceRevisionId=$revisionLabel"
    if ($gitDirty) {
        Write-Host "revision : $revisionLabel" -ForegroundColor Yellow
        Write-Host "WARNING  : working tree has uncommitted tracked changes - this build does NOT" -ForegroundColor Yellow
        Write-Host "           correspond to $gitHead. Do not publish these bytes; commit first and" -ForegroundColor Yellow
        Write-Host "           rebuild, or ship the commit's own artifact." -ForegroundColor Yellow
        Write-Host "           (dirty files: $gitDirtyCount)" -ForegroundColor Yellow
    } else {
        Write-Host "revision : $revisionLabel" -ForegroundColor DarkGray
    }
} else {
    Write-Host "revision : <unknown> (git not available; InformationalVersion will not name a commit)" -ForegroundColor Yellow
}
if ($EmitDebugSymbols) {
    Write-Host "symbols  : portable .pdb (local debugging only - do not deploy)" -ForegroundColor Yellow
} else {
    $buildProps += @('-p:DebugType=none', '-p:DebugSymbols=false')
    Write-Host "symbols  : none (no CodeView path, no .pdb in the output)" -ForegroundColor DarkGray
}
Write-Host ''

& $Dotnet build $project --configuration $Configuration -o $outPath @buildProps
if ($LASTEXITCODE -ne 0) { throw "dotnet build failed with exit code $LASTEXITCODE" }

# ---------------------------------------------------------------- artifact listing
if (-not (Test-Path -LiteralPath $outPath)) { throw "Build reported success but $outPath does not exist." }

Write-Host ''
Write-Host 'Artifacts:' -ForegroundColor Cyan
$artifacts = @(Get-ChildItem -LiteralPath $outPath -File | Sort-Object Name)
foreach ($file in $artifacts) {
    $hash = (Get-FileHash -LiteralPath $file.FullName -Algorithm MD5).Hash
    Write-Host ('  {0,-34} {1,9} bytes  {2}' -f $file.Name, $file.Length, $hash)
}

# ---------------------------------------------------------------- post-conditions
$errors = @()
foreach ($name in @('StrmLocalPathFix.dll', '0Harmony.dll')) {
    $p = Join-Path $outPath $name
    if (-not (Test-Path -LiteralPath $p)) { $errors += "missing required artifact: $name" }
}
if ($errors.Count -gt 0) {
    throw ("Build output incomplete:`n  " + ($errors -join "`n  "))
}

$pluginDll = Join-Path $outPath 'StrmLocalPathFix.dll'
Write-Host ''
Write-Host ('OK: {0} ({1} bytes) + 0Harmony.dll' -f 'StrmLocalPathFix.dll', (Get-Item -LiteralPath $pluginDll).Length) -ForegroundColor Green
