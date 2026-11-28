param(
  [Parameter(Mandatory=$true)][string]$GameDir,
  [switch]$Install,
  [string]$ProxyPath = ''
)

$ErrorActionPreference = 'Stop'
$srcDir = $PSScriptRoot
$csc    = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'

if (-not (Test-Path -LiteralPath $GameDir)) { throw "game dir not found: $GameDir" }
$gameDir = (Resolve-Path -LiteralPath $GameDir).Path

# ---- locate <name>_Data\Managed ----
$managed = Get-ChildItem -LiteralPath $gameDir -Directory -Filter '*_Data' |
           ForEach-Object { Join-Path $_.FullName 'Managed' } |
           Where-Object { Test-Path -LiteralPath (Join-Path $_ 'UnityEngine.CoreModule.dll') } |
           Select-Object -First 1
if (-not $managed) {
  $managed = Get-ChildItem -LiteralPath $gameDir -Directory -Filter '*_Data' |
             ForEach-Object { Join-Path $_.FullName 'Managed' } |
             Where-Object { Test-Path -LiteralPath (Join-Path $_ 'UnityEngine.dll') } |
             Select-Object -First 1
}
if (-not $managed) { throw "no Managed folder with UnityEngine found under $gameDir" }
Write-Host "managed: $managed"

# ---- build ----
$stage = Join-Path $env:TEMP 'unityagent-build'
New-Item -ItemType Directory -Force -Path $stage | Out-Null
Copy-Item -LiteralPath (Join-Path $srcDir 'Entry.cs') -Destination $stage -Force
Copy-Item -LiteralPath (Join-Path $srcDir 'Core.cs')  -Destination $stage -Force

# entry: deliberately references nothing from Unity
$entryOut = Join-Path $stage 'UnityAgent.dll'
& $csc /nologo /target:library /platform:anycpu ('/out:' + $entryOut) (Join-Path $stage 'Entry.cs')
if ($LASTEXITCODE -ne 0) { throw 'entry build failed' }
Write-Host 'entry built'

# core: references the game's own Unity assemblies
$refArgs = @()
foreach ($r in @(
  'UnityEngine.dll','UnityEngine.CoreModule.dll','UnityEngine.UI.dll','UnityEngine.UIModule.dll',
  'UnityEngine.TextRenderingModule.dll','UnityEngine.IMGUIModule.dll','UnityEngine.ImageConversionModule.dll',
  'UnityEngine.ScreenCaptureModule.dll','netstandard.dll'
)) {
  $p = Join-Path $managed $r
  if (Test-Path -LiteralPath $p) { $refArgs += ('/r:' + $p) }
}
$coreOut = Join-Path $stage 'UnityAgent.Core.dll'
& $csc /nologo /target:library /platform:anycpu ('/out:' + $coreOut) @refArgs (Join-Path $stage 'Core.cs')
if ($LASTEXITCODE -ne 0) { throw 'core build failed' }
Write-Host 'core built'

if (-not $Install) {
  Write-Host "built -> $stage"
  return
}

# ---- install ----
if ([string]::IsNullOrEmpty($ProxyPath)) {
  $candidates = @(
    (Join-Path $srcDir 'vendor\winhttp.dll'),
    (Join-Path $gameDir 'winhttp.dll')
  )
  $ProxyPath = $candidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
}
if ([string]::IsNullOrEmpty($ProxyPath) -or -not (Test-Path -LiteralPath $ProxyPath)) {
  throw @"
Doorstop proxy not found.

Put the winhttp.dll from a BepInEx 6 Unity.Mono build into vendor\winhttp.dll,
or pass -ProxyPath <file>. The proxy is only a shim: it reads doorstop_config.ini
and loads target_assembly. Any Doorstop 4 x64 proxy works.
"@
}
$proxyDst = Join-Path $gameDir 'winhttp.dll'
$same = $false
try { $same = ((Resolve-Path -LiteralPath $ProxyPath).Path -eq (Resolve-Path -LiteralPath $proxyDst -ErrorAction SilentlyContinue).Path) } catch { }
if ($same) {
  Write-Host "proxy: already in place"
} else {
  Copy-Item -LiteralPath $ProxyPath -Destination $proxyDst -Force
  Write-Host "proxy: $ProxyPath"
}

@"
[General]
enabled = true
target_assembly = UnityAgent.dll
dll_search_path_override = 

[UnityMono]
debug_enabled = false
debug_address = 127.0.0.1:10000
debug_ibe = false
"@ | Set-Content -LiteralPath (Join-Path $gameDir 'doorstop_config.ini') -Encoding utf8
'4.3.0' | Set-Content -LiteralPath (Join-Path $gameDir '.doorstop_version') -Encoding utf8

Copy-Item -LiteralPath $entryOut -Destination $gameDir -Force
Copy-Item -LiteralPath $coreOut  -Destination $gameDir -Force

$plug = Join-Path $gameDir 'BepInEx\plugins\UnityAgent'
New-Item -ItemType Directory -Force -Path $plug | Out-Null
Write-Host "installed into $gameDir"
Write-Host "command file: $plug\cmd.txt"
