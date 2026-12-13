param([string] $Version = '0.5.6')
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$compiler = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$runtime = Join-Path $root 'runtime'
New-Item -ItemType Directory -Path $runtime -Force | Out-Null
foreach ($name in @('SubscriptionEndpointTests', 'ProxyOnlyReleaseTests', 'CoreProcessLifetimeTests')) {
    $exe = Join-Path $runtime "$name.exe"
    & $compiler /nologo "/out:$exe" (Join-Path $PSScriptRoot "$name.cs")
    if ($LASTEXITCODE -ne 0) { throw "$name compilation failed" }
    if ($name -eq 'ProxyOnlyReleaseTests') { & $exe (Join-Path $root 'ProxyZapret.exe') $Version }
    else { & $exe (Join-Path $root 'ProxyZapret.exe') }
    if ($LASTEXITCODE -ne 0) { throw "$name failed" }
}
$regression = Join-Path $runtime 'SubscriptionRegressionTests.exe'
$sources = @('app/Program.cs', 'app/CoreUpdates.cs', 'app/SelectiveRoutePlan.cs',
    'app/SubscriptionTransport.cs', 'obj/ProxyZapret.BuildSecrets.cs', 'tests/SubscriptionRegressionTests.cs') |
    ForEach-Object { Join-Path $root $_ }
& $compiler /nologo /define:PROXY_ONLY /target:exe /main:ProxyZapret.SubscriptionRegressionTests `
    /reference:System.Core.dll /reference:System.Drawing.dll /reference:System.IO.Compression.dll `
    /reference:System.IO.Compression.FileSystem.dll /reference:System.Web.Extensions.dll `
    /reference:System.Windows.Forms.dll "/out:$regression" $sources
if ($LASTEXITCODE -ne 0) { throw 'Subscription regression compilation failed' }
& $regression
if ($LASTEXITCODE -ne 0) { throw 'Subscription regressions failed' }
& (Join-Path $PSScriptRoot 'Test-CoreUpdates.ps1')
& (Join-Path $PSScriptRoot 'Test-ProxyOnlyPackaging.ps1')
Write-Host 'Proxy release checks passed. No live tunnel was started.'
