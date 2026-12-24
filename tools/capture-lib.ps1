# 화면 캡처 스크립트가 함께 쓰는 함수 (점 소싱, $Dir에 저장)
Add-Type -AssemblyName System.Windows.Forms, System.Drawing, UIAutomationClient, UIAutomationTypes
Add-Type @"
using System; using System.Runtime.InteropServices;
public static class W {
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern void mouse_event(int f, int x, int y, int d, int e);
  public static void Click(int x, int y) { SetCursorPos(x, y); System.Threading.Thread.Sleep(150); mouse_event(2,0,0,0,0); mouse_event(4,0,0,0,0); }
  public static void Move(int x, int y) { SetCursorPos(x, y); }
  [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, int m, IntPtr w, IntPtr l);
  [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
  public static void Close(IntPtr h) { PostMessage(h, 0x0010, IntPtr.Zero, IntPtr.Zero); }
}
"@
[W]::SetProcessDPIAware() | Out-Null
New-Item -ItemType Directory -Force $Dir | Out-Null
$AE = [System.Windows.Automation.AutomationElement]
$TS = [System.Windows.Automation.TreeScope]

function Shot([string]$name) {
  Start-Sleep -Milliseconds 700
  $b = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
  $bmp = New-Object System.Drawing.Bitmap $b.Width, $b.Height
  $g = [System.Drawing.Graphics]::FromImage($bmp)
  $g.CopyFromScreen(0, 0, 0, 0, $bmp.Size)
  $bmp.Save("$Dir/$name.png", [System.Drawing.Imaging.ImageFormat]::Png)
  Write-Host "saved $name"
}
function Find([string]$name, $root = $null) {
  if ($null -eq $root) { $root = $AE::RootElement }
  $c = New-Object System.Windows.Automation.PropertyCondition($AE::NameProperty, $name)
  for ($i = 0; $i -lt 20; $i++) {
    $e = $root.FindFirst($TS::Descendants, $c)
    if ($e) { return $e }
    Start-Sleep -Milliseconds 250
  }
  Write-Host "not found: $name"; return $null
}
function ClickEl($e) {
  if (-not $e) { return }
  $r = $e.Current.BoundingRectangle
  [W]::Click([int]($r.X + $r.Width / 2), [int]($r.Y + $r.Height / 2))
}
function HoverEl($e) {
  if (-not $e) { return }
  $r = $e.Current.BoundingRectangle
  [W]::Move([int]($r.X + $r.Width / 2), [int]($r.Y + $r.Height / 2))
}
# 메뉴가 보일 때까지 기다림 (고정 대기 대신). 뒤의 2초는 포트 · 이전 결과 표시가 끝나는 시간
function WaitApp($proc) {
  $c = New-Object System.Windows.Automation.PropertyCondition($AE::NameProperty, "파일(F)")
  for ($i = 0; $i -lt 120; $i++) {
    $proc.Refresh()
    if ($proc.MainWindowHandle -ne [IntPtr]::Zero -and $AE::FromHandle($proc.MainWindowHandle).FindFirst($TS::Descendants, $c)) { Start-Sleep 2; return }
    Start-Sleep -Milliseconds 250
  }
  throw "프로그램 창이 30초 안에 뜨지 않음"
}
function Key([string]$k) { [System.Windows.Forms.SendKeys]::SendWait($k); Start-Sleep -Milliseconds 400 }
