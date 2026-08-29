<#
.SYNOPSIS
    Builds Those Damn Retainers and regenerates the Dalamud repository manifest.

.DESCRIPTION
    Usually you just run this with no arguments:

        .\tools\Update-PluginMaster.ps1

    ...then commit and push. Add -Changelog for a release people need a reason to take.

    Dalamud needs two different JSON files and they are easy to confuse:

      * the PLUGIN manifest  (ThoseDamnRetainers.json) - describes the plugin, and is produced
        by DalamudPackager during the build. Nothing here writes it by hand.

      * the REPOSITORY manifest (pluginmaster.json) - an ARRAY of plugin entries with download
        links attached. This is the file people paste into Dalamud as a custom repository.

    The repo, branch and URLs are baked in below, because getting them wrong produces a manifest
    that looks fine but 404s on install. In particular the download host must be
    raw.githubusercontent.com; the github.com project page has no matching path and will fail.

.PARAMETER Changelog
    What changed in this version. Shown in Dalamud's plugin installer.

    Keep it to plain ASCII. Windows PowerShell mangles non-ASCII punctuation (em dashes, curly
    quotes) passed on the command line, and it lands in the published manifest as mojibake.

.PARAMETER SkipUrlCheck
    Skip the post-write check that the published download link actually resolves.

.EXAMPLE
    .\tools\Update-PluginMaster.ps1

.EXAMPLE
    .\tools\Update-PluginMaster.ps1 -Changelog "Caps market listings at 99, as the sell dialog does."
#>
[CmdletBinding()]
param(
    [string] $Changelog,

    [string] $Owner  = 'wolfricoz',
    [string] $Repo   = 'ThoseDamnRetainers',
    [string] $Branch = 'master',

    [string] $Configuration = 'Release',

    [switch] $SkipUrlCheck
)

$ErrorActionPreference = 'Stop'

# Where files are served from. Must be the raw host, not the project page.
$baseUrl = "https://raw.githubusercontent.com/$Owner/$Repo/$Branch"

# The human-facing page, shown as a clickable link in Dalamud's installer.
$repoUrl = "https://github.com/$Owner/$Repo"

$downloadUrl = "$baseUrl/dist/latest.zip"
$shareUrl    = "$baseUrl/pluginmaster.json"

$repoRoot    = Split-Path -Parent $PSScriptRoot
$projectDir  = Join-Path $repoRoot 'ThoseDamnRetainers'
$projectFile = Join-Path $projectDir 'ThoseDamnRetainers.csproj'
$distDir     = Join-Path $repoRoot 'dist'
$masterPath  = Join-Path $repoRoot 'pluginmaster.json'

$testsFile   = Join-Path $repoRoot 'ThoseDamnRetainers.Tests/ThoseDamnRetainers.Tests.csproj'

# ---------------------------------------------------------------- tests

# These enforce the limits the game's own interface would apply - what may be listed, what may be
# priced - and that nothing reaches the game except through the one checked gateway. Publishing a
# build that fails them is how a listing no player could make ends up on an account.
if (Test-Path $testsFile) {
    Write-Host "Running the safety tests..." -ForegroundColor Cyan
    dotnet run --project $testsFile --nologo -v quiet
    if ($LASTEXITCODE -ne 0) { throw "Tests failed. Nothing was built or packaged." }
}

# ---------------------------------------------------------------- build

# The version people actually receive comes from the compiled assembly, so read the intended one
# up front and check the build agreed with it.
$expectedVersion = ([xml](Get-Content $projectFile -Raw)).Project.PropertyGroup.Version |
    Where-Object { $_ } | Select-Object -First 1

if (-not $expectedVersion) { throw "No <Version> found in $projectFile" }

Write-Host "Building $Configuration ($expectedVersion)..." -ForegroundColor Cyan
dotnet build $projectFile -c $Configuration --no-incremental --nologo -v quiet
if ($LASTEXITCODE -ne 0) { throw "Build failed." }

# Ask MSBuild where the output actually went rather than assuming. The path varies with the
# platform the build resolved to (bin\Release vs bin\x64\Release), and guessing wrong means
# silently packaging a stale zip from a previous build.
$targetDir = (dotnet msbuild $projectFile "-p:Configuration=$Configuration" -getProperty:TargetDir 2>$null | Out-String).Trim()

if (-not $targetDir -or -not (Test-Path $targetDir)) {
    throw "Could not resolve the build output directory (got '$targetDir')."
}

$packagedDir = Join-Path $targetDir 'ThoseDamnRetainers'
$zipSource   = Join-Path $packagedDir 'latest.zip'
$manifestSrc = Join-Path $packagedDir 'ThoseDamnRetainers.json'

if (-not (Test-Path $zipSource))   { throw "DalamudPackager produced no latest.zip at $zipSource" }
if (-not (Test-Path $manifestSrc)) { throw "No plugin manifest at $manifestSrc" }

# ---------------------------------------------------------------- stage

if (-not (Test-Path $distDir)) { New-Item -ItemType Directory -Path $distDir | Out-Null }

Copy-Item $zipSource (Join-Path $distDir 'latest.zip') -Force
Copy-Item $manifestSrc (Join-Path $distDir 'ThoseDamnRetainers.json') -Force

$manifest = Get-Content $manifestSrc -Raw | ConvertFrom-Json

# Publishing a manifest whose version does not match what was compiled means Dalamud never offers
# the update, and the mismatch is invisible until someone reports the bug is still there.
if ($manifest.AssemblyVersion -ne $expectedVersion) {
    throw "Version mismatch: csproj says $expectedVersion but the build produced " +
          "$($manifest.AssemblyVersion). Delete bin\ and obj\ and try again."
}

# ---------------------------------------------------------------- repository entry

# Ordered so the emitted JSON reads sensibly rather than in hashtable order.
$entry = [ordered]@{
    Author                 = $manifest.Author
    Name                   = $manifest.Name
    InternalName           = $manifest.InternalName
    AssemblyVersion        = $manifest.AssemblyVersion
    TestingAssemblyVersion = $manifest.AssemblyVersion
    Description            = $manifest.Description
    Punchline              = $manifest.Punchline
    ApplicableVersion      = $manifest.ApplicableVersion
    DalamudApiLevel        = $manifest.DalamudApiLevel
    Tags                   = $manifest.Tags
    CategoryTags           = $manifest.CategoryTags
    LoadPriority           = $manifest.LoadPriority
    AcceptsFeedback        = $manifest.AcceptsFeedback

    RepoUrl                = $repoUrl

    DownloadLinkInstall    = $downloadUrl
    DownloadLinkUpdate     = $downloadUrl
    DownloadLinkTesting    = $downloadUrl

    IsHide                 = $false
    IsTestingExclusive     = $false
    DownloadCount          = 0
    LastUpdate             = [int][double]::Parse((Get-Date -UFormat %s))
}

if ($Changelog) {
    $entry.Insert(([array]::IndexOf($entry.Keys, 'AcceptsFeedback') + 1), 'Changelog', $Changelog)
}

# Only advertise an icon that actually exists - a broken IconUrl shows as a missing image in the
# installer, which looks worse than no icon at all.
if (Test-Path (Join-Path $distDir 'icon.png')) {
    $entry.Insert(([array]::IndexOf($entry.Keys, 'RepoUrl') + 1), 'IconUrl', "$baseUrl/dist/icon.png")
}

# A repository manifest is always an array, even with a single plugin. Forcing the array shape
# matters: ConvertTo-Json would otherwise emit a bare object and Dalamud would reject the repo.
$json = ConvertTo-Json @($entry) -Depth 10

# PowerShell escapes apostrophes, angle brackets and ampersands as \uXXXX even though they are
# perfectly legal inside a JSON string. Unescaping them only makes the file readable. Control
# characters (below 0x20) are deliberately left escaped, because there the escape is required.
$json = $json -replace '\\/', '/'
$json = [regex]::Replace($json, '\\u([0-9a-fA-F]{4})', {
    param($match)

    $code = [Convert]::ToInt32($match.Groups[1].Value, 16)

    if ($code -lt 0x20 -or $code -eq 0x22 -or $code -eq 0x5C -or $code -gt 0x7E) {
        return $match.Value
    }

    [string][char]$code
})

# Fail loudly rather than publishing a repo file Dalamud cannot parse.
try {
    $null = $json | ConvertFrom-Json
}
catch {
    throw "Generated pluginmaster.json is not valid JSON: $_"
}

[System.IO.File]::WriteAllText($masterPath, $json, (New-Object System.Text.UTF8Encoding($false)))

# ---------------------------------------------------------------- report

Write-Host ""
Write-Host "Wrote $masterPath" -ForegroundColor Green
Write-Host "  version   $($manifest.AssemblyVersion)"
Write-Host "  api level $($manifest.DalamudApiLevel)"
Write-Host "  zip       $([math]::Round((Get-Item $zipSource).Length / 1KB)) KB"
Write-Host ""

# ---------------------------------------------------------------- live check

# The manifest can be perfectly valid and still 404 on install, either because the zip has not
# been pushed or because the download host is wrong. Checking here turns that into a message
# now rather than an error in someone else's plugin installer.
if (-not $SkipUrlCheck) {
    try {
        $head = Invoke-WebRequest -Uri $downloadUrl -Method Head -UseBasicParsing -TimeoutSec 15
        $liveKb = [math]::Round([int]$head.Headers.'Content-Length' / 1KB)
        Write-Host "Download link is live ($liveKb KB published)." -ForegroundColor Green
        Write-Host "Push again to publish the build just made." -ForegroundColor DarkGray
    }
    catch {
        Write-Host "Download link is not reachable yet:" -ForegroundColor Yellow
        Write-Host "  $downloadUrl" -ForegroundColor Yellow
        Write-Host "  Expected if you have not pushed. Commit and push, then re-run to confirm." -ForegroundColor DarkGray
    }
}

Write-Host ""
Write-Host "Commit and push, then share this URL:" -ForegroundColor Cyan
Write-Host "  $shareUrl"
