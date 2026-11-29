param(
    [ValidatePattern('^\d+\.\d+\.\d+$')][string] $Version = '0.5.6',
    [switch] $SkipBuild
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$release = Join-Path $root 'release'
$stage = Join-Path $release "ProxyZapret-Portable-$Version"
$archive = Join-Path $release "ProxyZapret-Portable-$Version.zip"
$productionSettings = Join-Path $root 'config\settings.production.json'
$productionSettingsExample = Join-Path $root 'config\settings.production.example.json'

# Only this release's named staging directory may be recursively removed.
$release = [IO.Path]::GetFullPath($release)
$stage = [IO.Path]::GetFullPath($stage)
if (-not [string]::Equals((Split-Path -Parent $stage), $release, [StringComparison]::OrdinalIgnoreCase) -or
    (Split-Path -Leaf $stage) -ne "ProxyZapret-Portable-$Version") {
    throw "Unsafe staging path: $stage"
}
foreach ($path in @($release, $stage, $archive)) {
    if (Test-Path -LiteralPath $path) {
        $item = Get-Item -LiteralPath $path -Force
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Unsafe reparse point in release path: $path"
        }
    }
}
if (Test-Path -LiteralPath $stage) {
    $resolvedStage = (Resolve-Path -LiteralPath $stage).ProviderPath
    if (-not [string]::Equals($resolvedStage, $stage, [StringComparison]::OrdinalIgnoreCase) -or
        (Get-ChildItem -LiteralPath $stage -Recurse -Force | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint })) {
        throw "Unsafe staging directory or nested reparse point: $stage"
    }
}
if (-not (Test-Path $productionSettings)) {
    Copy-Item -LiteralPath $productionSettingsExample -Destination $productionSettings
    throw "Created $productionSettings. Configure subscriptionUrl before building portable package."
}

if (-not $SkipBuild) {
    & (Join-Path $PSScriptRoot 'Build-ProxyZapret.ps1') -Version $Version
    if ($LASTEXITCODE -ne 0) {
        throw 'Application build failed.'
    }
}

if (Test-Path $stage) {
    Remove-Item -LiteralPath $stage -Recurse -Force
}
New-Item -ItemType Directory -Path $stage, (Join-Path $stage 'core'), (Join-Path $stage 'config') -Force | Out-Null

Copy-Item -LiteralPath (Join-Path $root 'ProxyZapret.exe') -Destination $stage
Copy-Item -LiteralPath (Join-Path $root 'ProxyZapret.Updater.exe') -Destination $stage
Copy-Item -LiteralPath (Join-Path $root 'assets\ProxyZapret.ico') -Destination (Join-Path $stage "ProxyZapret-$Version.ico")
Copy-Item -LiteralPath (Join-Path $root 'core\sing-box.exe') -Destination (Join-Path $stage 'core')
Copy-Item -LiteralPath (Join-Path $root 'config\routing-rules.json') -Destination (Join-Path $stage 'config')
Copy-Item -LiteralPath (Join-Path $root 'config\settings.example.json') -Destination (Join-Path $stage 'config')
Copy-Item -LiteralPath (Join-Path $root 'config\sample-subscription.json') -Destination (Join-Path $stage 'config')
Copy-Item -LiteralPath $productionSettings -Destination (Join-Path $stage 'config\settings.local.json')

$readme = @"
ProxyZapret Portable $Version

Run ProxyZapret.exe as administrator.
This portable build stores settings, subscription cache and runtime files in this folder.
Do not delete the config or core folders.
"@
Set-Content -LiteralPath (Join-Path $stage 'README.txt') -Value $readme -Encoding UTF8

if (Test-Path $archive) {
    Remove-Item -LiteralPath $archive -Force
}
Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $archive -CompressionLevel Optimal

Write-Host "Built: $archive"
