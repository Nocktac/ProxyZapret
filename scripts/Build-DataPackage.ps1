param(
    [ValidatePattern('^\d+\.\d+\.\d+$')][string] $Version = '0.5.6'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$release = Join-Path $root 'release'
$stage = Join-Path $release "ProxyZapret-Data-$Version"
$archive = Join-Path $release "ProxyZapret-Data-$Version.zip"

# Only this release's named staging directory may be recursively removed.
$release = [IO.Path]::GetFullPath($release)
$stage = [IO.Path]::GetFullPath($stage)
if (-not [string]::Equals((Split-Path -Parent $stage), $release, [StringComparison]::OrdinalIgnoreCase) -or
    (Split-Path -Leaf $stage) -ne "ProxyZapret-Data-$Version") {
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
if (Test-Path $stage) {
    Remove-Item -LiteralPath $stage -Recurse -Force
}
New-Item -ItemType Directory -Path (Join-Path $stage 'config') -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $root 'config\routing-rules.json') `
    -Destination (Join-Path $stage 'config')

if (Test-Path $archive) {
    Remove-Item -LiteralPath $archive -Force
}
Compress-Archive -Path (Join-Path $stage '*') `
    -DestinationPath $archive -CompressionLevel Optimal

Write-Host "Built: $archive"
