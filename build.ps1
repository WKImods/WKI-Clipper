#requires -Version 5.1
[CmdletBinding()]
param(
    [string] $FFmpegPath,
    [ValidatePattern('^([A-Fa-f0-9]{64})?$')]
    [string] $ExpectedFFmpegSha256
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$project = Join-Path $root 'WKI_Clipper\WKI_Clipper.csproj'
[xml] $projectXml = Get-Content -LiteralPath $project -Raw
$version = [string] ($projectXml.Project.PropertyGroup.Version | Select-Object -First 1)
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Invalid release version in the project file.' }

$iscc = 'C:\Program Files (x86)\Inno Setup 6\ISCC.exe'
if (-not (Test-Path -LiteralPath $iscc -PathType Leaf)) { throw "Inno Setup not found: $iscc" }

if (-not $FFmpegPath) { $FFmpegPath = (Get-Command ffmpeg.exe -ErrorAction SilentlyContinue).Source }
if (-not $FFmpegPath) {
    $packagePattern = Join-Path $env:LOCALAPPDATA 'Microsoft\WinGet\Packages\Gyan.FFmpeg_Microsoft.Winget.Source_*\ffmpeg-*-full_build\bin\ffmpeg.exe'
    $FFmpegPath = Get-ChildItem -Path $packagePattern -File -ErrorAction SilentlyContinue |
        Sort-Object FullName | Select-Object -First 1 -ExpandProperty FullName
}
if (-not $FFmpegPath) { throw 'Pass -FFmpegPath or install Gyan.FFmpeg.' }
$ffmpeg = (Resolve-Path -LiteralPath $FFmpegPath).Path
$ffHash = (Get-FileHash -LiteralPath $ffmpeg -Algorithm SHA256).Hash
if ($ExpectedFFmpegSha256 -and $ffHash -ne $ExpectedFFmpegSha256) { throw 'FFmpeg SHA256 does not match the expected build.' }
$ffVersionOutput = & $ffmpeg -version
$ffVersion = $ffVersionOutput | Select-Object -First 1
if ($LASTEXITCODE -ne 0 -or -not $ffVersion) { throw 'Could not identify the FFmpeg binary.' }
# The installer ships a GPL ffmpeg: never without its license. Checked before the publish so a bad path fails at once.
$ffBin = Split-Path -Parent $ffmpeg
$ffDistribution = Split-Path -Parent $ffBin
$ffLicense = Join-Path $ffDistribution 'LICENSE'
if ((Split-Path -Leaf $ffBin) -ne 'bin' -or -not (Test-Path -LiteralPath $ffLicense -PathType Leaf)) {
    throw "FFmpeg LICENSE not found: looked for '$ffLicense' (expected layout: <distribution>\LICENSE next to <distribution>\bin\ffmpeg.exe, used ffmpeg: '$ffmpeg')."
}

$publishParent = Join-Path $root '.release-build\package'
New-Item -ItemType Directory -Path $publishParent -Force | Out-Null
$publish = Join-Path $publishParent "$version-$([Guid]::NewGuid().ToString('N'))"
Write-Host "Publishing WKI Clipper $version"
dotnet publish $project -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:DebugType=None -p:DebugSymbols=false -p:EnableCompressionInSingleFile=true `
    -p:MSBuildEnableWorkloadResolver=false -o $publish
if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath (Join-Path $publish 'WKI_Clipper.exe'))) {
    throw 'Self-contained app publish failed.'
}

$ffDest = Join-Path $publish 'Assets\ffmpeg'
New-Item -ItemType Directory -Path $ffDest -Force | Out-Null
Copy-Item -LiteralPath $ffmpeg -Destination (Join-Path $ffDest 'ffmpeg.exe') -Force
Copy-Item -LiteralPath $ffLicense -Destination $ffDest -Force
$ffReadme = Join-Path $ffDistribution 'README.txt'
if (Test-Path -LiteralPath $ffReadme -PathType Leaf) { Copy-Item -LiteralPath $ffReadme -Destination $ffDest -Force }

& $iscc "/DAppVersion=$version" "/DPublishDir=$publish" (Join-Path $root 'installer.iss') /Q
if ($LASTEXITCODE -ne 0) { throw "ISCC failed with exit $LASTEXITCODE" }
$installer = Get-Item -LiteralPath (Join-Path $root "installer_output\WKI_Clipper_Setup_$version.exe")
$setupHash = (Get-FileHash -LiteralPath $installer.FullName -Algorithm SHA256).Hash
Set-Content -LiteralPath ($installer.FullName + '.sha256') -Encoding ascii -Value "$setupHash  $($installer.Name)"
$manifest = [ordered]@{
    version = $version
    installer = $installer.Name
    installerSha256 = $setupHash
    ffmpegVersion = $ffVersion
    ffmpegSha256 = $ffHash
}
$manifest | ConvertTo-Json | Set-Content -LiteralPath ($installer.FullName + '.build.json') -Encoding UTF8
Write-Host "Installer: $($installer.FullName)"
Write-Host "SHA256:    $setupHash"
