# 파라미터 창에서 값 칸마다 마우스를 올려 보고, 그 줄 밖의 화면이 바뀌면 실패 (Windows 러너용)
param([string]$Exe, [string]$Out, [string]$Dir = "", [double[]]$Widths = @(1200, 1201, 1202, 1080, 760))
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms, System.Drawing, UIAutomationClient, UIAutomationTypes
Add-Type -TypeDefinition @"
using System; using System.Runtime.InteropServices;
public static class H {
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr h);
  [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr h, IntPtr dc);
  [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
  [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int w, int h);
  [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
  [DllImport("gdi32.dll")] static extern bool BitBlt(IntPtr d, int x, int y, int w, int h, IntPtr s, int sx, int sy, int op);
  [DllImport("gdi32.dll")] static extern int GetDIBits(IntPtr dc, IntPtr b, uint start, uint lines, int[] px, int[] info, uint usage);
  [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr o);
  [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
  /// 화면의 한 부분 (위에서 아래, 32비트)
  public static int[] Shot(int x, int y, int w, int h) {
    IntPtr s = GetDC(IntPtr.Zero), m = CreateCompatibleDC(s), b = CreateCompatibleBitmap(s, w, h), old = SelectObject(m, b);
    BitBlt(m, 0, 0, w, h, s, x, y, 0x00CC0020);
    SelectObject(m, old);
    var px = new int[w * h];
    var info = new int[] { 40, w, -h, 1 | (32 << 16), 0, 0, 0, 0, 0, 0, 0 };
    int lines = GetDIBits(m, b, 0, (uint)h, px, info, 0);
    DeleteObject(b); DeleteDC(m); ReleaseDC(IntPtr.Zero, s);
    if (lines != h) throw new Exception("GetDIBits " + lines);
    return px;
  }
  /// 줄 밖(skipX0..skipX1, skipY0..skipY1 제외)에서 달라진 픽셀 수와 범위
  public static string Diff(int[] p, int[] q, int w, int skipX0, int skipX1, int skipY0, int skipY1) {
    int n = 0, x0 = 9999, x1 = -1, y0 = 9999, y1 = -1;
    for (int i = 0; i < p.Length; i++) {
      if (((p[i] ^ q[i]) & 0xFFFFFF) == 0) continue;
      int x = i % w, y = i / w;
      if (y >= skipY0 && y <= skipY1 && x >= skipX0 && x <= skipX1) continue;
      n++; x0 = Math.Min(x0, x); x1 = Math.Max(x1, x); y0 = Math.Min(y0, y); y1 = Math.Max(y1, y);
    }
    // 다시 그린 글자의 가장자리가 몇 픽셀 달라지는 것은 움직임이 아님
    return n < 100 ? "" : n + " px, x " + x0 + ".." + x1 + ", y " + y0 + ".." + y1;
  }
}
"@
function Save([string]$path) {
  $b = New-Object System.Drawing.Bitmap $ww, $wh
  [System.Drawing.Graphics]::FromImage($b).CopyFromScreen($wx, $wy, 0, 0, $b.Size)
  $b.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
}
[H]::SetProcessDPIAware() | Out-Null
$AE = [System.Windows.Automation.AutomationElement]
$TS = [System.Windows.Automation.TreeScope]
$set = "$env:LOCALAPPDATA\DspUpdater"
New-Item -ItemType Directory -Force $set | Out-Null
try { Set-DisplayResolution -Width 1366 -Height 768 -Force | Out-Null; Start-Sleep 3 } catch { Write-Host "resolution: $_" }
$env:DSPU_DEMO = '1'
$bad = 0
foreach ($w in $Widths) {
  @{ LastFile = $Out; Recent = $Out; Theme = 'Light'; UpdateAuto = '0'; Baud = '460800'; Port = 'DEMO'; ParamW = "$w"; ParamH = '700'; WinW = '1000'; WinH = '720'; WinX = '0'; WinY = '0' } |
    ConvertTo-Json | Set-Content "$set\settings.json" -Encoding utf8
  $p = Start-Process $Exe -PassThru
  Start-Sleep 8
  $p.Refresh(); [H]::SetForegroundWindow($p.MainWindowHandle) | Out-Null
  [System.Windows.Forms.SendKeys]::SendWait("^e")
  $edit = New-Object System.Windows.Automation.PropertyCondition($AE::ControlTypeProperty, [System.Windows.Automation.ControlType]::Edit)
  $boxes = @()
  for ($i = 0; $i -lt 60 -and $boxes.Count -lt 40; $i++) {
    Start-Sleep 1
    $h = [H]::GetForegroundWindow()
    if ($h -eq [IntPtr]::Zero) { continue }
    $boxes = @($AE::FromHandle($h).FindAll($TS::Descendants, $edit) | Where-Object { $_.Current.Name -like '* 새 값' })
  }
  if ($boxes.Count -lt 40) { Write-Host "width ${w}: window not found"; $bad++; $p.Kill(); Start-Sleep 1; continue }
  $r = $AE::FromHandle($h).Current.BoundingRectangle
  $wx = [int]$r.X + 10; $wy = [int]$r.Y + 100; $ww = [int]$r.Width - 20; $wh = [int]$r.Height - 180
  # 마우스는 창 위쪽 빈 곳에
  [H]::SetCursorPos([int]($r.X + 500), [int]($r.Y + 14)) | Out-Null; Start-Sleep -Milliseconds 800
  if ($Dir) { Save "$Dir/hover-$w-rest.png" }
  $rest = [H]::Shot($wx, $wy, $ww, $wh)
  $moved = 0
  foreach ($b in $boxes) {
    $q = $b.Current.BoundingRectangle
    if ($q.IsEmpty -or $q.Y -lt $wy -or $q.Bottom -gt $wy + $wh) { continue }
    [H]::SetCursorPos([int]($q.X + $q.Width / 2), [int]($q.Y + $q.Height / 2)) | Out-Null
    Start-Sleep -Milliseconds 300   # 설명 풍선(900 ms)이 뜨기 전
    $now = [H]::Shot($wx, $wy, $ww, $wh)
    $x = [int]$q.X - $wx
    $d = [H]::Diff($rest, $now, $ww, $x - 210, $x + 180, [int]$q.Y - $wy - 3, [int]$q.Bottom - $wy + 3)
    if ($d) {
      $moved++
      if ($moved -le 5) { Write-Host "width ${w}, $($b.Current.Name): $d" }
      if ($Dir -and $moved -eq 1) { Save "$Dir/hover-$w-moved.png" }
    }
  }
  Write-Host "width ${w}: $($boxes.Count) boxes, moved $moved"
  $bad += $moved
  $p.Kill(); Start-Sleep 1
}
Remove-Item Env:DSPU_DEMO
if ($bad -gt 0) { Write-Host "hover moved the layout"; exit 1 }
Write-Host "hover OK"
