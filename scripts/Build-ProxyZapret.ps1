param(
    [string] $Version = '0.5.6'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$compiler = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$output = Join-Path $root 'ProxyZapret.exe'
$updaterOutput = Join-Path $root 'ProxyZapret.Updater.exe'
$icon = Join-Path $root 'assets\ProxyZapret.ico'
$objDir = Join-Path $root 'obj'
$appAssemblyInfo = Join-Path $objDir 'ProxyZapret.AssemblyInfo.cs'
$updaterAssemblyInfo = Join-Path $objDir 'ProxyZapret.Updater.AssemblyInfo.cs'
$buildSecretsSource = Join-Path $objDir 'ProxyZapret.BuildSecrets.cs'
$buildSecretsPath = Join-Path $root 'config\build-secrets.local.json'

if (-not (Test-Path $compiler)) {
    throw "C# compiler is missing: $compiler"
}
if (-not (Test-Path $icon)) {
    & (Join-Path $PSScriptRoot 'New-BrandAssets.ps1')
}
New-Item -ItemType Directory -Force -Path $objDir | Out-Null

$telemetryApiKey = ''
if (Test-Path $buildSecretsPath) {
    $buildSecrets = Get-Content -LiteralPath $buildSecretsPath -Raw | ConvertFrom-Json
    $telemetryApiKey = [string] $buildSecrets.telemetryApiKey
}
$escapedTelemetryApiKey = $telemetryApiKey.Replace('\', '\\').Replace('"', '\"')
$routingRulesSha256 = (Get-FileHash -LiteralPath (Join-Path $root 'config\routing-rules.json') -Algorithm SHA256).Hash.ToLowerInvariant()
@"
namespace ProxyZapret
{
    internal static class BuildSecrets
    {
        public const string TelemetryApiKey = "$escapedTelemetryApiKey";
        public const string RoutingRulesSha256 = "$routingRulesSha256";
    }
}
"@ | Set-Content -LiteralPath $buildSecretsSource -Encoding UTF8

$assemblyVersion = "$Version.0"
@"
using System.Reflection;
[assembly: AssemblyTitle("ProxyZapret")]
[assembly: AssemblyProduct("ProxyZapret")]
[assembly: AssemblyCompany("Nocktac")]
[assembly: AssemblyVersion("$assemblyVersion")]
[assembly: AssemblyFileVersion("$assemblyVersion")]
[assembly: AssemblyInformationalVersion("$Version")]
"@ | Set-Content -LiteralPath $appAssemblyInfo -Encoding UTF8

@"
using System.Reflection;
[assembly: AssemblyTitle("ProxyZapret Updater")]
[assembly: AssemblyProduct("ProxyZapret")]
[assembly: AssemblyCompany("Nocktac")]
[assembly: AssemblyVersion("$assemblyVersion")]
[assembly: AssemblyFileVersion("$assemblyVersion")]
[assembly: AssemblyInformationalVersion("$Version")]
"@ | Set-Content -LiteralPath $updaterAssemblyInfo -Encoding UTF8

& $compiler `
    /nologo `
    /target:winexe `
    /define:PROXY_ONLY `
    /optimize+ `
    /platform:x64 `
    "/win32icon:$icon" `
    "/win32manifest:$root\app\ProxyZapret.exe.manifest" `
    "/reference:System.dll" `
    "/reference:System.Core.dll" `
    "/reference:System.Drawing.dll" `
    "/reference:System.IO.Compression.dll" `
    "/reference:System.IO.Compression.FileSystem.dll" `
    "/reference:System.Web.Extensions.dll" `
    "/reference:System.Windows.Forms.dll" `
    "/out:$output" `
    "$root\app\Program.cs" `
    "$root\app\CoreUpdates.cs" `
    "$root\app\SubscriptionTransport.cs" `
    "$root\app\SelectiveRoutePlan.cs" `
    "$appAssemblyInfo" `
    "$buildSecretsSource"

if ($LASTEXITCODE -ne 0) {
    throw 'ProxyZapret.exe build failed.'
}

& $compiler `
    /nologo `
    /target:winexe `
    /optimize+ `
    /platform:x64 `
    "/win32icon:$icon" `
    "/win32manifest:$root\app\ProxyZapret.Updater.exe.manifest" `
    "/reference:System.dll" `
    "/out:$updaterOutput" `
    "$root\app\Updater.cs" `
    "$updaterAssemblyInfo"

if ($LASTEXITCODE -ne 0) {
    throw 'ProxyZapret.Updater.exe build failed.'
}

Write-Host "Built: $output"
Write-Host "Built: $updaterOutput"
