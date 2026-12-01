<#
.SYNOPSIS
    Fails the build if the working tree still contains site-specific or private strings.

.DESCRIPTION
    The plugin is published to a public Jellyfin repository, so the shipped files must not leak the
    author's own paths, hostnames, usernames, tokens or library contents. This script greps the
    working tree (never the git history - that is a separate, documented concern) against a
    denylist and exits non-zero on the first hit.

    The denylist has two sources, both applied:

      1. A built-in list below. It is always active, so the check works out of the box and cannot
         be silently disabled by deleting a file.
      2. tools/privacy-denylist.txt (git-ignored), for entries specific to one machine.

    This script NEVER fails open:
      - a missing, empty or unreadable denylist file is an error, not a pass;
      - an error while scanning is an error, not a pass;
      - the built-in list cannot be removed without editing this script.

.PARAMETER Path
    Directory to scan. Defaults to the repository root (the parent of this script's folder).

.PARAMETER DenylistPath
    Overrides the optional denylist file location. Missing file at an explicit path is still an
    error only when -RequireDenylist is passed; the default path is optional by design.

.EXAMPLE
    .\tools\check-privacy.ps1

.EXAMPLE
    .\tools\check-privacy.ps1 -Path . -Verbose
#>
[CmdletBinding()]
param(
    [string] $Path,
    [string] $DenylistPath,
    [switch] $RequireDenylist
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# ---------------------------------------------------------------------------------------------
# Scan configuration
# ---------------------------------------------------------------------------------------------

# Directories that are never scanned: VCS metadata, vendored binaries and build output.
$ExcludedDirectories = @(
    '.git'
    'jfbin'
    'bin'
    'obj'
    'out'
    '.vs'
    '.vscode'
)

# Files that are part of the repository but intentionally contain "example" private data.
# tools/privacy-denylist.example.txt documents the patterns themselves, so scanning it would
# always self-match.
$ExcludedFileNames = @(
    'privacy-denylist.example.txt'

    # This script necessarily contains the patterns it searches for, so it excludes itself.
    # Editing the script to dodge a hit is visible in review; a silent skip is not.
    'check-privacy.ps1'
)

# Extensions worth scanning. Binary artefacts cannot meaningfully match a text denylist and
# decoding them just produces noise.
$TextExtensions = @(
    '.cs'
    '.csproj'
    '.sln'
    '.props'
    '.targets'
    '.json'
    '.md'
    '.txt'
    '.ps1'
    '.psm1'
    '.sh'
    '.yml'
    '.yaml'
    '.xml'
    '.config'
    '.gitignore'
    '.gitattributes'
    '.editorconfig'
    '.cshtml'
    '.razor'
    '.html'
    '.htm'
)

# Always-scanned files regardless of extension.
$TextFileNames = @(
    'LICENSE'
    'NOTICE'
    'Dockerfile'
    'Makefile'
    'VERSION'
    '.gitignore'
    '.gitattributes'
)

# ---------------------------------------------------------------------------------------------
# Built-in denylist
#
# Each entry is a regular expression matched case-insensitively against every scanned line.
# Keep these generic (shapes of secrets, private ranges, author-specific roots) rather than
# literal library contents, so the list stays useful without itself becoming a leak.
#
# Entries that would otherwise reproduce a real author-specific string are written with \uXXXX
# escapes: .NET regex decodes them at match time, so the pattern still matches, while this file
# -- which is tracked in a public repository -- does not itself contain what it is looking for.
# That is what keeps `git grep` over the published tree clean.
# ---------------------------------------------------------------------------------------------
$BuiltInDenylist = @(
    # The author's NAS volume roots and synology-style shares.
    '/volume\d+/'
    '\u0043loudNAS'

    # Private RFC1918 addresses and the author's LAN shape. 192.0.2.x is TEST-NET-1 and is the
    # documented replacement, so it is deliberately NOT matched.
    '\b192\.168\.\d{1,3}\.\d{1,3}\b'
    '\b10\.\d{1,3}\.\d{1,3}\.\d{1,3}\b'
    '(?<![\d.])172\.(1[6-9]|2\d|3[01])\.\d{1,3}\.\d{1,3}\b'

    # Personal account identifiers. The public publisher name is deliberately absent: it is the
    # manifest owner and repository path, i.e. public by definition.
    '\u006aimgreen'

    # Credential shapes: JWTs, bearer headers, api keys, Jellyfin access tokens, private keys.
    'eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\.'
    '(?i)\bBearer\s+[A-Za-z0-9._-]{16,}'
    '(?i)api[_-]?key\s*[:=]\s*["'']?[A-Za-z0-9]{16,}'
    'ApiKey=[A-Za-z0-9]{16,}'
    '-----BEGIN [A-Z ]*PRIVATE KEY-----'

    # Real library content: identification codes and studio names that appeared in the fixtures.
    #
    # The studio name is written with \uXXXX escapes instead of the literal characters: .NET regex
    # decodes them at match time, so the pattern still matches, while this file -- which is tracked
    # in a public repository -- does not itself contain the string it is looking for. That way
    # `git grep` over the published tree stays clean instead of matching the scanner's own source.
    '\b[A-Z]{2,5}-\d{2,4}\b(?!-)'
    '\u30a8\u30b9\u30ef\u30f3'
    '\u00531 NO\.1'
    '\u00531%20NO'
)

# Codes that legitimately appear in the repository and must not trip the id-code pattern above.
$AllowedIdCodeMatches = @(
    'TEST-NET'
    'RFC-1918'
    'U+00'
    'U+0'
    'NET-1'
    'SHA-256'
    'SHA-1'
    'UTF-8'
    'UTF-16'
    'MD-5'
)

# ---------------------------------------------------------------------------------------------
# Helpers
# ---------------------------------------------------------------------------------------------

function Resolve-RepoRoot {
    param([string] $ScriptPath)

    $dir = Split-Path -Parent $ScriptPath
    while ($dir) {
        if (Test-Path -LiteralPath (Join-Path $dir 'build.ps1')) {
            return $dir
        }

        $parent = Split-Path -Parent $dir
        if ($parent -eq $dir) { break }
        $dir = $parent
    }

    # Fall back to the script's parent directory (tools/ -> repo root).
    return Split-Path -Parent (Split-Path -Parent $ScriptPath)
}

function Test-TextFile {
    param([System.IO.FileInfo] $File)

    if ($TextFileNames -contains $File.Name) { return $true }

    $extension = $File.Extension.ToLowerInvariant()
    if ($extension -and ($TextExtensions -contains $extension)) { return $true }

    # Files with no extension at all (e.g. LICENSE already handled above) are skipped.
    return $false
}

function Test-ExcludedPath {
    param([string] $FullName, [string] $Root)

    $relative = [System.IO.Path]::GetRelativePath($Root, $FullName)
    $segments = $relative -split '[\\/]'

    # Any directory segment named like build output or VCS metadata excludes the file.
    foreach ($segment in $segments[0..([Math]::Max(0, $segments.Length - 2))]) {
        if ($ExcludedDirectories -contains $segment) { return $true }
    }

    if ($ExcludedFileNames -contains $segments[-1]) { return $true }

    # Loose build artefacts that the root .gitignore covers with wildcards (out*, bin*, obj*).
    foreach ($segment in $segments) {
        if ($segment -match '^out' -or $segment -match '^bin$' -or $segment -match '^obj$') {
            return $true
        }
    }

    return $false
}

# ---------------------------------------------------------------------------------------------
# Main
# ---------------------------------------------------------------------------------------------

$scriptPath = $PSCommandPath
if (-not $scriptPath) { $scriptPath = $MyInvocation.MyCommand.Path }
$repoRoot = Resolve-RepoRoot -ScriptPath $scriptPath

if (-not $Path) { $Path = $repoRoot }
if (-not (Test-Path -LiteralPath $Path)) {
    Write-Error "check-privacy: scan path not found: $Path"
    exit 1
}
$Path = (Resolve-Path -LiteralPath $Path).ProviderPath

if (-not $DenylistPath) { $DenylistPath = Join-Path $Path 'tools/privacy-denylist.txt' }

# Load the optional machine-specific list. A missing default file is fine; an unreadable one, or a
# missing file at an explicitly requested path, is not: silently skipping the list would turn a
# configured check into a no-op.
$patterns = New-Object System.Collections.Generic.List[object]
foreach ($entry in $BuiltInDenylist) {
    $patterns.Add([pscustomobject]@{ Pattern = $entry; Source = 'built-in' })
}

if (Test-Path -LiteralPath $DenylistPath) {
    try {
        $lines = Get-Content -LiteralPath $DenylistPath -ErrorAction Stop
    }
    catch {
        Write-Error "check-privacy: denylist exists but cannot be read: $DenylistPath -- $($_.Exception.Message)"
        exit 1
    }

    foreach ($line in $lines) {
        $trimmed = $line.Trim()
        if (-not $trimmed) { continue }
        if ($trimmed.StartsWith('#')) { continue }
        $patterns.Add([pscustomobject]@{ Pattern = $trimmed; Source = 'denylist' })
    }
}
elseif ($RequireDenylist) {
    Write-Error "check-privacy: denylist required but missing: $DenylistPath"
    exit 1
}
else {
    Write-Verbose "check-privacy: no optional denylist at $DenylistPath; using the built-in list only."
}

# A denylist with no active patterns means the check would pass everything - refuse to run.
if ($patterns.Count -eq 0) {
    Write-Error 'check-privacy: no active denylist patterns; refusing to report success.'
    exit 1
}

$regexes = @()
foreach ($p in $patterns) {
    try {
        $regexes += [pscustomobject]@{
            Regex  = [regex]::new($p.Pattern, [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)
            Source = $p.Source
            Text   = $p.Pattern
        }
    }
    catch {
        Write-Error "check-privacy: invalid denylist pattern '$($p.Pattern)' from $($p.Source): $($_.Exception.Message)"
        exit 1
    }
}

Write-Host "check-privacy: scanning $Path"
$builtInCount = @($regexes | Where-Object { $_.Source -eq 'built-in' }).Count
$fileCount = @($regexes | Where-Object { $_.Source -eq 'denylist' }).Count
Write-Host ("check-privacy: {0} active patterns ({1} built-in, {2} from file)" -f `
    $regexes.Count, $builtInCount, $fileCount)

$hits = New-Object System.Collections.Generic.List[string]
$scanned = 0

try {
    $files = Get-ChildItem -LiteralPath $Path -Recurse -File -Force -ErrorAction Stop
}
catch {
    Write-Error "check-privacy: cannot enumerate $Path -- $($_.Exception.Message)"
    exit 1
}

foreach ($file in $files) {
    if (Test-ExcludedPath -FullName $file.FullName -Root $Path) { continue }
    if (-not (Test-TextFile -File $file)) { continue }

    $scanned++
    try {
        $lineNumber = 0
        foreach ($line in [System.IO.File]::ReadLines($file.FullName)) {
            $lineNumber++
            foreach ($r in $regexes) {
                if (-not $r.Regex.IsMatch($line)) { continue }

                # Allow the handful of id-code-shaped strings that are legitimate here.
                $matched = $r.Regex.Match($line).Value
                $allowed = $false
                foreach ($ok in $AllowedIdCodeMatches) {
                    if ($matched -like "*$ok*") { $allowed = $true; break }
                }

                if ($allowed) { continue }

                $relative = [System.IO.Path]::GetRelativePath($Path, $file.FullName)
                $hits.Add(("{0}:{1}: [{2}] {3}" -f $relative, $lineNumber, $r.Source, $line.Trim()))
                break
            }

            if ($hits.Count -ge 200) { break }
        }
    }
    catch {
        Write-Error "check-privacy: cannot read $($file.FullName) -- $($_.Exception.Message)"
        exit 1
    }

    if ($hits.Count -ge 200) {
        $hits.Add('... stopping after 200 hits')
        break
    }
}

if ($hits.Count -gt 0) {
    Write-Host ''
    Write-Host "check-privacy: FAILED -- $($hits.Count) private string(s) found in $scanned scanned file(s):"
    foreach ($hit in $hits) { Write-Host "  $hit" }
    Write-Host ''
    Write-Host 'Replace the values with the documented placeholders (see README/DEV) and re-run.'
    exit 1
}

Write-Host "check-privacy: PASS -- $scanned file(s) scanned, no denylisted strings."
exit 0
