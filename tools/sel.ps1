param([string]$Exe, [string]$Out, [string]$Dir, [string]$Tag)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/capture-lib.ps1"
Add-Type @"
using System; using System.Runtime.InteropServices;
public static class M { [DllImport("user32.dll")] public static extern bool MoveWindow(IntPtr h, int x, int y, int w, int t, bool r); }
"@
$set = "$env:LOCALAPPDATA\DspUpdater"; New-Item -ItemType Directory -Force "$set\logs" | Out-Null
$h = @('time,port,file,crc32,result,seconds,baud,detail,agv_type,agv_id,eeprom,file_time,wait')
foreach ($i in 1..6) { $r = if ($i -eq 3) {'fail'} elseif ($i -eq 5) {'cancel'} else {'ok'}
  $h += "2026-12-24 0${i}:10:00,COM3,$Out,0x1234ABCD,$r,1$i.2,460800,erased ABCD,181,$i,ok,2026-12-24 01:00:00,0.0" }
$h | Set-Content "$set\logs\history.csv" -Encoding utf8BOM
foreach ($theme in 'Light','Dark') {
  @{ Recent = ""; Theme = $theme; UpdateAuto = '0'; WinW = '1000'; WinH = '720'; WinX = '0'; WinY = '0' } | ConvertTo-Json | Set-Content "$set\settings.json" -Encoding utf8
  $p = Start-Process $Exe -PassThru; WaitApp $p
  $win = $AE::FromHandle($p.MainWindowHandle)
  [W]::SetForegroundWindow($p.MainWindowHandle) | Out-Null
  $id = New-Object System.Windows.Automation.PropertyCondition($AE::AutomationIdProperty, "LogList")
  $list = $win.FindFirst($TS::Descendants, $id)
  $items = $list.FindAll($TS::Children, (New-Object System.Windows.Automation.PropertyCondition($AE::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem)))
  $vis = @($items | Where-Object { -not $_.Current.IsOffscreen })
  ClickEl $vis[1]; [System.Windows.Forms.SendKeys]::SendWait("+{DOWN}+{DOWN}"); [W]::Move(5, 5); Shot "$Tag-$theme-list"
  Key "^t"; Start-Sleep 2
  $t = $AE::FromHandle([W]::GetForegroundWindow())
  $c = $t.FindFirst($TS::Descendants, (New-Object System.Windows.Automation.PropertyCondition($AE::ControlTypeProperty, [System.Windows.Automation.ControlType]::DataItem)))
  ClickEl $c; [System.Windows.Forms.SendKeys]::SendWait("+{DOWN}"); [W]::Move(5, 5); Shot "$Tag-$theme-table"
  $p.Kill(); Start-Sleep 1
}
