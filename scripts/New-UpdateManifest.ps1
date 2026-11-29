param(
    [ValidatePattern('^\d+\.\d+\.\d+$')][string] $Version = '0.5.6',
    [string] $DownloadUrl = "https://github.com/Nocktac/ProxyZapret/releases/download/v$Version/ProxyZapret.exe",
    [string] $UpdaterDownloadUrl = "https://github.com/Nocktac/ProxyZapret/releases/download/v$Version/ProxyZapret.Updater.exe",
    [string] $DataDownloadUrl = "https://github.com/Nocktac/ProxyZapret/releases/download/v$Version/ProxyZapret-Data-$Version.zip",
    [string] $Output = '.\release\update.json',
    [string] $CorePackagePath,
    [string] $CoreVersion,
    [string] $CoreMinAppVersion,
    [string] $CoreMaxAppVersion
)

$ErrorActionPreference = 'Stop'
foreach ($url in @($DownloadUrl, $UpdaterDownloadUrl, $DataDownloadUrl)) {
    if (-not $url.StartsWith("https://github.com/Nocktac/ProxyZapret/releases/download/v$Version/", [StringComparison]::Ordinal)) {
        throw "Release URL must be pinned to v${Version}: $url"
    }
}
$root = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $root 'ProxyZapret.exe'
$updater = Join-Path $root 'ProxyZapret.Updater.exe'
$data = Join-Path $root "release\ProxyZapret-Data-$Version.zip"
if (-not (Test-Path $exe)) {
    throw "Application binary is missing: $exe"
}
if (-not (Test-Path $updater)) {
    throw "Updater binary is missing: $updater"
}
if (-not (Test-Path $data)) {
    throw "Data package is missing: $data"
}

$outputPath = [IO.Path]::GetFullPath((Join-Path $root $Output))
New-Item -ItemType Directory -Path (Split-Path -Parent $outputPath) -Force | Out-Null

$manifest = [ordered]@{
    version = $Version
    url = $DownloadUrl
    sha256 = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash.ToLowerInvariant()
    updaterUrl = $UpdaterDownloadUrl
    updaterSha256 = (Get-FileHash -LiteralPath $updater -Algorithm SHA256).Hash.ToLowerInvariant()
    dataUrl = $DataDownloadUrl
    dataSha256 = (Get-FileHash -LiteralPath $data -Algorithm SHA256).Hash.ToLowerInvariant()
}
if ($CorePackagePath) {
    if ($CoreVersion -notmatch '^\d+\.\d+\.\d+$') { throw 'Stable CoreVersion is required' }
    if (-not $CoreMinAppVersion) { $CoreMinAppVersion=$Version }
    if (-not $CoreMaxAppVersion) { $CoreMaxAppVersion=$Version }
    if ([version]$CoreMinAppVersion -gt [version]$Version -or [version]$CoreMaxAppVersion -lt [version]$Version) { throw 'Core compatibility range excludes application version' }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip=[IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $CorePackagePath).Path)
    try {
        $entries=@($zip.Entries|Where-Object {$_.FullName -eq 'sing-box.exe' -or $_.FullName.EndsWith('/sing-box.exe')})
        if($entries.Count -ne 1 -or $entries[0].Length -lt 1 -or $entries[0].Length -gt 256MB){throw 'Core archive must contain exactly one bounded sing-box.exe'}
        $stream=$entries[0].Open();$hash=[Security.Cryptography.SHA256]::Create()
        try {$exeHash=[BitConverter]::ToString($hash.ComputeHash($stream)).Replace('-','').ToLowerInvariant()}
        finally {$stream.Dispose();$hash.Dispose()}
    } finally {$zip.Dispose()}
    $manifest.core=[ordered]@{
        version=$CoreVersion
        url="https://github.com/SagerNet/sing-box/releases/download/v$CoreVersion/sing-box-$CoreVersion-windows-amd64.zip"
        sha256=(Get-FileHash -LiteralPath $CorePackagePath -Algorithm SHA256).Hash.ToLowerInvariant()
        exeSha256=$exeHash
        minAppVersion=$CoreMinAppVersion
        maxAppVersion=$CoreMaxAppVersion
    }
}
$json = $manifest | ConvertTo-Json -Depth 4
[IO.File]::WriteAllText($outputPath, $json, (New-Object Text.UTF8Encoding($false)))
Write-Host "Generated: $outputPath"
