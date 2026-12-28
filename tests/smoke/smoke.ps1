# Windows smoke test: launch the real exe, start a download, click through every section,
# check the native messaging host, close cleanly. Screenshots are printed as base64 lines
# (SHOT:<name>:<data>) so they can be read from the job log.
# -StartOnly: opens, shows every section, closes without a crash. No download, no screenshots; for every push.
param([string]$App, [string]$Data, [switch]$StartOnly)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing, System.Windows.Forms, UIAutomationClient, UIAutomationTypes

function Shot($name) {
  if ($StartOnly) { return }
  $b = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
  $bmp = New-Object System.Drawing.Bitmap $b.Width, $b.Height
  $g = [System.Drawing.Graphics]::FromImage($bmp)
  $g.CopyFromScreen($b.Location, [System.Drawing.Point]::Empty, $b.Size)
  $ms = New-Object System.IO.MemoryStream
  $small = New-Object System.Drawing.Bitmap $bmp, ([int]($b.Width * 0.75)), ([int]($b.Height * 0.75))
  $codec = [System.Drawing.Imaging.ImageCodecInfo]::GetImageEncoders() | Where-Object { $_.MimeType -eq 'image/jpeg' }
  $params = New-Object System.Drawing.Imaging.EncoderParameters 1
  $params.Param[0] = New-Object System.Drawing.Imaging.EncoderParameter ([System.Drawing.Imaging.Encoder]::Quality), 55L
  $small.Save($ms, $codec, $params)
  Write-Host ("STEP: screenshot " + $name)
  Write-Host ("SHOT:" + $name + ":" + [Convert]::ToBase64String($ms.ToArray()))
}

function Alive($p) { if ($p.HasExited) { if (Test-Path "$Data\crash.log") { Get-Content "$Data\crash.log" }; throw "App exited with code $($p.ExitCode)" } }

$env:VERAXFER_DATA = $Data
New-Item -ItemType Directory -Force -Path $Data | Out-Null
$start = @{ FilePath = $App; PassThru = $true }
if (-not $StartOnly) { $start.ArgumentList = "http://localhost:8765/big.bin" }
$p = Start-Process @start
Write-Host "STEP: app started (pid $($p.Id))"

# Only things that can be pressed: a section's title on the page has the same name as its button.
function Find($in, $name) {
  $c = New-Object System.Windows.Automation.AndCondition (
    (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, $name)),
    (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::IsInvokePatternAvailableProperty, $true)))
  return $in.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $c)
}

# The window is there when its Explorer button is. A crash shows a message box instead, which says so in crash.log.
$root = [System.Windows.Automation.AutomationElement]::RootElement
$cond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $p.Id)
$win = $null
$deadline = (Get-Date).AddSeconds(60)
while ($null -eq $win -and (Get-Date) -lt $deadline) {
  Alive $p
  if (Test-Path "$Data\crash.log") { Get-Content "$Data\crash.log"; $p.Kill(); throw "The app crashed while starting" }
  foreach ($w in $root.FindAll([System.Windows.Automation.TreeScope]::Children, $cond)) { if (Find $w 'Explorer') { $win = $w } }
  if ($null -eq $win) { Start-Sleep -Milliseconds 250 }
}
if ($null -eq $win) { $p.Kill(); throw "Main window not found within 60 s" }
Write-Host "STEP: main window found"
Shot "transfers"

function Click($name) {
  $el = Find $win $name
  if ($null -eq $el) { throw "Button '$name' not found" }
  $el.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
  Start-Sleep -Seconds 2
}

# Network, Certificates and Remote are pages of Tools, which opens on Network.
foreach ($s in 'Explorer', 'Servers (destinations)', 'Flows', 'History', 'Tools', 'Open Certificates', 'Open Remote', 'Open Network', 'Transfers') {
  Click $s
  Alive $p
  Shot $s.ToLower()
}

# Units: every speed switches to megabits and back (the switch is on the Network page).
Click 'Tools'
Click 'Open Network'
Click 'Show speeds in Mbps'
Alive $p
Shot "network-mbps"
Click 'Show speeds in MB/s'
Click 'Transfers'

if (-not $StartOnly) {

# The live "What's happening" window for the running download: Enter on it in the list. (The button for it is in the
# details panel, which a small screen like the CI's doesn't have room for.)
Add-Type -Namespace Smoke -Name Keys -MemberDefinition '[DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);'
# What UI Automation calls the list differs between PowerShell versions, so by size: of the large parts only the list does
# anything with a click and Enter. The click on its first row comes first, as from a person: without it Enter goes to the
# button pressed last.
$firstRow = [IntPtr]((50 -shl 16) -bor 200)
foreach ($e in $win.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)) {
  $c = $e.Current
  if ($c.NativeWindowHandle -eq 0 -or $c.BoundingRectangle.Height -le 250 -or $c.BoundingRectangle.Width -le 400) { continue }
  $to = [IntPtr]$c.NativeWindowHandle
  $sent = [Smoke.Keys]::PostMessage($to, 0x201, [IntPtr]1, $firstRow) -and [Smoke.Keys]::PostMessage($to, 0x202, [IntPtr]::Zero, $firstRow) -and [Smoke.Keys]::PostMessage($to, 0x100, [IntPtr]0x0D, [IntPtr]::Zero)
  Write-Host "STEP: click and Enter ($sent) to $($c.ControlType.ProgrammaticName) '$($c.Name)' $($c.BoundingRectangle)"
}
$ic = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $p.Id)
# An owned window can sit under the main window or under the desktop in the UI Automation tree: look in both. A slow PC
# needs a while to open it.
$live = $null
$deadline = (Get-Date).AddSeconds(30)
while ($null -eq $live -and (Get-Date) -lt $deadline) {
  Start-Sleep -Milliseconds 500
  Alive $p
  $found = @($win.FindAll([System.Windows.Automation.TreeScope]::Children, $ic)) + @($root.FindAll([System.Windows.Automation.TreeScope]::Children, $ic))
  $live = $found | Where-Object { $_.Current.Name -like "What's happening*" } | Select-Object -First 1
}
Start-Sleep -Seconds 1
Shot "inspector"
if ($null -eq $live) { throw "The What's happening window did not open" }
Write-Host "STEP: inspector window found"
$live.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close()
Start-Sleep -Seconds 1

# Wait for the download to finish and check it in History.
$deadline = (Get-Date).AddSeconds(90)
while ((Get-Date) -lt $deadline -and -not (Test-Path "$env:USERPROFILE\Downloads\big.bin")) { Start-Sleep -Seconds 2 }
Alive $p
Shot "transfers-done"
if (-not (Test-Path "$env:USERPROFILE\Downloads\big.bin")) { throw "Download did not finish" }
$expected = (Get-Content tests\smoke\big.bin.sha256).Split(' ')[0]
$actual = (Get-FileHash "$env:USERPROFILE\Downloads\big.bin" -Algorithm SHA256).Hash.ToLower()
if ($expected -ne $actual) { throw "Downloaded file hash mismatch" }
Click 'History'
Shot "history-done"

# Native messaging host: the exe answers a ping from the extension's origin only.
function Ping($origin) {
  $psi = New-Object System.Diagnostics.ProcessStartInfo $App, $origin
  $psi.RedirectStandardInput = $true; $psi.RedirectStandardOutput = $true; $psi.UseShellExecute = $false
  $h = [System.Diagnostics.Process]::Start($psi)
  $msg = [System.Text.Encoding]::UTF8.GetBytes('{"type":"ping"}')
  $h.StandardInput.BaseStream.Write([BitConverter]::GetBytes($msg.Length), 0, 4)
  $h.StandardInput.BaseStream.Write($msg, 0, $msg.Length)
  $h.StandardInput.BaseStream.Flush()
  $h.StandardInput.Close()
  $out = $h.StandardOutput.BaseStream
  $len = New-Object byte[] 4
  $n = $out.Read($len, 0, 4)
  $h.WaitForExit(5000) | Out-Null
  if ($n -lt 4) { return "" }
  $buf = New-Object byte[] ([BitConverter]::ToInt32($len, 0))
  $out.Read($buf, 0, $buf.Length) | Out-Null
  return [System.Text.Encoding]::UTF8.GetString($buf)
}
$good = Ping "chrome-extension://pabnimplkjkiilemmkjobhgdonpnckkg/"
if ($good -notmatch '"ok":true') { throw "Native host did not answer the extension: $good" }
$bad = Ping "chrome-extension://aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa/"
if ($bad -ne "") { throw "Native host answered an unknown extension" }
Write-Host "STEP: native host OK"
}

$p.CloseMainWindow() | Out-Null
if (-not $p.WaitForExit(15000)) { throw "App did not close within 15 s" }
if (Test-Path "$Data\crash.log") { Get-Content "$Data\crash.log"; throw "crash.log was written" }
Write-Host "STEP: smoke test passed"
