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

    This script NEVER fails open on an input it was told to use:
      - a denylist named with -DenylistPath must exist; a typo there is an error, never a silent
        fallback to the built-in list (that was the old bug: the caller configured a denylist,
        the path was wrong, and the scan still printed PASS);
      - an error while scanning is an error, not a pass;
      - a scan that finds implausibly few files is an error, not a pass: a PASS from an empty or
        mis-rooted scan says nothing about the tree;
      - the built-in list cannot be removed without editing this script.

    The default location is the one input that may legitimately be absent: the built-in list is
    the shipped policy and the machine list is an addition. Absence there is announced loudly
    instead of being silent, and -RequireDenylist turns it back into an error for CI.

.PARAMETER Path
    Directory to scan. Defaults to the repository root (the parent of this script's folder).

.PARAMETER DenylistPath
    Overrides the denylist file location. A file named here explicitly must exist.

.PARAMETER RequireDenylist
    Also require the *default* denylist location. Use this in CI, where "nobody configured a
    machine list" must be a failure rather than a note.

.EXAMPLE
    .\tools\check-privacy.ps1

.EXAMPLE
    .\tools\check-privacy.ps1 -Path . -Verbose

.EXAMPLE
    .\tools\check-privacy.ps1 -RequireDenylist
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

# A scan that reads fewer files than this is treated as broken rather than as clean. A PASS from a
# scan root that no longer matches the tree (or from exclusion rules that grew too wide) is worse
# than no check at all, because it looks like evidence.
$MinimumScannedFiles = 40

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
    # The author's NAS volume roots, synology-style shares and Linux mount roots.
    #
    # The segment cannot end in '.', so a sentence-ending period is not swallowed into the match
    # and the two documented placeholders below can be compared exactly.
    '/volume\d+/'
    '/mnt/[A-Za-z0-9._-]*[A-Za-z0-9_-]'
    '\u0043loudNAS'

    # Private RFC1918 addresses and the author's LAN shape. 192.0.2.x is TEST-NET-1 and is the
    # documented replacement, so it is deliberately NOT matched.
    '\b192\.168\.\d{1,3}\.\d{1,3}\b'
    '\b10\.\d{1,3}\.\d{1,3}\.\d{1,3}\b'
    '(?<![\d.])172\.(1[6-9]|2\d|3[01])\.\d{1,3}\.\d{1,3}\b'

    # Windows UNC paths (\\host\share\...). A mapped network library is as identifying as a
    # local one, and the share name is usually the same as the NAS volume name.
    '\\\\[A-Za-z0-9_.-]+\\[A-Za-z0-9$_.-]+'

    # Personal account identifiers. The public publisher name is deliberately absent: it is the
    # manifest owner and repository path, i.e. public by definition.
    '\u006aimgreen'

    # Credential shapes: JWTs, bearer headers, api keys, Jellyfin access tokens, private keys,
    # GitHub tokens (classic gh?_ and fine-grained github_pat_).
    'eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\.'
    '(?i)\bBearer\s+[A-Za-z0-9._-]{16,}'
    '(?i)api[_-]?key\s*[:=]\s*["'']?[A-Za-z0-9]{16,}'
    'ApiKey=[A-Za-z0-9]{16,}'
    '-----BEGIN [A-Z ]*PRIVATE KEY-----'
    '(?i)\b(gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,})'

    # Bare 40-hex-or-longer digests (SHA-1 and therefore every git object id, plus SHA-256).
    # {40,} rather than {40}: a 42- or 64-character run is still a digest, and a rule that only
    # matches the exact SHA-1 length misses both. Deliberately noisy by nature - see
    # $FullHexContextExempt and Test-FullHexIsBenign for the two exemptions that keep it usable
    # without letting a leaked digest through.
    '\b[0-9a-f]{40,}\b'

    # Real library content: identification codes and studio names that appeared in the fixtures.
    #
    # The studio name is written with \uXXXX escapes instead of the literal characters: .NET regex
    # decodes them at match time, so the pattern still matches, while this file -- which is tracked
    # in a public repository -- does not itself contain the string it is looking for. That way
    # `git grep` over the published tree stays clean instead of matching the scanner's own source.
    '\b[A-Z]{2,5}-\d{2,4}\b(?!-)'
    '\u30a8\u30b9\u30ef\u30f3'
    # The studio label appears both bare and with the numbered suffix; a word boundary covers both
    # spellings, so the bare label is no longer a hole the way an exact-suffix pattern was.
    '\u00531 NO\b'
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
# Match filters
#
# A pattern that is inherently noisy gets a second look before a match counts as a hit: the filter
# returns $true when the match is known-benign and must be ignored. Filters are keyed by the exact
# pattern text, so a pattern can never silently inherit another pattern's exemptions, and they are
# consulted per match rather than per line, so one benign match cannot mask a real one beside it.
# ---------------------------------------------------------------------------------------------

# Linux mount roots that are documented placeholders rather than a real host path. Compared as
# whole strings on purpose: a substring test would exempt /mnt/media-nas and /mnt/mediaevil2 too,
# which is the opposite of what this rule is for.
$AllowedMountRoots = @(
    '/mnt/media'
    '/mnt/mediaevil'
)

# Words that, on the same line, say what a 40-hex value *is*: a declared digest algorithm, or a
# git object id that is public by construction.
#
# A bare "sha" is deliberately absent. "sha <40 hex>" is exactly the shape of a leaked digest, so
# that line has to fail; only a qualified algorithm name (sha1 / sha-256 / ...) is a declaration.
$FullHexContextExempt = @(
    '\bmd5\b'
    '\bsha-?1\b'
    '\bsha-?256\b'
    '\bsha-?512\b'
    '\bchecksum\b'
    '\bdigest\b'
    '\betag\b'
    '\bintegrity\b'
    '\bcommit\b'
    '\bgit (show|log|rev-parse|cat-file|rev-list)\b'
    '\b(tree|blob|tag|object) id\b'
)

$MatchFilters = @{
    '/mnt/[A-Za-z0-9._-]*[A-Za-z0-9_-]' = {
        param($Line, $Match)
        $AllowedMountRoots -contains $Match
    }

    '\b[0-9a-f]{40,}\b' = {
        param($Line, $Match)
        Test-FullHexIsBenign -Line $Line -Match $Match
    }
}

# ---------------------------------------------------------------------------------------------
# Helpers
# ---------------------------------------------------------------------------------------------

function Stop-Scan {
    param([string] $Message)

    Write-Host ''
    Write-Host "check-privacy: FAILED -- $Message"
    Write-Host ''
    exit 1
}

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

# Is this matched id-code-shaped string one of the legitimate ones?
function Test-AllowedIdCode {
    param([string] $Match)

    foreach ($ok in $AllowedIdCodeMatches) {
        if ($Match -like "*$ok*") { return $true }
    }

    return $false
}

# Does this 40-hex value already exist as an object in the repository that contains the scan root?
# A commit, tree or blob id that is already in the object database is published history by
# definition, not a secret.
#
# Only consulted when the scan root is inside a git work tree, which is resolved once at startup:
# outside a repository there is no evidence either way, so the match is reported (fail-closed)
# rather than assumed benign. Answers are cached, and every failure path returns $false.
function Test-GitObjectExists {
    param([string] $Id)

    if (-not $script:InGitWorkTree) { return $false }
    if ($script:GitObjectCache.ContainsKey($Id)) { return $script:GitObjectCache[$Id] }

    $exists = $false
    try {
        & $script:GitCommand -C $script:ScanRoot cat-file -e $Id 2>$null
        $exists = ($LASTEXITCODE -eq 0)
    }
    catch {
        $exists = $false
    }

    $script:GitObjectCache[$Id] = $exists
    return $exists
}

# Is this 40-hex match known-benign? Two independent reasons, cheapest first:
#   1. the line declares what the value is (checksum algorithm / git object id);
#   2. the value resolves to an object that already exists in this repository.
function Test-FullHexIsBenign {
    param([string] $Line, [string] $Match)

    foreach ($context in $FullHexContextExempt) {
        if ($Line -match $context) { return $true }
    }

    return (Test-GitObjectExists -Id $Match)
}

# ---------------------------------------------------------------------------------------------
# Main
# ---------------------------------------------------------------------------------------------

$scriptPath = $PSCommandPath
if (-not $scriptPath) { $scriptPath = $MyInvocation.MyCommand.Path }
$repoRoot = Resolve-RepoRoot -ScriptPath $scriptPath

if (-not $Path) { $Path = $repoRoot }
if (-not (Test-Path -LiteralPath $Path)) {
    Stop-Scan "scan path not found: $Path"
}
$Path = (Resolve-Path -LiteralPath $Path).ProviderPath

# The caller naming a denylist is an instruction, and an instruction that cannot be followed is an
# error. Only the *default* location may be absent, and then only loudly.
$denylistWasSpecified = $PSBoundParameters.ContainsKey('DenylistPath')
if (-not $DenylistPath) { $DenylistPath = Join-Path $Path 'tools/privacy-denylist.txt' }

$script:ScanRoot = $Path
$script:GitObjectCache = @{}
$script:GitCommand = $null
$script:InGitWorkTree = $false
$gitCandidate = Get-Command git -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
if ($gitCandidate) {
    $script:GitCommand = $gitCandidate.Source
    try {
        & $script:GitCommand -C $Path rev-parse --is-inside-work-tree 2>$null | Out-Null
        $script:InGitWorkTree = ($LASTEXITCODE -eq 0)
    }
    catch {
        $script:InGitWorkTree = $false
    }
}

# Load the machine-specific list.
$patterns = New-Object System.Collections.Generic.List[object]
foreach ($entry in $BuiltInDenylist) {
    $patterns.Add([pscustomobject]@{ Pattern = $entry; Source = 'built-in' })
}

if (Test-Path -LiteralPath $DenylistPath) {
    try {
        $lines = Get-Content -LiteralPath $DenylistPath -ErrorAction Stop
    }
    catch {
        Stop-Scan "denylist exists but cannot be read: $DenylistPath -- $($_.Exception.Message)"
    }

    foreach ($line in $lines) {
        $trimmed = $line.Trim()
        if (-not $trimmed) { continue }
        if ($trimmed.StartsWith('#')) { continue }
        $patterns.Add([pscustomobject]@{ Pattern = $trimmed; Source = 'denylist' })
    }
}
elseif ($denylistWasSpecified) {
    # The exact fail-open this script used to have: the operator configured a denylist, the path
    # was wrong, and the scan reported PASS off the built-in list alone.
    Stop-Scan @"
no denylist at the path given with -DenylistPath: $DenylistPath

  A denylist path was supplied explicitly, so it must exist. Falling back to the built-in list
  would silently ignore the configuration the caller asked for.
"@
}
elseif ($RequireDenylist) {
    Stop-Scan @"
denylist required but missing: $DenylistPath

  -RequireDenylist was passed, so the machine-specific list must exist. Create it with:

      Copy-Item tools\privacy-denylist.example.txt tools\privacy-denylist.txt
"@
}
else {
    Write-Host ''
    Write-Host "check-privacy: WARNING -- no denylist at $DenylistPath"
    Write-Host 'check-privacy: WARNING -- scanning with the built-in patterns only. Copy'
    Write-Host 'check-privacy: WARNING -- tools/privacy-denylist.example.txt to tools/privacy-denylist.txt,'
    Write-Host 'check-privacy: WARNING -- or pass -RequireDenylist to make this an error.'
    Write-Host ''
}

# A denylist with no active patterns means the check would pass everything - refuse to run.
if ($patterns.Count -eq 0) {
    Stop-Scan 'no active denylist patterns; refusing to report success.'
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
        Stop-Scan "invalid denylist pattern '$($p.Pattern)' from $($p.Source): $($_.Exception.Message)"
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
    Stop-Scan "cannot enumerate $Path -- $($_.Exception.Message)"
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
                $matched = $null
                foreach ($m in $r.Regex.Matches($line)) {
                    if (Test-AllowedIdCode -Match $m.Value) { continue }

                    $filter = $null
                    if ($MatchFilters.ContainsKey($r.Text)) { $filter = $MatchFilters[$r.Text] }
                    if ($filter -and (& $filter -Line $line -Match $m.Value)) { continue }

                    $matched = $m.Value
                    break
                }

                if (-not $matched) { continue }

                $relative = [System.IO.Path]::GetRelativePath($Path, $file.FullName)
                $hits.Add(("{0}:{1}: [{2}] {3}" -f $relative, $lineNumber, $r.Source, $line.Trim()))
                break
            }

            if ($hits.Count -ge 200) { break }
        }
    }
    catch {
        Stop-Scan "cannot read $($file.FullName) -- $($_.Exception.Message)"
    }

    if ($hits.Count -ge 200) {
        $hits.Add('... stopping after 200 hits')
        break
    }
}

# An empty or mis-rooted scan is a broken scan, not a clean tree.
if ($scanned -lt $MinimumScannedFiles) {
    Stop-Scan @"
only $scanned file(s) scanned, below the $MinimumScannedFiles-file floor

  A scan this small almost always means the scan root no longer covers the tree, or the exclusion
  rules grew too wide. A PASS from it would be meaningless, so it is reported as a failure.
"@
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
