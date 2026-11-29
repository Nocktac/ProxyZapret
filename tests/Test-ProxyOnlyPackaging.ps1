param()

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$fixture = Join-Path ([IO.Path]::GetTempPath()) ('ProxyOnlyPackaging-' + [guid]::NewGuid().ToString('N'))
$failures = @()
function Assert($condition, [string] $message) {
    if (-not $condition) { throw $message }
}
function Check([string] $name, [scriptblock] $body) {
    try { & $body; Write-Host "PASS: $name" }
    catch { $script:failures += "$name : $_"; Write-Host "FAIL: $name : $_" }
}
function Write-Fixture([string] $relative, [string] $value = 'fixture') {
    $path = Join-Path $fixture $relative
    New-Item -ItemType Directory -Path (Split-Path -Parent $path) -Force | Out-Null
    [IO.File]::WriteAllText($path, $value)
}
function Archive-Files([string] $name) {
    $zip = [IO.Compression.ZipFile]::OpenRead((Join-Path $fixture "release/$name"))
    try { @($zip.Entries | Where-Object { $_.Name } | ForEach-Object { $_.FullName.Replace('\', '/') } | Sort-Object) }
    finally { $zip.Dispose() }
}
function Assert-Files($actual, $expected) {
    Assert (-not (Compare-Object @($expected | Sort-Object) @($actual))) "Unexpected package entries: $($actual -join ', ')"
}
function Build-Count {
    @(Get-Content -LiteralPath (Join-Path $fixture 'app-builds.txt') | Where-Object { $_ }).Count
}
function Archive-Hash([string] $name, [string] $entry) {
    $zip = [IO.Compression.ZipFile]::OpenRead((Join-Path $fixture "release/$name"))
    try {
        $stream = $zip.GetEntry($entry).Open()
        $hash = [Security.Cryptography.SHA256]::Create()
        try { [BitConverter]::ToString($hash.ComputeHash($stream)).Replace('-', '').ToLowerInvariant() }
        finally { $stream.Dispose(); $hash.Dispose() }
    } finally { $zip.Dispose() }
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
try {
    New-Item -ItemType Directory -Path (Join-Path $fixture 'scripts') -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $root 'scripts/Build-DataPackage.ps1'),
        (Join-Path $root 'scripts/Build-Portable.ps1'),
        (Join-Path $root 'scripts/New-UpdateManifest.ps1'),
        (Join-Path $root 'scripts/Publish-GitHubRelease.ps1') -Destination (Join-Path $fixture 'scripts')
    # Only the external application compilation and installer compiler are replaced.
    Write-Fixture 'app-builds.txt' ''
    Write-Fixture 'scripts/Build-ProxyZapret.ps1' @'
param([string] $Version)
$root = Split-Path -Parent $PSScriptRoot
[IO.File]::AppendAllText((Join-Path $root 'app-builds.txt'), "$Version`n")
foreach ($name in @('ProxyZapret.exe', 'ProxyZapret.Updater.exe')) {
    [IO.File]::WriteAllText((Join-Path $root $name), [guid]::NewGuid().ToString())
}
$global:LASTEXITCODE = 0
'@
    Write-Fixture 'scripts/Build-Installer.ps1' @'
param([string] $Version, [switch] $SkipBuild)
if (-not $SkipBuild) { & (Join-Path $PSScriptRoot 'Build-ProxyZapret.ps1') -Version $Version }
$root = Split-Path -Parent $PSScriptRoot
$payload = Join-Path $root 'release/installer-payload'
New-Item -ItemType Directory -Path $payload -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $root 'ProxyZapret.exe'), (Join-Path $root 'ProxyZapret.Updater.exe') -Destination $payload -Force
[IO.File]::WriteAllText((Join-Path $root "release/ProxyZapret-Setup-$Version.exe"), 'fixture')
$global:LASTEXITCODE = 0
'@
    foreach ($file in @('ProxyZapret.exe', 'ProxyZapret.Updater.exe', 'assets/ProxyZapret.ico',
        'core/sing-box.exe', 'core/zapret2/bin/winws.exe', 'core/zapret2/bin/WinDivert64.sys',
        'config/settings.production.json', 'config/settings.example.json', 'config/sample-subscription.json',
        'config/zapret2-hostlist.txt', 'config/zapret2-ipset.txt', 'config/zapret2-telegram-ipset.txt',
        'config/zapret2-whatsapp-ipset.txt', 'config/zapret2-data-revision.txt',
        'config/zapret2-rules-NOTICE.txt', 'config/zapret2-rules-version.txt')) { Write-Fixture $file }
    Write-Fixture 'config/routing-rules.json' '{"rules":[]}'
    Write-Fixture 'release/research/keep.txt' 'research must survive'

    Check 'both packaging entry points expose an optional SkipBuild switch' {
        foreach ($script in @('Build-Installer.ps1', 'Build-Portable.ps1')) {
            $command = Get-Command (Join-Path $root "scripts/$script")
            Assert ($command.Parameters.ContainsKey('SkipBuild')) "$script has no SkipBuild switch"
            Assert ($command.Parameters['SkipBuild'].ParameterType -eq [Management.Automation.SwitchParameter]) "$script SkipBuild is not a switch"
        }
    }
    Check 'data archive contains only routing rules and defaults to 0.5.6' {
        & (Join-Path $fixture 'scripts/Build-DataPackage.ps1') -Version '0.5.6'
        Assert-Files (Archive-Files 'ProxyZapret-Data-0.5.6.zip') @('config/routing-rules.json')
        & (Join-Path $fixture 'scripts/Build-DataPackage.ps1')
        Assert-Files (Archive-Files 'ProxyZapret-Data-0.5.6.zip') @('config/routing-rules.json')
    }
    Check 'portable archive contains only the proxy payload and cleans stale stage files' {
        Write-Fixture 'release/ProxyZapret-Portable-0.5.6/core/zapret2/stale.sys'
        $before = Build-Count
        & (Join-Path $fixture 'scripts/Build-Portable.ps1')
        Assert ((Build-Count) -eq $before + 1) 'Standalone portable packaging must build by default'
        Assert-Files (Archive-Files 'ProxyZapret-Portable-0.5.6.zip') @(
            'ProxyZapret.exe', 'ProxyZapret.Updater.exe', 'ProxyZapret-0.5.6.ico', 'README.txt',
            'core/sing-box.exe', 'config/routing-rules.json', 'config/settings.example.json',
            'config/sample-subscription.json', 'config/settings.local.json')
        Assert ((Get-Content -LiteralPath (Join-Path $fixture 'release/research/keep.txt') -Raw) -eq 'research must survive') 'Research was modified'
    }
    Check 'portable SkipBuild reuses existing root executables without rebuilding' {
        $before = Build-Count
        $global:LASTEXITCODE = 17
        & (Join-Path $fixture 'scripts/Build-Portable.ps1') -SkipBuild
        Assert ((Build-Count) -eq $before) 'SkipBuild compiled the application'
        foreach ($name in @('ProxyZapret.exe', 'ProxyZapret.Updater.exe')) {
            Assert ((Archive-Hash 'ProxyZapret-Portable-0.5.6.zip' $name) -eq (Get-FileHash -LiteralPath (Join-Path $fixture $name) -Algorithm SHA256).Hash.ToLowerInvariant()) "Portable changed $name"
        }
        $global:LASTEXITCODE = 0
    }
    Check 'staging rejects version path traversal before cleanup' {
        foreach ($script in @('Build-DataPackage.ps1', 'Build-Portable.ps1')) {
            $rejected = $false
            try { & (Join-Path $fixture "scripts/$script") -Version '../../research' }
            catch { $rejected = $_.ToString() -match 'Version|validation' }
            Assert $rejected "$script did not reject an unsafe version"
        }
    }
    Check 'staging rejects directory junctions without touching their targets' {
        foreach ($script in @('Build-DataPackage.ps1', 'Build-Portable.ps1')) {
            $kind = if ($script -eq 'Build-DataPackage.ps1') { 'Data' } else { 'Portable' }
            $link = Join-Path $fixture "release/ProxyZapret-$kind-9.9.9"
            New-Item -ItemType Junction -Path $link -Target (Join-Path $fixture 'release/research') | Out-Null
            try {
                $rejected = $false
                try { & (Join-Path $fixture "scripts/$script") -Version '9.9.9' }
                catch { $rejected = $_.ToString() -match 'reparse|junction|unsafe' }
                Assert $rejected "$script accepted a staging junction"
                Assert (Test-Path -LiteralPath (Join-Path $fixture 'release/research/keep.txt')) 'Research target was deleted'
            } finally {
                if ((Test-Path -LiteralPath $link) -and ((Get-Item -LiteralPath $link -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) { [IO.Directory]::Delete($link) }
            }
        }
    }
    Check 'staging rejects nested and release-root junctions' {
        foreach ($script in @('Build-DataPackage.ps1', 'Build-Portable.ps1')) {
            $kind = if ($script -eq 'Build-DataPackage.ps1') { 'Data' } else { 'Portable' }
            $stage = Join-Path $fixture "release/ProxyZapret-$kind-9.9.8"
            New-Item -ItemType Directory -Path $stage -Force | Out-Null
            $link = Join-Path $stage 'research-link'
            New-Item -ItemType Junction -Path $link -Target (Join-Path $fixture 'release/research') | Out-Null
            try {
                $rejected = $false
                try { & (Join-Path $fixture "scripts/$script") -Version '9.9.8' }
                catch { $rejected = $_.ToString() -match 'reparse|junction|unsafe' }
                Assert $rejected "$script accepted a nested junction"
                Assert (Test-Path -LiteralPath (Join-Path $fixture 'release/research/keep.txt')) 'Research target was deleted'
            } finally {
                if ((Test-Path -LiteralPath $link) -and ((Get-Item -LiteralPath $link -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) { [IO.Directory]::Delete($link) }
            }
        }
        $linkedRoot = Join-Path $fixture 'linked-root'
        New-Item -ItemType Directory -Path (Join-Path $linkedRoot 'scripts') -Force | Out-Null
        Copy-Item -Path (Join-Path $fixture 'scripts/*.ps1') -Destination (Join-Path $linkedRoot 'scripts')
        $link = Join-Path $linkedRoot 'release'
        New-Item -ItemType Junction -Path $link -Target (Join-Path $fixture 'release/research') | Out-Null
        try {
            foreach ($script in @('Build-DataPackage.ps1', 'Build-Portable.ps1')) {
                $rejected = $false
                try { & (Join-Path $linkedRoot "scripts/$script") }
                catch { $rejected = $_.ToString() -match 'reparse|junction|unsafe' }
                Assert $rejected "$script accepted a release-root junction"
            }
        } finally { [IO.Directory]::Delete($link) }
    }
    Check 'manifest defaults to version-pinned URLs and retains updater hashes' {
        $command = Get-Command (Join-Path $fixture 'scripts/New-UpdateManifest.ps1')
        Assert (-not ($command.Parameters['DownloadUrl'].Attributes | Where-Object { $_ -is [Management.Automation.ParameterAttribute] -and $_.Mandatory })) 'Release URLs must have pinned defaults'
        & (Join-Path $fixture 'scripts/New-UpdateManifest.ps1')
        $manifest = Get-Content -LiteralPath (Join-Path $fixture 'release/update.json') -Raw | ConvertFrom-Json
        Assert ($manifest.version -eq '0.5.6') 'Wrong manifest version'
        $base = 'https://github.com/Nocktac/ProxyZapret/releases/download/v0.5.6'
        Assert ($manifest.url -eq "$base/ProxyZapret.exe") 'Application URL is not pinned'
        Assert ($manifest.updaterUrl -eq "$base/ProxyZapret.Updater.exe") 'Updater URL is not pinned'
        Assert ($manifest.dataUrl -eq "$base/ProxyZapret-Data-0.5.6.zip") 'Data URL is not pinned'
        foreach ($pair in @(@('sha256', 'ProxyZapret.exe'), @('updaterSha256', 'ProxyZapret.Updater.exe'), @('dataSha256', 'release/ProxyZapret-Data-0.5.6.zip'))) {
            Assert ($manifest.($pair[0]) -eq (Get-FileHash -LiteralPath (Join-Path $fixture $pair[1]) -Algorithm SHA256).Hash.ToLowerInvariant()) "Wrong hash: $($pair[0])"
        }
    }
    Check 'installer file table is a proxy-only allowlist' {
        $iss = Get-Content -LiteralPath (Join-Path $root 'installer/ProxyZapret.iss') -Raw
        $sources = @([regex]::Matches($iss, '(?m)^Source: "([^"]+)"') | ForEach-Object { $_.Groups[1].Value })
        Assert-Files $sources @('..\ProxyZapret.exe', '..\ProxyZapret.Updater.exe', '..\assets\ProxyZapret.ico',
            '..\core\sing-box.exe', '..\config\settings.example.json', '..\config\routing-rules.json',
            '..\config\sample-subscription.json', '..\config\settings.production.json')
    }
    Check 'manifest explicit versions stay pinned and optional sing-box metadata is preserved' {
        & (Join-Path $fixture 'scripts/Build-DataPackage.ps1') -Version '0.5.7'
        $coreZip = Join-Path $fixture 'core.zip'
        Compress-Archive -LiteralPath (Join-Path $fixture 'core/sing-box.exe') -DestinationPath $coreZip
        & (Join-Path $fixture 'scripts/New-UpdateManifest.ps1') -Version '0.5.7' -Output 'release/explicit.json' -CorePackagePath $coreZip -CoreVersion '1.12.0'
        $manifest = Get-Content -LiteralPath (Join-Path $fixture 'release/explicit.json') -Raw | ConvertFrom-Json
        Assert ($manifest.url -eq 'https://github.com/Nocktac/ProxyZapret/releases/download/v0.5.7/ProxyZapret.exe') 'Explicit version URL is wrong'
        Assert ($manifest.core.version -eq '1.12.0' -and $manifest.core.minAppVersion -eq '0.5.7' -and $manifest.core.maxAppVersion -eq '0.5.7') 'Core compatibility metadata was lost'
        Assert ($manifest.core.exeSha256 -eq (Get-FileHash -LiteralPath (Join-Path $fixture 'core/sing-box.exe') -Algorithm SHA256).Hash.ToLowerInvariant()) 'Wrong core executable hash'
        $rejected = $false
        try { & (Join-Path $fixture 'scripts/New-UpdateManifest.ps1') -DownloadUrl 'https://github.com/Nocktac/ProxyZapret/releases/latest/download/ProxyZapret.exe' }
        catch { $rejected = $_.ToString() -match 'pinned' }
        Assert $rejected 'Manifest accepted a moving latest URL'
    }
    Check 'publish orchestration selects only Windows proxy assets with pinned URLs (offline)' {
        function gh { $global:ProxyOnlyPackagingGhArgs = @($args | ForEach-Object { $_ }); $global:LASTEXITCODE = 0 }
        $before = Build-Count
        & (Join-Path $fixture 'scripts/Publish-GitHubRelease.ps1')
        Assert ((Build-Count) -eq $before + 1) 'Publish must compile the application exactly once'
        Assert ($global:ProxyOnlyPackagingGhArgs[0] -eq 'release' -and $global:ProxyOnlyPackagingGhArgs[1] -eq 'create' -and $global:ProxyOnlyPackagingGhArgs[2] -eq 'v0.5.6') 'Wrong release tag'
        Assert ($global:ProxyOnlyPackagingGhArgs -contains '--latest') 'Publish must explicitly mark the default 0.5.6 release as latest'
        Assert ($global:ProxyOnlyPackagingGhArgs -contains '--generate-notes') 'Missing release notes must fall back to autogenerated notes'
        Assert (-not ($global:ProxyOnlyPackagingGhArgs -contains '--notes-file')) 'Missing notes file must not be passed to gh'
        Assert-Files @($global:ProxyOnlyPackagingGhArgs[3..8] | ForEach-Object { Split-Path -Leaf $_ }) @(
            'ProxyZapret.exe', 'ProxyZapret.Updater.exe', 'ProxyZapret-Setup-0.5.6.exe',
            'ProxyZapret-Portable-0.5.6.zip', 'ProxyZapret-Data-0.5.6.zip', 'update.json')
        $manifest = Get-Content -LiteralPath (Join-Path $fixture 'release/update.json') -Raw | ConvertFrom-Json
        Assert ($manifest.url -eq 'https://github.com/Nocktac/ProxyZapret/releases/download/v0.5.6/ProxyZapret.exe') 'Publish used an unpinned URL'
        foreach ($pair in @(@('ProxyZapret.exe', 'sha256'), @('ProxyZapret.Updater.exe', 'updaterSha256'))) {
            $name = $pair[0]
            $rootHash = (Get-FileHash -LiteralPath (Join-Path $fixture $name) -Algorithm SHA256).Hash.ToLowerInvariant()
            Assert ((Get-FileHash -LiteralPath (Join-Path $fixture "release/installer-payload/$name") -Algorithm SHA256).Hash.ToLowerInvariant() -eq $rootHash) "Installer used a different $name"
            Assert ((Archive-Hash 'ProxyZapret-Portable-0.5.6.zip' $name) -eq $rootHash) "Portable used a different $name"
            Assert ($manifest.($pair[1]) -eq $rootHash) "Manifest used a different $name"
        }
    }
    Check 'publish uses version-specific release notes when present (offline)' {
        Write-Fixture 'docs/releases/0.5.6.md' '# ProxyZapret 0.5.6'
        function gh { $global:ProxyOnlyPackagingGhArgs = @($args | ForEach-Object { $_ }); $global:LASTEXITCODE = 0 }
        & (Join-Path $fixture 'scripts/Publish-GitHubRelease.ps1')
        $notesIndex = [Array]::IndexOf($global:ProxyOnlyPackagingGhArgs, '--notes-file')
        Assert ($notesIndex -ge 0) 'Existing release notes were not selected'
        Assert ($global:ProxyOnlyPackagingGhArgs[$notesIndex + 1] -eq (Join-Path $fixture 'docs/releases/0.5.6.md')) 'Wrong release notes path'
        Assert (-not ($global:ProxyOnlyPackagingGhArgs -contains '--generate-notes')) 'Explicit release notes must replace autogenerated notes'
        Assert ($global:ProxyOnlyPackagingGhArgs -contains '--latest') 'Explicit notes must retain latest designation'
    }
} finally {
    Remove-Variable -Name ProxyOnlyPackagingGhArgs -Scope Global -ErrorAction SilentlyContinue
    $safeRoot = [IO.Path]::GetFullPath($fixture)
    $tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\') + '\'
    if (-not $safeRoot.StartsWith($tempRoot, [StringComparison]::OrdinalIgnoreCase) -or
        (Split-Path -Leaf $safeRoot) -notmatch '^ProxyOnlyPackaging-[a-f0-9]{32}$') { throw 'Unsafe fixture cleanup path' }
    if (Test-Path -LiteralPath $safeRoot) { Remove-Item -LiteralPath $safeRoot -Recurse -Force }
}
if ($failures.Count) { throw ($failures -join "`n") }
Write-Host 'Proxy-only packaging tests passed (no compilation or publication).'
