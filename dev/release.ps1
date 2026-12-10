<#
.SYNOPSIS
    Makes a release of the AssettoServer distribution: new version, changelog, git tag, carrier image built
    locally and pushed to ghcr.io.

.DESCRIPTION

    1. checks: on master, no uncommitted changes to tracked files, not behind origin/master, Docker running, gh token
       of wernersbacher with the scope write:packages (not in -DryRun)
    2. tests: dotnet test of AssettoServer.Tests (Release), also in -DryRun, including the startup smoke test
       (ServerStartupSmokeTests); a failing test stops the release before anything is committed, tagged or built.
       The tests run on the working tree, with -DryRun including its uncommitted changes
    3. version: the newest v* tag bumped by -Bump (the first release is v1.0.0), or -Version. Only tags vX.Y.Z of
       this repository count; keep upstream's tags out of the clone (git config remote.upstream.tagOpt --no-tags).
       The major version is the compatibility promise to consumers of the image, which pin only the major tag (:v1): a release
       whose Steward bridge protocol differs from the previous release's must raise the major version
    4. CHANGELOG.md: the "## Unreleased" section becomes "## vX.Y.Z (date)" and is committed ("Release vX.Y.Z")
    5. annotated tag vX.Y.Z
    6. builds docker/acpitwall/Dockerfile from a clean checkout of the tag (git worktree), so uncommitted changes never
       end up in it; the version goes to MinVer explicitly (VERSION), the commit into the OCI labels (REVISION), the
       Steward bridge protocol is read from StewardAdjudicationBridge.cs (PROTOCOL);
       tags ghcr.io/wernersbacher/acpitwall-assettoserver:vX.Y.Z, the floating major tag :vX and :latest
    7. pushes the image tags, then master and the tag atomically to origin
    8. with -Pin: writes the major tag vX into <consumer checkout>/<version pin file> (not
       committed)



    The gh token needs the scope write:packages, once (gh auth refresh only works on the active account):
        gh auth switch --hostname github.com --user wernersbacher
        gh auth refresh --hostname github.com --scopes write:packages

.PARAMETER Bump
    Which part of the version to raise: patch (default), minor or major.

.PARAMETER Version
    Exact version instead of -Bump, e.g. v1.2.0.

.PARAMETER Pin
    Path to an consumer checkout: after the release its <version pin file> is set to the major
    tag of the new version, e.g. v2 (commit it there yourself). Only needed after a major release.

.PARAMETER DryRun
    Only run the tests, show the version and build the image from HEAD locally (tagged :vX.Y.Z, :vX and :latest);
    no commit, tag, push or pin. Tracked files may have uncommitted changes: the tests see them, the image does not.

.EXAMPLE
    ./dev/release.ps1 -DryRun                                     # local build of the next version
    ./dev/release.ps1                                             # v1.0.0 -> v1.0.1, consumers get it through :v1
    ./dev/release.ps1 -Bump minor                                 # v1.0.1 -> v1.1.0
#>
param(
    [ValidateSet('patch', 'minor', 'major')]
    [string]$Bump = 'patch',
    [string]$Version,
    [string]$Pin,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
$GitHubUser = 'wernersbacher'
$Branch = 'master'
$Image = 'ghcr.io/wernersbacher/acpitwall-assettoserver'
$Platform = 'linux/amd64'
$Dockerfile = 'docker/acpitwall/Dockerfile'
$FirstVersion = 'v1.0.0'
$SemVer = '^v?(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$'

$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

# no named parameters on purpose: PowerShell would take a native flag like "-a" (git tag -a) as an abbreviation of one
function Invoke-Native {
    $Command, $Arguments = $args
    & $Command @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Command $($Arguments -join ' ') failed (exit code $LASTEXITCODE)" }
}

function Step([string]$Text) { Write-Host "==> $Text" -ForegroundColor Cyan }

# release tags vX.Y.Z of this repository, newest first
function Get-ReleaseTags {
    @(git tag --list 'v*' | Where-Object { $_ -match '^v\d+\.\d+\.\d+$' } | Sort-Object { [version]$_.Substring(1) } -Descending)
}

function Get-Protocol([string]$Source) {
    $match = [regex]::Match($Source, 'const string Protocol = "(\d+)"')
    if (-not $match.Success) { throw 'Cannot find the Steward bridge protocol in StewardAdjudicationBridge.cs.' }
    return $match.Groups[1].Value
}

function Get-NextVersion {
    $tags = @(Get-ReleaseTags)
    if ($tags.Count -eq 0) { return $FirstVersion }
    $newest = $tags[0]
    $v = [version]$newest.Substring(1)
    if ($v.Major -lt 1) {
        throw "The newest tag is $newest, an upstream tag: delete upstream's tags from this clone (git tag -d) and set git config remote.upstream.tagOpt --no-tags."
    }
    switch ($Bump) {
        'major' { return "v$($v.Major + 1).0.0" }
        'minor' { return "v$($v.Major).$($v.Minor + 1).0" }
        default { return "v$($v.Major).$($v.Minor).$($v.Build + 1)" }
    }
}

# --- checks ------------------------------------------------------------------------------------------------------
Step 'Checks'
$current = (git rev-parse --abbrev-ref HEAD).Trim()
if ($current -ne $Branch) { throw "Releases are made from $Branch (current branch: $current)." }

$dirty = @(git status --porcelain --untracked-files=no)
if ($dirty.Count -gt 0 -and -not $DryRun) { throw "Tracked files have uncommitted changes: commit or stash them first.`n$($dirty -join "`n")" }

$ahead = 0
if (-not $DryRun) {
    # only the branch: --tags would also fetch upstream's tags if someone pushed them to origin
    Invoke-Native git fetch --quiet --no-tags origin $Branch
    $behind = [int](git rev-list --count "HEAD..origin/$Branch")
    if ($behind -gt 0) { throw "$Branch is $behind commit(s) behind origin/${Branch}: git pull first." }
    $ahead = [int](git rev-list --count "origin/$Branch..HEAD")
}

docker info --format '{{.ServerVersion}}' *> $null
if ($LASTEXITCODE -ne 0) { throw 'Docker is not running.' }

$token = $null
if (-not $DryRun) {
    $token = (gh auth token --user $GitHubUser).Trim()
    if (-not $token) { throw "No gh token for $GitHubUser (gh auth login)." }
    $response = Invoke-WebRequest -Uri 'https://api.github.com/user' -Headers @{ Authorization = "Bearer $token" } -UseBasicParsing
    $scopes = "$($response.Headers['X-OAuth-Scopes'])"
    if ($scopes -notmatch [regex]::Escape('write:packages')) {
        throw "The gh token of $GitHubUser lacks the scope write:packages. Once: gh auth switch --hostname github.com --user $GitHubUser, then gh auth refresh --hostname github.com --scopes write:packages, then switch back"
    }
}

$pinPath = $null
if ($Pin) {
    $pinPath = Join-Path $Pin '<version pin file>'
    if (-not (Test-Path (Split-Path -Parent $pinPath))) { throw "-Pin: $Pin is not an consumer checkout (no <pin folder>)." }
}

# Steward bridge protocol of this build, for the image label (the Dockerfile checks it against the source)
$bridgePath = 'AssettoServer/Server/StewardAdjudicationBridge.cs'
$protocol = Get-Protocol ([IO.File]::ReadAllText((Join-Path $root $bridgePath)))

# --- tests -------------------------------------------------------------------------------------------------------
# before anything is committed, tagged or built; on the working tree, not the clean checkout the image is built from
Step 'Tests'
Invoke-Native dotnet test (Join-Path $root 'AssettoServer.Tests/AssettoServer.Tests.csproj') --configuration Release --nologo --verbosity quiet

# --- version -----------------------------------------------------------------------------------------------------
if ($Version) {
    if ($Version -cnotmatch $SemVer) { throw "Version must look like v1.2.3 (got $Version)." }
    if (-not $Version.StartsWith('v')) { $Version = "v$Version" }
} else {
    $Version = Get-NextVersion
}
if (git tag --list $Version) { throw "Tag $Version exists already." }

# consumers pin only the major tag: within one major version the Steward bridge protocol must not change
$major = $Version.Substring(1).Split('.')[0]
$majorTag = "v$major"
$releaseTags = @(Get-ReleaseTags)
$previous = $releaseTags | Where-Object { $_.Substring(1).Split('.')[0] -eq $major } | Select-Object -First 1
if ($previous) {
    $previousProtocol = Get-Protocol ((Invoke-Native git show "${previous}:$bridgePath") -join "`n")
    if ($previousProtocol -ne $protocol) {
        throw "The Steward bridge protocol changes from $previousProtocol ($previous) to ${protocol}: consumers pinning :$majorTag and would get an incompatible server. Release a new major version (-Bump major)."
    }
}
# :latest only moves forward, not for a release of an older major line
$isNewest = $releaseTags.Count -eq 0 -or [version]$Version.Substring(1) -gt [version]$releaseTags[0].Substring(1)
$imageTags = @("${Image}:$Version", "${Image}:$majorTag")
if ($isNewest) { $imageTags += "${Image}:latest" }

$changelogPath = Join-Path $root 'CHANGELOG.md'
$changelog = [IO.File]::ReadAllText($changelogPath)
$unreleased = [regex]::new('(?m)^## Unreleased[ \t]*(?=\r?$)')
if (-not $unreleased.IsMatch($changelog)) { throw 'CHANGELOG.md has no "## Unreleased" section: describe the release there first.' }
$heading = "## $Version ($(Get-Date -Format 'yyyy-MM-dd'))"

Write-Host ''
Write-Host "Release $Version" -ForegroundColor Green
Write-Host "  image:     $($imageTags -join ', '), $Platform, Steward protocol $protocol"
Write-Host "  changelog: '## Unreleased' becomes '$heading'"
if ($ahead -gt 0) { Write-Host "  pushes:    $ahead local commit(s) of $Branch, plus the release" }
if ($pinPath) { Write-Host "  pin:       $pinPath" }
if ($dirty.Count -gt 0) { Write-Host "  note:      $($dirty.Count) uncommitted change(s) stay local and are not part of the image" }
Write-Host ''

# --- commit + tag ------------------------------------------------------------------------------------------------
$committed = $false
$tagged = $false
$worktree = Join-Path ([IO.Path]::GetTempPath()) "acpitwall-assettoserver-release-$([guid]::NewGuid().ToString('N').Substring(0, 8))"
$released = $false
try {
    if (-not $DryRun) {
        Step 'Changelog'
        $changelog = $unreleased.Replace($changelog, $heading, 1)
        [IO.File]::WriteAllText($changelogPath, $changelog)
        # only CHANGELOG.md, whatever else is staged
        Invoke-Native git commit --quiet -m "Release $Version" -- CHANGELOG.md
        $committed = $true

        Step "Tag $Version"
        Invoke-Native git tag -a $Version -m "the consuming application AssettoServer $Version"
        $tagged = $true
    }

    # --- build ---------------------------------------------------------------------------------------------------
    $ref = if ($DryRun) { 'HEAD' } else { $Version }
    $revision = (Invoke-Native git rev-parse "$ref^{commit}").Trim()
    Step "Build ${Image}:$Version from a clean checkout of $ref ($revision)"
    Invoke-Native git worktree add --quiet --detach $worktree $ref
    $buildArgs = @('build', '--platform', $Platform, '--provenance=false', '--sbom=false',
        '-f', (Join-Path $worktree $Dockerfile),
        '--build-arg', "VERSION=$($Version.Substring(1))", '--build-arg', "REVISION=$revision",
        '--build-arg', "PROTOCOL=$protocol")
    foreach ($tag in $imageTags) { $buildArgs += @('-t', $tag) }
    if ($env:EXTRA_CA_CERT -and (Test-Path $env:EXTRA_CA_CERT)) {
        $buildArgs += @('--secret', "id=ca_cert,src=$env:EXTRA_CA_CERT")
    }
    Invoke-Native docker @buildArgs $worktree

    if ($DryRun) {
        Write-Host ''
        Write-Host "Dry run: built ${Image}:$Version locally; nothing committed, tagged, pushed or pinned." -ForegroundColor Green
        Write-Host "  try it: docker volume create as-try; docker run --rm --read-only --network none --cap-drop ALL -v as-try:/target ${Image}:$Version"
        return
    }

    # --- push image ----------------------------------------------------------------------------------------------
    Step 'Push image'
    $token | docker login ghcr.io --username $GitHubUser --password-stdin
    if ($LASTEXITCODE -ne 0) { throw 'docker login ghcr.io failed.' }
    # the exact version first: the floating tags only move once it is in the registry
    foreach ($tag in $imageTags) { Invoke-Native docker push --quiet $tag }
    $released = $true
} catch {
    if (-not $released -and -not $DryRun) {
        Write-Host "Release failed, undoing the release commit and tag: $_" -ForegroundColor Red
        if ($tagged) { git tag -d $Version | Out-Null }
        if ($committed) { git reset --quiet --keep HEAD~1 }
    }
    throw
} finally {
    if (Test-Path $worktree) { git worktree remove --force $worktree }
}

# --- push git ----------------------------------------------------------------------------------------------------
# From here on the image is in the registry: a failure only needs the command to be repeated.
Step "Push $Branch and tag"
$refs = @($Branch, "refs/tags/$Version")
git push --atomic --no-follow-tags origin @refs
if ($LASTEXITCODE -ne 0) {
    throw "The image is pushed, but git push failed. Repeat: git push --atomic --no-follow-tags origin $($refs -join ' ')"
}

# --- pin in the consumer --------------------------------------------------------------------------------------------
if ($pinPath) {
    Step "Pin $majorTag in the consumer"
    [IO.File]::WriteAllText($pinPath, "$majorTag`n")
    Write-Host "  wrote $pinPath (not committed)"
}

Write-Host ''
Write-Host "Released $Version (also :$majorTag$(if ($isNewest) { ', :latest' }))." -ForegroundColor Green
if ($pinPath) { Write-Host "Commit the pin in the consuming application: git -C $Pin commit -m 'Pin AssettoServer $majorTag' -- <version pin file>" }
