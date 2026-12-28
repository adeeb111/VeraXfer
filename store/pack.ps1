# Makes the Microsoft Store package from a package folder that was already built (the one the zip and the installer are made from):
#   out\store\VeraXfer-<version>-win-x64.msix    upload this in Partner Center; Microsoft signs it after review
# Name and Publisher come from Partner Center: Product management > Product identity.
# Needs the Windows SDK. Usage: store\pack.ps1 -Name <Package/Identity/Name> -Version 1.0.0 [-Publisher CN=...] [-Source pkg\VeraXfer]
param(
  [Parameter(Mandatory)][string]$Name,
  [Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version,
  [string]$Publisher = "CN=0FFED5C5-A469-4C68-9855-2168DBCE607F",
  [string]$Source = "pkg\VeraXfer",
  [string]$Out = "out\store"
)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root
foreach ($f in "VeraXfer.exe", "appdoor.dll", "LICENSE.txt") { if (-not (Test-Path (Join-Path $Source $f))) { throw "$Source\$f not found: build the package folder first" } }

$tool = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin" -Directory -Filter "10.*" |
  Sort-Object { [version]$_.Name } -Descending | ForEach-Object { Join-Path $_.FullName "x64" } |
  Where-Object { (Test-Path "$_\makeappx.exe") -and (Test-Path "$_\makepri.exe") } | Select-Object -First 1
if (-not $tool) { throw "makeappx.exe not found: install the Windows SDK" }

New-Item -ItemType Directory -Force $Out | Out-Null
$stage = Join-Path ([IO.Path]::GetTempPath()) ("veraxfer-store-" + [guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory $stage | Out-Null
try {
  $in = Join-Path $stage "pkg"
  Copy-Item $Source $in -Recurse
  Copy-Item "store\images" (Join-Path $in "images") -Recurse
  $manifest = (Get-Content -Raw -Encoding UTF8 "store\Package.appxmanifest").Replace("__NAME__", $Name).Replace("__PUBLISHER__", [Security.SecurityElement]::Escape($Publisher)).Replace("__VERSION__", "$Version.0")
  [IO.File]::WriteAllText((Join-Path $in "AppxManifest.xml"), $manifest, (New-Object Text.UTF8Encoding $false))
  # resources.pri lets Windows pick the right icon size
  $config = Join-Path $stage "pri.xml"
  & "$tool\makepri.exe" createconfig /cf $config /dq en-US /pv 10.0.0 /o | Out-Null
  if ($LASTEXITCODE -ne 0) { throw "makepri createconfig failed" }
  & "$tool\makepri.exe" new /pr $in /cf $config /mn (Join-Path $in "AppxManifest.xml") /of (Join-Path $in "resources.pri") /o | Out-Null
  if ($LASTEXITCODE -ne 0) { throw "makepri new failed" }
  $msix = Join-Path $Out "VeraXfer-$Version-win-x64.msix"
  & "$tool\makeappx.exe" pack /d $in /p $msix /o
  if ($LASTEXITCODE -ne 0) { throw "makeappx pack failed" }
}
finally { Remove-Item -Recurse -Force $stage }
Get-Item $msix | Format-Table Name, Length -AutoSize
