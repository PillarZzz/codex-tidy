[CmdletBinding()]
param([switch]$Test, [switch]$TestCodex, [string]$Preview)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$fx = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
if (!(Test-Path -LiteralPath "$fx\csc.exe")) { $fx = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319' }
$out = Join-Path $root 'dist'
$null = New-Item -ItemType Directory -Force -Path $out
# All application references come from the .NET Framework. Ignore stale native SDK LIB search paths.
$argsBase = @('/nologo','/nowarn:1668','/optimize+','/utf8output','/codepage:65001','/platform:anycpu',
    "/r:$fx\System.Core.dll", "/r:$fx\System.Web.Extensions.dll", "/r:$fx\System.Xaml.dll", "/r:$fx\System.Windows.Forms.dll",
    "/r:$fx\WPF\WindowsBase.dll", "/r:$fx\WPF\PresentationCore.dll", "/r:$fx\WPF\PresentationFramework.dll",
    "/resource:$root\src\Window.xaml,CodexTidy.Window.xaml",
    "/resource:$root\assets\app.ico,CodexTidy.app.ico", "/win32icon:$root\assets\app.ico",
    "/win32manifest:$root\src\app.manifest")
$sources = @(Get-ChildItem -LiteralPath "$root\src" -Filter '*.cs' | ForEach-Object FullName)
& "$fx\csc.exe" @argsBase /target:winexe /main:CodexTidy.Program "/out:$out\CodexTidy.exe" @sources
if ($LASTEXITCODE) { throw 'Application build failed.' }
Write-Output "$out\CodexTidy.exe"
if ($Test -or $TestCodex -or $Preview) {
    $obj = Join-Path $root 'obj'
    $null = New-Item -ItemType Directory -Force -Path $obj
    & "$fx\csc.exe" @argsBase /target:exe /debug:pdbonly /main:CodexTidy.Checks "/out:$obj\Checks.exe" "/resource:$root\tests\fixtures\rollout.jsonl.zst,CodexTidy.TestRollout.zst" @sources "$root\tests\Checks.cs"
    if ($LASTEXITCODE) { throw 'Test build failed.' }
    if ($Preview) { & "$obj\Checks.exe" --preview $Preview } else { & "$obj\Checks.exe" }
    if ($LASTEXITCODE) { throw 'Checks failed.' }
    if ($TestCodex) {
        & "$obj\Checks.exe" --codex-integration
        if ($LASTEXITCODE) { throw 'Local Codex integration checks failed.' }
    }
}
