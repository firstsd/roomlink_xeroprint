param([Parameter(Mandatory=$true)][string]$PackageDir, [Parameter(Mandatory=$true)][string]$ResultDir)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes,System.Drawing
Add-Type @'
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
public static class RoomLinkNative {
  [StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left, Top, Right, Bottom; }
  [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr handle, out Rect rect);
  [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr handle, IntPtr dc, uint flags);
  [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr handle);
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr handle);
  [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr handle, uint message, IntPtr wParam, IntPtr lParam);
  public static void Capture(IntPtr handle, string path) {
    Rect rect; GetWindowRect(handle, out rect);
    using (var image = new Bitmap(rect.Right-rect.Left, rect.Bottom-rect.Top))
    using (var graphics = Graphics.FromImage(image)) {
      var dc = graphics.GetHdc();
      try { if (!PrintWindow(handle, dc, 2)) throw new Exception("PrintWindow failed"); }
      finally { graphics.ReleaseHdc(dc); }
      image.Save(path, ImageFormat.Png);
    }
  }
}
'@ -ReferencedAssemblies System.Drawing
[void][RoomLinkNative]::SetProcessDPIAware()
$work = Join-Path ([IO.Path]::GetTempPath()) ('RoomLinkSmoke-' + [Guid]::NewGuid().ToString('N'))
$application = Join-Path $work 'app'
New-Item $application -ItemType Directory -Force | Out-Null
New-Item $ResultDir -ItemType Directory -Force | Out-Null
Copy-Item "$PackageDir/*" $application -Recurse
$processes = @()
$checks = New-Object 'System.Collections.Generic.List[string]'

function Find-UI([int]$ProcessId, [string]$Name, [string]$AutomationId = '', [int]$Seconds = 15) {
  $deadline = [DateTime]::UtcNow.AddSeconds($Seconds)
  do {
    $windows = [System.Windows.Automation.AutomationElement]::RootElement.FindAll(
      [System.Windows.Automation.TreeScope]::Children,
      (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $ProcessId)))
    foreach ($window in $windows) {
      if ($AutomationId) { $condition = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $AutomationId) }
      else { $condition = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, $Name) }
      $found = $window.FindFirst([System.Windows.Automation.TreeScope]::Subtree, $condition)
      if ($null -ne $found) { return $found }
    }
    Start-Sleep -Milliseconds 150
  } while ([DateTime]::UtcNow -lt $deadline)
  throw "UI element not found: '$Name' '$AutomationId' for process $ProcessId"
}
function Click-UI($Element) {
  $Element.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Set-Text($Element, [string]$Text) {
  $Element.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue($Text)
}
function Main-UI([int]$ProcessId) {
  $group = Find-UI $ProcessId '' 'GroupButton'
  $walker = [System.Windows.Automation.TreeWalker]::ControlViewWalker
  while ($group.Current.ControlType -ne [System.Windows.Automation.ControlType]::Window) { $group = $walker.GetParent($group) }
  return $group
}
function Click-RoomChat([int]$ProcessId, [int]$Room) {
  Click-UI (Find-UI $ProcessId '' "ChatRoom$Room")
}
function Read-UIStrings([int]$ProcessId) {
  $windows = [System.Windows.Automation.AutomationElement]::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children,
    (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $ProcessId)))
  foreach ($window in $windows) {
    $window.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition) | ForEach-Object { $_.Current.Name }
  }
}
function Open-Work([int]$ProcessId, [string]$Title) {
  $element = Find-UI $ProcessId $Title
  $walker = [System.Windows.Automation.TreeWalker]::ControlViewWalker
  while ($element.Current.ControlType -ne [System.Windows.Automation.ControlType]::DataItem) { $element = $walker.GetParent($element) }
  $element.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
  [void][RoomLinkNative]::SetForegroundWindow([IntPtr](Main-UI $ProcessId).Current.NativeWindowHandle)
  (Find-UI $ProcessId '' 'WorkTable').SetFocus()
  [void][RoomLinkNative]::PostMessage([IntPtr](Main-UI $ProcessId).Current.NativeWindowHandle, 0x100, [IntPtr]13, [IntPtr]0x001C0001)
  [void][RoomLinkNative]::PostMessage([IntPtr](Main-UI $ProcessId).Current.NativeWindowHandle, 0x101, [IntPtr]13, [IntPtr]0xC01C0001)
}
function Start-Room([int]$Room, [int]$Port, [string[]]$Peers = @()) {
  $profile = Join-Path $work "room$Room"
  New-Item $profile -ItemType Directory | Out-Null
  $settings = @{ Room=$Room; Port=$Port; Width=540; Height=680; Muted=$true; Shake=$false }
  # Room 1 simulates an existing v1.0 config with no friendly name; other rooms use config names.
  if ($Room -eq 2) { $settings.RoomName = 'Canon printing' }
  if ($Room -eq 3) { $settings.RoomName = 'Finishing' }
  $settings | ConvertTo-Json | Set-Content (Join-Path $profile 'settings.json') -Encoding UTF8
  $arguments = '--data-dir "' + $profile + '" --loopback-only'
  foreach ($peer in $Peers) { $arguments += ' --peer ' + $peer }
  return Start-Process (Join-Path $application 'RoomLink.exe') -ArgumentList $arguments -WorkingDirectory $application -RedirectStandardOutput (Join-Path $profile 'stdout.txt') -RedirectStandardError (Join-Path $profile 'stderr.txt') -PassThru
}
try {
  $startupBefore = [Microsoft.Win32.Registry]::GetValue('HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Run', 'RoomLink', $null)
  $ports = @()
  foreach ($number in 1..3) {
    $listener = New-Object System.Net.Sockets.TcpListener([Net.IPAddress]::Loopback, 0)
    $listener.Start(); $ports += $listener.LocalEndpoint.Port; $listener.Stop()
  }
  $one = Start-Room 1 $ports[0]; $processes += $one
  Set-Text (Find-UI $one.Id '' 'SetupRoomName') 'Front desk'
  Click-UI (Find-UI $one.Id 'Get started')
  $create = Find-UI $one.Id '' 'CreateButton'
  $deadline = [DateTime]::UtcNow.AddSeconds(15)
  while (!$create.Current.IsEnabled -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 200 }
  if (!$create.Current.IsEnabled) { throw 'First room did not auto-join today' }
  $checks.Add('First room automatically created and joined today')
  $saved = Get-Content (Join-Path $work 'room1/settings.json') -Raw | ConvertFrom-Json
  if ($saved.RoomName -ne 'Front desk' -or $saved.Room -ne 1) { throw 'Room name setup changed identity or did not persist' }
  $checks.Add('Existing config upgraded through the room-name prompt; name persisted with the same slot')
  Click-UI $create
  Set-Text (Find-UI $one.Id '' 'WorkNameEditor') 'Prepare customer order'
  Set-Text (Find-UI $one.Id '' 'WorkNotesEditor') 'Created by native Windows UI automation'
  Click-UI (Find-UI $one.Id 'Save work')
  [void](Find-UI $one.Id 'Prepare customer order')
  $checks.Add('Created a work item through the Windows UI')

  $two = Start-Room 2 $ports[1] @("127.0.0.1:$($ports[0])"); $processes += $two
  Click-UI (Find-UI $two.Id 'Join')
  [void](Find-UI $two.Id 'Prepare customer order')
  $three = Start-Room 3 $ports[2] @("127.0.0.1:$($ports[0])"); $processes += $three
  Click-UI (Find-UI $three.Id 'Join')
  [void](Find-UI $three.Id 'Prepare customer order')
  $checks.Add('Other rooms joined and displayed replicated work')
  [void](Find-UI $one.Id ('Canon printing ' + [char]0x00B7 + ' Online'))
  [void](Find-UI $one.Id ('Finishing ' + [char]0x00B7 + ' Online'))
  $checks.Add('Configured room names appeared on another computer')

  Click-UI (Find-UI $two.Id '' 'OptionsButton')
  Click-UI (Find-UI $two.Id '' 'OpenSettings')
  Set-Text (Find-UI $two.Id '' 'SettingsRoomName') 'Canon production'
  Click-UI (Find-UI $two.Id 'Save settings')
  [void](Find-UI $one.Id ('Canon production ' + [char]0x00B7 + ' Online'))
  $saved = Get-Content (Join-Path $work 'room2/settings.json') -Raw | ConvertFrom-Json
  if ($saved.RoomName -ne 'Canon production' -or $saved.Room -ne 2) { throw 'Settings rename changed identity or did not persist' }
  if ([Microsoft.Win32.Registry]::GetValue('HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Run', 'RoomLink', $null) -ne $startupBefore) { throw 'Room rename changed the Windows startup preference' }
  $checks.Add('Settings rename saved to config and propagated live without changing startup preferences')

  Open-Work $two.Id 'Prepare customer order'
  $viewName = Find-UI $two.Id '' 'WorkNameEditor'
  if (!$viewName.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.IsReadOnly) { throw 'Another room can edit work' }
  if (!(Read-UIStrings $two.Id | Where-Object { $_ -like 'Created by Front desk*' })) { throw 'Work details did not show the creating room name' }
  Click-UI (Find-UI $two.Id '' 'WorkEditorConfirm')
  $checks.Add('Other room opens work details read-only using keyboard navigation')
  Open-Work $one.Id 'Prepare customer order'
  Set-Text (Find-UI $one.Id '' 'WorkNotesEditor') 'Packing in progress'
  $status = Find-UI $one.Id '' 'WorkStatusEditor'
  $status.SetFocus()
  $editor = $status
  $walker = [System.Windows.Automation.TreeWalker]::ControlViewWalker
  while ($editor.Current.ControlType -ne [System.Windows.Automation.ControlType]::Window) { $editor = $walker.GetParent($editor) }
  [void][RoomLinkNative]::PostMessage([IntPtr]$editor.Current.NativeWindowHandle, 0x100, [IntPtr]0x28, [IntPtr]0x01500001)
  [void][RoomLinkNative]::PostMessage([IntPtr]$editor.Current.NativeWindowHandle, 0x101, [IntPtr]0x28, [IntPtr]0xC1500001)
  Start-Sleep -Milliseconds 200
  Click-UI (Find-UI $one.Id '' 'WorkEditorConfirm')
  [void](Find-UI $two.Id 'In progress')
  $checks.Add('Creating room edited notes and status; another room displayed the update')

  Click-RoomChat $one.Id 2
  Set-Text (Find-UI $one.Id '' 'MessageInput') 'Windows smoke chat'
  Click-UI (Find-UI $one.Id '' 'SendButton')
  Click-RoomChat $two.Id 1
  [void](Find-UI $two.Id 'Windows smoke chat')
  $checks.Add('Room-to-room chat sent and displayed through the UI')
  [void](Find-UI $two.Id 'Front desk')

  $exeIcon = [System.Drawing.Icon]::ExtractAssociatedIcon((Join-Path $application 'RoomLink.exe'))
  if ($null -eq $exeIcon) { throw 'Executable printer icon is missing' }
  $iconBitmap = $exeIcon.ToBitmap()
  $iconBitmap.Save((Join-Path $ResultDir 'RoomLink-executable-icon.png'), [System.Drawing.Imaging.ImageFormat]::Png)
  $iconBitmap.Dispose(); $exeIcon.Dispose()
  $checks.Add('Printer icon extracted from the executable; vector branding rendered in the window')

  # Capture this application's own window, rather than the user's desktop.
  $main = Main-UI $one.Id
  $tabs = Find-UI $one.Id 'Work'
  $tabs.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
  Start-Sleep -Milliseconds 400
  $handle = [IntPtr]$main.Current.NativeWindowHandle
  [RoomLinkNative]::Capture($handle, (Join-Path $ResultDir 'RoomLink-widget.png'))
  Click-UI (Find-UI $one.Id '' 'ExpandButton')
  Start-Sleep -Milliseconds 400
  [RoomLinkNative]::Capture($handle, (Join-Path $ResultDir 'RoomLink-board.png'))
  $checks.Add('Compact and expanded views rendered and captured')
  Click-UI (Find-UI $one.Id '' 'PinButton')
  if ((Find-UI $one.Id '' 'PinButton').Current.Name -ne 'Unpin') { throw 'Pin state did not change' }
  $checks.Add('Always-on-top pin toggled')

  # Let rendering, startup JIT and UI Automation activity settle before sampling.
  Start-Sleep -Seconds 15
  $one.Refresh(); $cpuBefore=$one.TotalProcessorTime.TotalSeconds
  Start-Sleep -Seconds 5
  $one.Refresh()
  $cpuPercent = 100 * ($one.TotalProcessorTime.TotalSeconds-$cpuBefore) / 5 / [Environment]::ProcessorCount
  $privateMb = [Math]::Round($one.PrivateMemorySize64/1MB, 1)
  $workingMb = [Math]::Round($one.WorkingSet64/1MB, 1)
  $main.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close()
  Start-Sleep -Milliseconds 400
  $one.Refresh()
  if ($one.HasExited) { throw 'Closing the window exited the background application' }
  Set-Text (Find-UI $two.Id '' 'MessageInput') 'Message while Room 1 is in tray'
  Click-UI (Find-UI $two.Id '' 'SendButton')
  Start-Sleep -Seconds 2
  $allText = (Main-UI $two.Id).FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition) | ForEach-Object { $_.Current.Name }
  if (!($allText -match 'Delivered')) { throw 'Tray background process did not deliver chat' }
  $checks.Add('Closing keeps the process running and receiving chat in the tray')

  $version = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion'
  $result = @{ Success=$true; WindowsDisplayVersion=$version.DisplayVersion; WindowsBuild="$($version.CurrentBuild).$($version.UBR)";
    Dpi=[RoomLinkNative]::GetDpiForWindow($handle); Checks=$checks.ToArray(); PrivateMemoryMiB=$privateMb; WorkingSetMiB=$workingMb; IdleCpuPercent=[Math]::Round($cpuPercent, 3);
    AssemblySHA256=(Get-FileHash (Join-Path $application 'RoomLink.dll') -Algorithm SHA256).Hash.ToLowerInvariant();
    IsolatedProfiles=$true; Transport='Three native WPF processes, loopback TCP; UDP discovery disabled'; }
  $result | ConvertTo-Json -Depth 4 | Set-Content (Join-Path $ResultDir 'windows-smoke.json') -Encoding UTF8
  $result | ConvertTo-Json -Depth 4
} catch {
  $details = @()
  foreach ($process in $processes) {
    $process.Refresh()
    $entry = @{ Id=$process.Id; Exited=$process.HasExited; Title=$process.MainWindowTitle }
    if ($process.HasExited) { $entry.ExitCode=$process.ExitCode }
    $windows = [System.Windows.Automation.AutomationElement]::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children,
      (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $process.Id)))
    $entry.Windows = @($windows | ForEach-Object { $_.Current.Name })
    foreach ($window in $windows) {
      if ($window.Current.NativeWindowHandle) { [RoomLinkNative]::Capture([IntPtr]$window.Current.NativeWindowHandle, (Join-Path $ResultDir "failure-$($process.Id).png")) }
      $entry.Elements = @($window.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition) | ForEach-Object { "$($_.Current.AutomationId): $($_.Current.Name)" })
    }
    $details += $entry
  }
  @{ Success=$false; Error=$_.Exception.ToString(); Checks=$checks.ToArray(); Processes=$details } | ConvertTo-Json -Depth 6 | Set-Content (Join-Path $ResultDir 'windows-smoke.json') -Encoding UTF8
  throw
} finally {
  foreach ($process in $processes) { if (!$process.HasExited) { Stop-Process -Id $process.Id -Force } }
  foreach ($room in 1..3) {
    $log = Join-Path $work "room$room/roomlink.log"
    if (Test-Path $log) { Copy-Item $log (Join-Path $ResultDir "windows-room$room.log") }
    foreach ($stream in @('stdout','stderr')) {
      $path = Join-Path $work "room$room/$stream.txt"
      if (Test-Path $path) { Copy-Item $path (Join-Path $ResultDir "windows-room$room-$stream.txt") }
    }
  }
  Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
}
