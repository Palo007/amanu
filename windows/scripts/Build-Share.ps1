<#
.SYNOPSIS
Builds a copy of Amanu to give to someone else: a portable zip, an installer, or both.

.DESCRIPTION
This is the release recipe for this PC, which has the .NET SDK only in
%USERPROFILE%\.dotnet and no C++ tools. It publishes the app over
artifacts\publish, so the native runtimes that were built elsewhere and live
only there stay in place, and then packs that folder. Build-Release.ps1 is not
used because it rebuilds the native runtimes, which cannot be done here.

The installer is the Velopack Setup.exe. It installs per user into
%LocalAppData%\Amanu, adds a Start menu shortcut and an entry in Apps &
features, and needs no administrator rights.
#>
param(
    [ValidateSet('Both', 'Zip', 'Installer')]
    [string]$Package = 'Both',
    [switch]$SkipTests,
    [switch]$NoSlovakModel
)

$ErrorActionPreference = 'Stop'
$windowsRoot = Split-Path -Parent $PSScriptRoot
$version = (Get-Content -LiteralPath (Join-Path $windowsRoot '..\VERSION') -Raw).Trim()
$publishDirectory = Join-Path $windowsRoot 'artifacts\publish'
$outputDirectory = Join-Path $windowsRoot "artifacts\share\$version"
$toolDirectory = Join-Path $windowsRoot '.tools'

# The dotnet on PATH has runtimes but no SDK, so the user SDK must come first.
$env:DOTNET_ROOT = Join-Path $env:USERPROFILE '.dotnet'
$env:PATH = "$env:DOTNET_ROOT;$env:PATH"
& dotnet --version | Out-Null
if ($LASTEXITCODE -ne 0) { throw "No .NET SDK in $env:DOTNET_ROOT." }

# A running copy locks the files in artifacts\publish, and the publish would fail halfway.
if (Get-Process -Name Amanu -ErrorAction SilentlyContinue) {
    throw 'Amanu is running. Quit it from the tray icon, then run this again.'
}

# These folders cannot be rebuilt on this PC; a package without them records but never transcribes.
foreach ($runtime in 'local-runtime', 'live-runtime') {
    if (-not (Test-Path -LiteralPath (Join-Path $publishDirectory $runtime))) {
        throw "artifacts\publish\$runtime is missing. It cannot be built here; see BUILDING-HERE.md."
    }
}

Write-Host "== Amanu $version =="

if (-not $SkipTests) {
    Write-Host '-- Running tests'
    dotnet test (Join-Path $windowsRoot 'Amanu.Windows.slnx') --configuration Release --verbosity quiet
    if ($LASTEXITCODE -ne 0) { throw 'Tests failed. Nothing was packed.' }
}

Write-Host '-- Publishing the app'
dotnet publish (Join-Path $windowsRoot 'src\Amanu.App\Amanu.App.csproj') `
    --configuration Release --runtime win-x64 --self-contained true `
    --property:Version=$version --output $publishDirectory --verbosity quiet
if ($LASTEXITCODE -ne 0) { throw 'Could not publish the app.' }

if (Test-Path -LiteralPath $outputDirectory) { Remove-Item -LiteralPath $outputDirectory -Recurse -Force }
New-Item -ItemType Directory -Path $outputDirectory | Out-Null
$made = @()

if ($Package -in 'Both', 'Zip') {
    Write-Host '-- Making the portable zip'
    $zipPath = Join-Path $outputDirectory "Amanu-$version-win-x64-portable.zip"
    Compress-Archive -Path (Join-Path $publishDirectory '*') -DestinationPath $zipPath -CompressionLevel Optimal
    $made += $zipPath
}

if ($Package -in 'Both', 'Installer') {
    Write-Host '-- Making the installer'
    if (-not (Test-Path (Join-Path $toolDirectory 'vpk.exe'))) {
        dotnet tool install --tool-path $toolDirectory vpk --version 1.2.0
        if ($LASTEXITCODE -ne 0) { throw 'Could not install the Velopack packer (vpk).' }
    }
    $velopackDirectory = Join-Path $outputDirectory 'velopack'
    & (Join-Path $toolDirectory 'vpk.exe') pack `
        --packId Amanu --packVersion $version --packDir $publishDirectory `
        --mainExe Amanu.exe --packTitle Amanu --packAuthors Amanu `
        --icon (Join-Path $windowsRoot 'src\Amanu.App\Assets\Amanu.ico') `
        --channel stable --runtime win-x64 `
        --releaseNotes (Join-Path $windowsRoot 'RELEASE_NOTES.md') `
        --outputDir $velopackDirectory
    if ($LASTEXITCODE -ne 0) { throw 'Could not make the installer.' }
    # Velopack names it after the channel; a friend needs to see the version instead.
    $setupPath = Join-Path $outputDirectory "Amanu-$version-Setup.exe"
    Copy-Item -LiteralPath (Join-Path $velopackDirectory 'Amanu-stable-Setup.exe') -Destination $setupPath
    $made += $setupPath
}

Write-Host '-- Adding the setup guide'
$guideDirectory = Join-Path $windowsRoot 'guide'
foreach ($name in 'Amanu-Setup-Guide.html', 'Amanu-Setup-Guide.docx', 'Install-SlovakModel.cmd') {
    Copy-Item -LiteralPath (Join-Path $guideDirectory $name) -Destination $outputDirectory
}

# The Slovak model has no public download (see LocalModels.cs), so the converted
# file on this PC travels beside the package rather than inside it: a friend who
# already has it need not download 700 MB again.
$slovakModel = Join-Path $env:LOCALAPPDATA 'Amanu Data\models\parakeet-tdt-0.6b-v3-sk-Q8_0.gguf'
if (-not $NoSlovakModel) {
    if (-not (Test-Path -LiteralPath $slovakModel)) { throw "The Slovak model is not at $slovakModel. Use -NoSlovakModel to build without it." }
    Write-Host '-- Copying the Slovak model'
    Copy-Item -LiteralPath $slovakModel -Destination $outputDirectory
    $made += Join-Path $outputDirectory (Split-Path -Leaf $slovakModel)
}

$checksums = $made | ForEach-Object {
    "$((Get-FileHash -LiteralPath $_ -Algorithm SHA256).Hash.ToLowerInvariant())  $(Split-Path -Leaf $_)"
}
[IO.File]::WriteAllLines((Join-Path $outputDirectory 'SHA256SUMS.txt'), [string[]]$checksums)

Write-Host ''
Write-Host 'Done. Give your friend:'
$made | ForEach-Object { Write-Host "  $_  ($([math]::Round((Get-Item $_).Length / 1MB)) MB)" }
