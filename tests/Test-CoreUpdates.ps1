$ErrorActionPreference='Stop'
$root=Split-Path -Parent $PSScriptRoot
$source=Join-Path $root 'app\CoreUpdates.cs'
if(-not (Test-Path $source)){throw 'Core update implementation missing'}
$exe=Join-Path $root 'runtime\CoreUpdatesTests.exe'
$fake=Join-Path $root 'runtime\FakeCoreForUpdates.exe'
& 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe' /nologo /target:exe "/out:$fake" (Join-Path $PSScriptRoot 'FakeCoreForUpdates.cs')
if($LASTEXITCODE -ne 0){throw 'Fake core compilation failed'}
& 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe' /nologo /target:exe /reference:System.IO.Compression.dll /reference:System.IO.Compression.FileSystem.dll /reference:System.Web.Extensions.dll "/out:$exe" $source (Join-Path $PSScriptRoot 'CoreUpdatesTests.cs')
if($LASTEXITCODE -ne 0){throw 'Core update test compilation failed'}
& $exe $fake
if($LASTEXITCODE -ne 0){throw 'Core update regressions failed'}
