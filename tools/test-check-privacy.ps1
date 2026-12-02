<#
.SYNOPSIS
    Regression tests for tools/check-privacy.ps1.

.DESCRIPTION
    Each case builds a throw-away scan root in the system temp directory, writes the minimum number
    of files the scanner requires, adds the fixture under test, runs the real scanner against that
    root, and asserts the exit code and (where useful) the reported file names. Every root is
    removed afterwards, so the tests are repeatable and never touch the repository.

    The cases are the three fail-open defects found by review, plus the negative controls that keep
    the fixes from turning into over-correction:

      P1-A  40-hex context exemption was line-level, so one benign word anywhere on the line
            exempted every digest on it (B_commit / C_etag / D_digest). Now window-level.
      P1-B  `git cat-file -e` accepted unreachable objects, so a secret from deleted history was
            exempted forever. That exemption is gone.
      P2-C  the `^out` exclusion was applied to the file name too, so output/, outreach/ and
            outline.md were skipped. Exclusion is now a whole-directory-name match.
      N-1   the git-command exemption accepted any 32 characters after the subcommand, so an
            assignment hidden behind one ("git log db_password = <hex>") was exempted. The window
            now admits only option tokens and ref arguments, never a bare assignment.

.PARAMETER KeepArtifacts
    Leave the temp roots in place for inspection instead of deleting them.

.PARAMETER Scanner
    Scanner under test. Defaults to check-privacy.ps1 next to this file. Point it at an exported
    older revision to confirm a regression case actually catches the defect it documents:

        git show <rev>:tools/check-privacy.ps1 > $env:TEMP\old-check-privacy.ps1
        .\tools\test-check-privacy.ps1 -Scanner $env:TEMP\old-check-privacy.ps1

    The N-1 case must fail against the pre-fix scanner and pass against the current one; a case
    that passes on both proves nothing.

.EXAMPLE
    .\tools\test-check-privacy.ps1
#>
[CmdletBinding()]
param(
    [switch] $KeepArtifacts,
    [string] $Scanner
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (-not $Scanner) { $Scanner = Join-Path $PSScriptRoot 'check-privacy.ps1' }
$scanner = $Scanner
if (-not (Test-Path -LiteralPath $scanner)) {
    throw "scanner not found: $scanner"
}

# A token shaped like a real secret: 40 hex characters, i.e. also a valid git SHA-1. Every fixture
# uses a distinct value so a failure message names the file rather than an ambiguous digest.
#
# The values are assembled from 8-character pieces instead of being written out in full. This file
# lives inside the tree that check-privacy.ps1 scans, so a literal 40-hex run here would make the
# repository fail its own check - and adding the test to $ExcludedFileNames would hide a real file
# from the scan, which is the class of bug these tests exist to prevent.
$Token = '3f786850' + 'e387550f' + 'dab836ed' + '7e6dc881' + 'de23001b'
$Token2 = '9ed6322a' + '98ecc36c' + 'd3a2f8bb' + 'b4609ea7' + '713246bb'

# The scanner refuses to PASS on fewer than this many files, so every fixture root is padded.
$Padding = 60

$results = New-Object System.Collections.Generic.List[object]

function New-ScanRoot {
    param([string] $Name)

    $root = Join-Path ([System.IO.Path]::GetTempPath()) ("check-privacy-test-$Name-{0}" -f [guid]::NewGuid().ToString('N').Substring(0, 8))
    New-Item -ItemType Directory -Path $root -Force | Out-Null

    # Padding: plain documentation that must never match, so a fixture's own hit is unambiguous.
    for ($i = 1; $i -le $Padding; $i++) {
        $dir = Join-Path $root ("filler\{0:d2}" -f $i)
        New-Item -ItemType Directory -Path $dir -Force | Out-Null
        Set-Content -LiteralPath (Join-Path $dir 'note.md') -Value "# note $i`nOrdinary documentation text." -Encoding utf8
    }

    return $root
}

function Add-Fixture {
    param([string] $Root, [string] $RelativePath, [string] $Content)

    $full = Join-Path $Root $RelativePath
    $parent = Split-Path -Parent $full
    if (-not (Test-Path -LiteralPath $parent)) {
        New-Item -ItemType Directory -Path $parent -Force | Out-Null
    }

    Set-Content -LiteralPath $full -Value $Content -Encoding utf8
}

function Invoke-Scanner {
    param([string] $Root)

    # The scanner reports through Write-Host, i.e. the information stream (6), which 2>&1 does not
    # capture. Merging every stream keeps the assertions honest and keeps passing runs quiet.
    $output = & $scanner -Path $Root *>&1 | Out-String
    return [pscustomobject]@{ ExitCode = $LASTEXITCODE; Output = $output }
}

function Test-Case {
    param(
        [string] $Name,
        [string] $Root,
        [int] $ExpectedExit,
        [string[]] $ExpectedMentions = @(),
        [string[]] $ForbiddenMentions = @()
    )

    $result = Invoke-Scanner -Root $Root
    $problems = New-Object System.Collections.Generic.List[string]

    if ($result.ExitCode -ne $ExpectedExit) {
        $problems.Add("exit code $($result.ExitCode), expected $ExpectedExit")
    }

    foreach ($mention in $ExpectedMentions) {
        if ($result.Output -notmatch [regex]::Escape($mention)) {
            $problems.Add("output does not mention '$mention'")
        }
    }

    foreach ($mention in $ForbiddenMentions) {
        if ($result.Output -match [regex]::Escape($mention)) {
            $problems.Add("output unexpectedly mentions '$mention'")
        }
    }

    $results.Add([pscustomobject]@{
            Name    = $Name
            Passed  = ($problems.Count -eq 0)
            Problems = $problems
            Output  = $result.Output
        })

    if ($problems.Count -eq 0) {
        Write-Host "  PASS  $Name"
    }
    else {
        Write-Host "  FAIL  $Name"
        foreach ($problem in $problems) { Write-Host "        - $problem" }
        Write-Host '        scanner output:'
        foreach ($line in ($result.Output -split "`r?`n")) {
            if ($line.Trim()) { Write-Host "          | $line" }
        }
    }
}

$roots = New-Object System.Collections.Generic.List[string]

try {
    # -----------------------------------------------------------------------------------------
    Write-Host 'P1-A: 40-hex context exemption is per match, not per line'
    # -----------------------------------------------------------------------------------------

    # The negative control: a bare assignment must always be reported. If this ever passes, the
    # tests below prove nothing.
    $root = New-ScanRoot 'p1a-control'
    $roots.Add($root)
    Add-Fixture $root 'A_control.txt' "db_password = $Token"
    Test-Case -Name 'A_control: bare assignment is reported' -Root $root -ExpectedExit 1 `
        -ExpectedMentions @('A_control.txt')

    # The three shapes that used to be exempted by a single word on the line.
    $root = New-ScanRoot 'p1a-context'
    $roots.Add($root)
    Add-Fixture $root 'B_commit.txt' "db_password = $Token   # commit after rotating"
    Add-Fixture $root 'C_etag.txt' "db_password = $Token   (see etag above)"
    Add-Fixture $root 'D_digest.txt' "prod_token: $Token  # digest of nothing, real token"
    Test-Case -Name 'B_commit / C_etag / D_digest: incidental context words do not exempt' -Root $root `
        -ExpectedExit 1 -ExpectedMentions @('B_commit.txt', 'C_etag.txt', 'D_digest.txt')

    # Two values on one line: the benign one is declared, the real one is not. Reporting only the
    # real one is the whole point of per-match judgement.
    $root = New-ScanRoot 'p1a-sameline'
    $roots.Add($root)
    Add-Fixture $root 'mixed.txt' "md5: $Token  then db_password = $Token2"
    Test-Case -Name 'mixed line: declared digest beside a bare token still fails' -Root $root `
        -ExpectedExit 1 -ExpectedMentions @('mixed.txt')

    # Declared digests must stay usable, otherwise the rule is just noise that gets disabled.
    $root = New-ScanRoot 'p1a-benign'
    $roots.Add($root)
    Add-Fixture $root 'ok_sha256.txt' "artifact sha256: $Token"
    Add-Fixture $root 'ok_md5.txt' "md5 = $Token"
    Add-Fixture $root 'ok_suffix.txt' "$Token (sha-256)"
    Add-Fixture $root 'ok_etag.txt' "etag: $Token"
    Add-Fixture $root 'ok_git.txt' "revision: git rev-parse $Token"
    Test-Case -Name 'declared digests (sha256/md5/suffix/etag/git rev-parse) stay exempt' -Root $root `
        -ExpectedExit 0

    # A bare trailing algorithm word is not a declaration: "<token> sha256" has to fail.
    $root = New-ScanRoot 'p1a-bare-sha'
    $roots.Add($root)
    Add-Fixture $root 'bare.txt' "prod_token: $Token sha256"
    Test-Case -Name 'bare trailing algorithm word does not exempt' -Root $root `
        -ExpectedExit 1 -ExpectedMentions @('bare.txt')

    # -----------------------------------------------------------------------------------------
    Write-Host 'P1-B: an unreachable git object id is not exempt'
    # -----------------------------------------------------------------------------------------

    $root = New-ScanRoot 'p1b-git'
    $roots.Add($root)
    $gitAvailable = $null -ne (Get-Command git -CommandType Application -ErrorAction SilentlyContinue)
    if ($gitAvailable) {
        Push-Location $root
        try {
            & git init -q -b main . 2>&1 | Out-Null
            & git config user.email 'test@example.invalid' 2>&1 | Out-Null
            & git config user.name 'test' 2>&1 | Out-Null
            Set-Content -LiteralPath (Join-Path $root 'secret.txt') -Value 'placeholder for the fixture commit' -Encoding utf8
            & git add -A 2>&1 | Out-Null
            & git commit -q -m 'add fixture' 2>&1 | Out-Null
            $dangling = (& git rev-parse 'HEAD:secret.txt' 2>&1 | Out-String).Trim()

            # Drop every ref, leaving the blob in the object database but unreachable - the state
            # after a force-push or a deleted branch, which is exactly what used to be exempted.
            & git checkout -q --orphan orphan 2>&1 | Out-Null
            & git rm -q -rf --cached . 2>&1 | Out-Null
            & git commit -q -m 'empty root' 2>&1 | Out-Null
            & git branch -D main 2>&1 | Out-Null
            & git update-ref -d refs/heads/main 2>&1 | Out-Null

            & git cat-file -e $dangling 2>&1 | Out-Null
            $stillInObjectDb = ($LASTEXITCODE -eq 0)
        }
        finally {
            Pop-Location
        }

        if (-not $stillInObjectDb) {
            Write-Host '  SKIP  P1-B: git pruned the fixture object, nothing to assert'
        }
        else {
            Add-Fixture $root 'leak.txt' "db_password = $dangling"
            Test-Case -Name 'unreachable object id inside a work tree is reported' -Root $root `
                -ExpectedExit 1 -ExpectedMentions @('leak.txt')
        }
    }
    else {
        Write-Host '  SKIP  P1-B: git is not available'
    }

    # -----------------------------------------------------------------------------------------
    Write-Host 'P2-C: exclusions match whole directory names, never the file name'
    # -----------------------------------------------------------------------------------------

    $root = New-ScanRoot 'p2c-prefix'
    $roots.Add($root)
    Add-Fixture $root 'output/leak.txt' "db_password = $Token"
    Add-Fixture $root 'outreach/leak.txt' "prod_token: $Token"
    Add-Fixture $root 'outline.md' "db_password = $Token"
    Add-Fixture $root 'output-notes.md' "db_password = $Token"
    Add-Fixture $root 'outline.txt' "db_password = $Token"
    Test-Case -Name 'output/ outreach/ outline.md output-notes.md are scanned' -Root $root `
        -ExpectedExit 1 `
        -ExpectedMentions @('output\leak.txt', 'outreach\leak.txt', 'outline.md', 'output-notes.md', 'outline.txt')

    # The build directories themselves stay excluded - the fix must not scan binaries.
    $root = New-ScanRoot 'p2c-excluded'
    $roots.Add($root)
    foreach ($dir in 'out', 'bin', 'obj') {
        Add-Fixture $root "$dir/leak.txt" "db_password = $Token"
    }
    Test-Case -Name 'out/ bin/ obj/ directories stay excluded' -Root $root -ExpectedExit 0

    # -----------------------------------------------------------------------------------------
    Write-Host 'N-1: the git-command window never admits an assignment'
    # -----------------------------------------------------------------------------------------

    # The defect: any 32 characters after the subcommand were accepted, so an assignment fitted in
    # the window and the line was exempted. Every shape here has to be reported, and each one hides
    # the value behind a different spelling of "git <sub> ... = <hex>".
    $root = New-ScanRoot 'n1-git-assign'
    $roots.Add($root)
    Add-Fixture $root 'leak_git_log_assign.txt' "git log db_password = $Token"
    Add-Fixture $root 'leak_git_show_assign.txt' "git show x = $Token"
    Add-Fixture $root 'leak_git_revlist_assign.txt' "git rev-list db_password=$Token"
    Add-Fixture $root 'leak_git_opt_assign.txt' "git log --pretty= = $Token"
    Add-Fixture $root 'leak_git_author_assign.txt' "git log --author=admin secret_key = $Token"
    Test-Case -Name 'git subcommand followed by an assignment is reported' -Root $root `
        -ExpectedExit 1 `
        -ExpectedMentions @(
            'leak_git_log_assign.txt'
            'leak_git_show_assign.txt'
            'leak_git_revlist_assign.txt'
            'leak_git_opt_assign.txt'
            'leak_git_author_assign.txt'
        )

    # The other half of the rule: a genuine git invocation still binds its value and stays exempt,
    # including option forms. Tightening the window must not turn normal usage into a hit.
    $root = New-ScanRoot 'n1-git-benign'
    $roots.Add($root)
    Add-Fixture $root 'ok_git_plain.txt' "revision: git rev-parse $Token"
    Add-Fixture $root 'ok_git_verify.txt' "git rev-parse --verify $Token"
    Add-Fixture $root 'ok_git_log_one.txt' "git log -1 $Token"
    Add-Fixture $root 'ok_git_catfile.txt' "git cat-file -p $Token"
    Add-Fixture $root 'ok_git_format.txt' "git log --format=%H $Token"
    Add-Fixture $root 'ok_git_revlist.txt' "git rev-list --all --objects $Token"
    Add-Fixture $root 'ok_git_show.txt' "git show --stat $Token"
    Add-Fixture $root 'ok_sha256.txt' "sha256: $Token"
    Add-Fixture $root 'ok_md5.txt' "md5 = $Token"
    Add-Fixture $root 'ok_etag.txt' "etag: $Token"
    Add-Fixture $root 'ok_suffix.txt' "$Token (sha256)"
    Test-Case -Name 'git rev-parse/rev-parse --verify/log -1 and digest shapes stay exempt' -Root $root `
        -ExpectedExit 0
}
finally {
    if ($KeepArtifacts) {
        Write-Host ''
        Write-Host "artifacts kept: $($roots -join ', ')"
    }
    else {
        foreach ($root in $roots) {
            if (Test-Path -LiteralPath $root) {
                Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
            }
        }
    }
}

# ---------------------------------------------------------------------------------------------
Write-Host ''
$failed = @($results | Where-Object { -not $_.Passed })
Write-Host ("test-check-privacy: {0} case(s), {1} passed, {2} failed" -f $results.Count, ($results.Count - $failed.Count), $failed.Count)

if ($failed.Count -gt 0) {
    exit 1
}

exit 0
