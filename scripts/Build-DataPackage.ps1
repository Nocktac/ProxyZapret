param(
    [string] $Version = '0.6.0'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$release = Join-Path $root 'release'
$stage = Join-Path $release "ProxyZapret-Data-$Version"
$archive = Join-Path $release "ProxyZapret-Data-$Version.zip"

if (Test-Path $stage) {
    Remove-Item -LiteralPath $stage -Recurse -Force
}
New-Item -ItemType Directory -Path `
    (Join-Path $stage 'core'), `
    (Join-Path $stage 'config') -Force | Out-Null

Copy-Item -LiteralPath (Join-Path $root 'core\zapret2') `
    -Destination (Join-Path $stage 'core') -Recurse
foreach ($name in @(
    'routing-rules.json',
    'zapret2-hostlist.txt',
    'zapret2-telegram-ipset.txt',
    'zapret2-whatsapp-ipset.txt'
)) {
    Copy-Item -LiteralPath (Join-Path $root "config\$name") `
        -Destination (Join-Path $stage 'config')
}

if (Test-Path $archive) {
    Remove-Item -LiteralPath $archive -Force
}
Compress-Archive -Path (Join-Path $stage '*') `
    -DestinationPath $archive -CompressionLevel Optimal

Write-Host "Built: $archive"
