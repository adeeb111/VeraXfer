<#
Makes the release files on the owner's PC from a VeraXfer that is already published: the package folder, the zip, the
setup and their SHA-256 list, all signed when -Thumbprint is given. The package is the one ci.yml's "Package" step makes:
a change there belongs here too. Windows PowerShell 5.1. Stops at the first error.

  dotnet publish src\Veraxfer.App\Veraxfer.App.csproj -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -o out\app
  powershell -ExecutionPolicy Bypass -File tools\package.ps1 -Published out\app -Sbom <sbom.json> -Thumbprint <certificate SHA-1>

The order matters, because signing changes the files: sign the programs, then list their SHA-256, then zip, then the setup.
The certificate's own software asks for its PIN. It is never typed, kept or shown here, and neither is whose certificate it is.
#>
[CmdletBinding()]
param(
    # The folder "dotnet publish" wrote.
    [Parameter(Mandatory = $true)][string]$Published,
    # The certificate's SHA-1 thumbprint, in this Windows account's store. Left out: nothing is signed.
    [string]$Thumbprint,
    # The CycloneDX list of what is inside (sbom.json), from the CI run or made with dotnet-CycloneDX.
    [string]$Sbom,
    # Go on without sbom.json in the package.
    [switch]$NoSbom,
    [string]$TimestampUrl = 'http://time.certum.pl'
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2

$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path.TrimEnd('\')
$from = (Resolve-Path -LiteralPath $Published).Path.TrimEnd('\')
$pkg = Join-Path $root 'pkg\VeraXfer'
$setupDir = Join-Path $root 'out\setup'
$release = Join-Path $root 'out\release'
$text = New-Object System.Text.UTF8Encoding $false

function Get-Sha([string]$Path) { (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLower() }

# Empties a folder of ours by making it anew. Never through a link, which could lead somewhere else.
function Reset-Folder([string]$Path) {
    if (Test-Path -LiteralPath $Path) {
        $links = @(Get-Item -LiteralPath $Path -Force) + @(Get-ChildItem -LiteralPath $Path -Recurse -Force) |
            Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint }
        if ($links) { throw "$Path holds a link. Empty it by hand first." }
        Remove-Item -LiteralPath $Path -Recurse -Force -Confirm:$false
    }
    New-Item -ItemType Directory -Force -Path $Path | Out-Null
}

# ---- what is needed, before anything is made
$props = [IO.File]::ReadAllText((Join-Path $root 'Directory.Build.props'))
if ($props -notmatch '<Version>([0-9]+\.[0-9]+\.[0-9]+)</Version>') { throw 'No version in Directory.Build.props' }
$version = $Matches[1]
foreach ($m in 'manifest.json', 'manifest.firefox.json') {
    $v = (Get-Content -LiteralPath (Join-Path $root "browser-extension\$m") -Raw | ConvertFrom-Json).version
    if ($v -ne $version) { throw "browser-extension\$m says $v, the release is $version" }
}
foreach ($f in 'VeraXfer.exe', 'appdoor.dll', 'LICENSE-AppDoor.txt') {
    if (-not (Test-Path -LiteralPath (Join-Path $from $f))) { throw "The published folder has no $f" }
}
foreach ($folder in $pkg, $setupDir, $release) {
    if (($from + '\').StartsWith($folder + '\', [StringComparison]::OrdinalIgnoreCase)) { throw "Publish to another folder: $folder is emptied here." }
}
$built = (Get-Item -LiteralPath (Join-Path $from 'VeraXfer.exe')).VersionInfo.ProductVersion
if (($built -split '\+')[0] -ne $version) { throw "VeraXfer.exe says version $built, the release is $version. Publish it again." }
if ($Sbom) {
    $Sbom = (Resolve-Path -LiteralPath $Sbom).Path
    foreach ($folder in $pkg, $setupDir, $release) {
        if ($Sbom.StartsWith($folder + '\', [StringComparison]::OrdinalIgnoreCase)) { throw "Keep sbom.json elsewhere: $folder is emptied here." }
    }
}
elseif (-not $NoSbom) { throw 'Give -Sbom <sbom.json> (it is in the CI run''s package), or -NoSbom to leave it out.' }

$iscc = @("$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe", "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe") |
    Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if (-not $iscc) { throw 'Inno Setup 6 is not installed' }

$sign = [bool]$Thumbprint
if ($sign) {
    $Thumbprint = ($Thumbprint -replace '\s', '').ToUpperInvariant()
    if ($Thumbprint -notmatch '^[0-9A-F]{40}$') { throw 'A thumbprint is 40 characters, 0-9 and A-F' }
    $kits = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
    $signtool = Get-ChildItem -Path (Join-Path $kits '10.*\x64\signtool.exe') -ErrorAction SilentlyContinue |
        Sort-Object { [version]$_.Directory.Parent.Name } | Select-Object -Last 1 -ExpandProperty FullName
    if (-not $signtool) { throw 'signtool.exe (Windows SDK) is not installed' }
    if (-not (Test-Path -LiteralPath "Cert:\CurrentUser\My\$Thumbprint")) { throw 'That certificate is not in this Windows account. Is the card or its app connected?' }
}

function Add-Signature([string]$Path) {
    & $signtool sign /q /fd sha256 /sha1 $Thumbprint /tr $TimestampUrl /td sha256 $Path
    if ($LASTEXITCODE -ne 0) { throw "Signing failed: $(Split-Path $Path -Leaf)" }
}

# Valid for Windows, by the certificate asked for, and with a timestamp (without one it ends with the certificate).
function Assert-Signature([string]$Path) {
    $name = Split-Path $Path -Leaf
    & $signtool verify /pa /q $Path
    if ($LASTEXITCODE -ne 0) { throw "The signature does not verify: $name" }
    $s = Get-AuthenticodeSignature -LiteralPath $Path
    if ($s.Status -ne 'Valid') { throw "The signature is $($s.Status): $name" }
    if ($s.SignerCertificate.Thumbprint -ne $Thumbprint) { throw "Signed by another certificate: $name" }
    if ($null -eq $s.TimeStamperCertificate) { throw "The signature has no timestamp: $name" }
    Write-Host "Signed and verified: $name"
}

# ---- the package folder, as in ci.yml
Reset-Folder $pkg
Get-ChildItem -LiteralPath $from -File | Where-Object Extension -ne '.pdb' | Copy-Item -Destination $pkg
Copy-Item -LiteralPath (Join-Path $root 'browser-extension') -Destination (Join-Path $pkg 'browser-extension') -Recurse
$start = [IO.File]::ReadAllText((Join-Path $root 'docs\START-HERE.txt')).Replace('@VERSION@', $version)
[IO.File]::WriteAllText((Join-Path $pkg 'START-HERE.txt'), $start, $text)
Copy-Item -LiteralPath (Join-Path $root 'src\Veraxfer.App\assets\fonts\OFL-Barlow.txt') -Destination $pkg
Copy-Item -LiteralPath (Join-Path $root 'LICENSE') -Destination (Join-Path $pkg 'LICENSE.txt')
Copy-Item -LiteralPath (Join-Path $root 'THIRD-PARTY-NOTICES.txt') -Destination $pkg
if ($Sbom) { Copy-Item -LiteralPath $Sbom -Destination (Join-Path $pkg 'sbom.json') }
if (@(Get-ChildItem -LiteralPath $pkg -Filter *.exe).Count -ne 1) { throw 'The package should hold one program, VeraXfer.exe' }

# Nothing readable in the package may name this PC's user folder. (What is compressed inside VeraXfer.exe is not seen here.)
$latin = [Text.Encoding]::GetEncoding(28591)
$needles = $env:USERPROFILE, $env:USERPROFILE.Replace('\', '/'), $env:USERPROFILE.Replace('\', '\\')
foreach ($f in Get-ChildItem -LiteralPath $pkg -File -Recurse) {
    $all = $latin.GetString([IO.File]::ReadAllBytes($f.FullName))
    foreach ($n in $needles) {
        $wide = $latin.GetString([Text.Encoding]::Unicode.GetBytes($n))
        $narrow = $latin.GetString([Text.Encoding]::UTF8.GetBytes($n))
        if ($all.IndexOf($narrow, [StringComparison]::OrdinalIgnoreCase) -ge 0 -or $all.IndexOf($wide, [StringComparison]::OrdinalIgnoreCase) -ge 0) {
            throw "$($f.Name) holds this PC's user folder"
        }
    }
}

# ---- sign, then list, then zip
if ($sign) {
    foreach ($f in 'VeraXfer.exe', 'appdoor.dll') {
        Add-Signature (Join-Path $pkg $f)
        Assert-Signature (Join-Path $pkg $f)
    }
}
$files = @(Get-ChildItem -LiteralPath $pkg -File -Recurse | Sort-Object FullName)
$lines = $files | ForEach-Object { '{0}  {1}' -f (Get-Sha $_.FullName), $_.FullName.Substring($pkg.Length + 1).Replace('\', '/') }
[IO.File]::WriteAllText((Join-Path $pkg 'SHA256SUMS.txt'), (($lines -join "`n") + "`n"), $text)

Reset-Folder $release
$zipPath = Join-Path $release "VeraXfer-$version-win-x64.zip"
# Entry by entry: Compress-Archive in PowerShell 5.1 writes names with backslashes, which other unzip programs get wrong.
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$zip = [IO.Compression.ZipFile]::Open($zipPath, [IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($f in Get-ChildItem -LiteralPath $pkg -File -Recurse | Sort-Object FullName) {
        $entry = 'VeraXfer/' + $f.FullName.Substring($pkg.Length + 1).Replace('\', '/')
        [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $f.FullName, $entry, [IO.Compression.CompressionLevel]::Optimal) | Out-Null
    }
}
finally { $zip.Dispose() }

# ---- the setup: Inno Setup signs the uninstaller inside it, then the setup itself
Reset-Folder $setupDir
$options = @('/Qp', "/DAppVersion=$version", "/DSource=$pkg")
if ($sign) {
    # $q and $f are Inno Setup's own: a quote, and the file to sign.
    $options += '/DSign'
    $options += '/Svx=$q' + $signtool + '$q sign /q /fd sha256 /sha1 ' + $Thumbprint + ' /tr ' + $TimestampUrl + ' /td sha256 $f'
}
& $iscc @options (Join-Path $root 'installer\VeraXfer.iss')
if ($LASTEXITCODE -ne 0) { throw 'Inno Setup failed' }
$setup = Join-Path $setupDir "VeraXfer-Setup-$version-win-x64.exe"
if (-not (Test-Path -LiteralPath $setup)) { throw 'Inno Setup made no setup file' }
if ($sign) { Assert-Signature $setup }
Copy-Item -LiteralPath $setup -Destination $release

# ---- the list people check their download against
$out = Get-ChildItem -LiteralPath $release -File | Sort-Object Name | ForEach-Object { '{0}  {1}' -f (Get-Sha $_.FullName), $_.Name }
[IO.File]::WriteAllText((Join-Path $release 'SHA256SUMS'), (($out -join "`n") + "`n"), $text)

Write-Host ''
Write-Host "VeraXfer $version is in out\release:"
$out | ForEach-Object { Write-Host "  $_" }
if (-not $sign) { Write-Warning 'NOT SIGNED: no -Thumbprint was given. Not for customers.' }
if (-not $Sbom) { Write-Warning 'The package has no sbom.json.' }
Write-Host 'Nothing was uploaded. The uninstaller''s signature can only be seen once installed: look at unins000.exe.'
