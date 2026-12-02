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
      - the built-in list cannot be removed without editing this script;
      - exclusions match whole directory names and are never applied to a file name by prefix, so
        outline.md, output-notes.md and everything under output/ or outreach/ is scanned.

    Git history is out of scope by design: this checks the working tree only. A secret that was
    committed and then removed still has to be rotated, and this script will not tell you it is
    gone - which is also why a 40-hex value is not excused merely for being an object id. See the
    note above Test-FullHexIsBenign.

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

# Directories that are never scanned, matched by whole name only: VCS metadata, vendored binaries and
# build output. Matching is exact on purpose. A prefix rule ("any segment starting with out") was the
# previous behaviour and it silently skipped output/, outreach/ and even outline.md - a fail-open,
# because the exclusion was applied to the file name too.
#
# The wildcard entries in .gitignore (out*/, deploy*/) are a .gitignore convenience for scratch
# folders this project does not create. Scanning a few extra scratch directories is harmless; not
# scanning a real one is not, so the narrower list wins.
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
# pattern text, so a pattern can never silently inherit another pattern's exemptions.
#
# Every filter is consulted per match and decides from a window around that match only - never from
# the whole line. A line-level test let any one context word anywhere on the line exempt every
# 40-hex value on it, so "db_password = <token>  # commit after rotating" passed as a benign commit
# id. The window is what makes "one benign match cannot mask a real one beside it" true.
# ---------------------------------------------------------------------------------------------

# Linux mount roots that are documented placeholders rather than a real host path. Compared as
# whole strings on purpose: a substring test would exempt /mnt/media-nas and /mnt/mediaevil2 too,
# which is the opposite of what this rule is for.
$AllowedMountRoots = @(
    '/mnt/media'
    '/mnt/mediaevil'
)

# How many characters on each side of a 40-hex match are examined for context. Wide enough to catch
# "sha256: <hex>" and "git rev-parse <hex>", narrow enough that an unrelated word later on the same
# line cannot reach the match.
$FullHexContextWindow = 40

# Shapes that declare what a 40-hex value *is*. Both are anchored to the hex value by structure, not
# merely present on the same line:
#
#   - a digest algorithm (or etag/checksum/digest) immediately followed by the value,
#     e.g. "sha256: <hex>" / "etag=<hex>" / "<hex> (sha256)";
#   - a git command whose output is the value, e.g. "git rev-parse <hex>".
#
# High-frequency bare words that used to live here (commit, etag, digest, integrity, checksum,
# "tree id") are gone as free-floating context. Any normal document mentions them, so one of them
# anywhere on the line was enough to whitelist a real secret. A bare algorithm name is likewise not
# enough: "sha <hex>" is exactly the shape of a leaked digest and has to fail. Only a name *bound to
# the value* by an assignment is a declaration.
#
# The git form is the opposite rule: the command *binds* the value, so no assignment may appear
# between them. The window used to be "any 32 characters after the subcommand", which also admitted
# an assignment: "git log db_password = <hex>" was exempted because the gap was merely short, and a
# real secret written after a git command is still a real secret. The window is now built from what
# a git invocation may actually contain - option tokens (--verify, -1, --format=%H) and ref
# arguments - and an "=" is allowed only inside a --opt=value pair, where it belongs to the option.
# A bare assignment therefore cannot sit between the subcommand and the value, while
# "git rev-parse --verify <hex>" and "git log -1 <hex>" stay exempt.
$FullHexContextExempt = @(
    '(?i)\b(?:md5|sha-?1|sha-?256|sha-?384|sha-?512|blake2b?|crc-?32|etag|checksum|digest)\)?\s*[:=]\s*$'
    '(?i)\bgit\s+(?:show|log|rev-parse|cat-file|rev-list)\b(?:\s+(?:--(?:[\w./%~^@:-]+(?:=[\w./%~^@:-]+)?)?|-[0-9a-zA-Z][\w./%~^@:-]*|[0-9a-f]{7,40}))*\s+$'
)

# The same declaration written after the value, and only in the parenthesised form: "<hex> (sha256)".
# A bare trailing word is not enough - "<token> sha256" must fail, because the word may simply be
# the next thing the author wrote.
$FullHexContextExemptAfter = @(
    '(?i)^\s*\((?:md5|sha-?1|sha-?256|sha-?384|sha-?512|blake2b?|crc-?32)\)'
)

$MatchFilters = @{
    '/mnt/[A-Za-z0-9._-]*[A-Za-z0-9_-]' = {
        param($Line, $Match, $Index)
        $AllowedMountRoots -contains $Match
    }

    '\b[0-9a-f]{40,}\b' = {
        param($Line, $Match, $Index)
        Test-FullHexIsBenign -Line $Line -Match $Match -Index $Index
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

    $fileName = $segments[-1]
    $directorySegments = @()
    if ($segments.Length -gt 1) {
        $directorySegments = $segments[0..($segments.Length - 2)]
    }

    # Any directory segment named like build output or VCS metadata excludes the file. Whole-name
    # match only: a directory called output/ or outreach/ is ordinary source and stays in scope.
    foreach ($segment in $directorySegments) {
        if ($ExcludedDirectories -contains $segment) { return $true }
    }

    if ($ExcludedFileNames -contains $fileName) { return $true }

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

# Is this 40-hex match known-benign? Context is taken from a window around the match, never from
# the whole line: two 40-hex values on one line are judged independently, so a benign one cannot
# mask a real one beside it.
#
# There is deliberately no "the value exists as a git object" exemption. `git cat-file -e` answers
# "is this id in the object database", which is equally true for unreachable objects: history the
# author deleted, rewrote or force-pushed away still answers yes, so a secret from a dropped commit
# was exempted forever. Only reachable objects are published history, and checking that costs a full
# `git rev-list --all --objects` walk on every scan; the exemption bought nothing in practice (the
# tracked tree contains no standalone 40-hex value at all), so it is removed rather than paid for.
# A digest that really is a published git id is still accepted, by the "git rev-parse <hex>" context
# rule above, which says so at the point of use instead of trusting the object database.
function Test-FullHexIsBenign {
    param([string] $Line, [string] $Match, [int] $Index)

    $beforeStart = [Math]::Max(0, $Index - $FullHexContextWindow)
    $beforeLength = $Index - $beforeStart
    $before = $Line.Substring($beforeStart, $beforeLength)

    $afterStart = $Index + $Match.Length
    $afterLength = [Math]::Min($FullHexContextWindow, [Math]::Max(0, $Line.Length - $afterStart))
    $after = $Line.Substring($afterStart, $afterLength)

    foreach ($context in $FullHexContextExempt) {
        if ($before -match $context) { return $true }
    }

    foreach ($context in $FullHexContextExemptAfter) {
        if ($after -match $context) { return $true }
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
    Stop-Scan "scan path not found: $Path"
}
$Path = (Resolve-Path -LiteralPath $Path).ProviderPath

# The caller naming a denylist is an instruction, and an instruction that cannot be followed is an
# error. Only the *default* location may be absent, and then only loudly.
$denylistWasSpecified = $PSBoundParameters.ContainsKey('DenylistPath')
if (-not $DenylistPath) { $DenylistPath = Join-Path $Path 'tools/privacy-denylist.txt' }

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
                    if ($filter -and (& $filter -Line $line -Match $m.Value -Index $m.Index)) { continue }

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
