# 최신 릴리스 exe를 띄워 메인 · 메뉴 · 팝업 · 진행 · 실패 화면을 캡처 (Windows 러너용)
param([string]$Exe, [string]$Out, [string]$Dir = "shots")
$ErrorActionPreference = 'Stop'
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

# 설정: 마지막 파일 + 없는 최근 파일 1개, 밝은 테마, 자동 확인 끔, 화면에 맞는 창
$set = "$env:LOCALAPPDATA\DspUpdater"
New-Item -ItemType Directory -Force $set | Out-Null
$missing = "C:\fw\old\app_2808_v1.out"
@{ LastFile = $Out; Recent = "$Out|$missing"; Theme = 'Light'; UpdateAuto = '0'; Baud = '460800'; WinW = '1000'; WinH = '720'; WinX = '0'; WinY = '0' } |
  ConvertTo-Json | Set-Content "$set\settings.json" -Encoding utf8

$p = Start-Process $Exe -PassThru
WaitApp $p
[W]::SetForegroundWindow($p.MainWindowHandle) | Out-Null
$win = $AE::FromHandle($p.MainWindowHandle)
Shot "01-main"

# 메뉴
ClickEl (Find "파일(F)" $win); Shot "02-menu-file"
HoverEl (Find "최근 파일(R)" $AE::RootElement); Start-Sleep 1; Shot "03-menu-file-recent"; Key "{ESC}"; Key "{ESC}"
ClickEl (Find "설정(S)" $win); Shot "04-menu-settings"
HoverEl (Find "화면 테마(T)" $AE::RootElement); Start-Sleep 1; Shot "05-menu-theme"; Key "{ESC}"; Key "{ESC}"
ClickEl (Find "도구(T)" $win); Shot "06-menu-tools"; Key "{ESC}"
ClickEl (Find "도움말(H)" $win); Shot "07-menu-help"; Key "{ESC}"

# 포트 목록
ClickEl ($win.FindFirst($TS::Descendants, (New-Object System.Windows.Automation.PropertyCondition($AE::ControlTypeProperty, [System.Windows.Automation.ControlType]::ComboBox))))
Shot "08-port-list"; Key "{ESC}"

# 고급 설정
ClickEl (Find "설정(S)" $win); ClickEl (Find "고급 설정(A)…" $AE::RootElement); Start-Sleep 1; Shot "09-advanced"; Key "{ESC}"

# 정보 · 프로그램 업데이트
[W]::SetForegroundWindow($p.MainWindowHandle) | Out-Null; Key "{F1}"; Start-Sleep 1; Shot "10-about"; Key "{ESC}"

# 없는 최근 파일 → 상태 영역 안내
[W]::SetForegroundWindow($p.MainWindowHandle) | Out-Null
ClickEl (Find "app_2808_v1.out" $win); Shot "11-notice-missing-file"

# 업데이트 시작: 장치 대기 → 3초 뒤 할 일 안내 → 60초 뒤 실패
[W]::SetForegroundWindow($p.MainWindowHandle) | Out-Null
$t0 = Get-Date
Key "{F5}"; Start-Sleep 3; Shot "12-waiting-device"
Start-Sleep 9; Shot "13-waiting-no-response"
# 키 입력 없이 60초 대기 끝까지 기다림
while (((Get-Date) - $t0).TotalSeconds -lt 66) { Start-Sleep 1 }
[W]::SetForegroundWindow($p.MainWindowHandle) | Out-Null
Shot "16-failed-no-device"

# 다시 시작한 뒤 창 닫기(WM_CLOSE) → 확인 대화상자 → "계속 진행"
Key "{F5}"; Start-Sleep 3
[W]::Close($p.MainWindowHandle); Start-Sleep 2; Shot "14-confirm-close"
$keep = Find "계속 진행" $AE::RootElement
if ($keep) { ClickEl $keep } else { Key "{ESC}" }
Start-Sleep 1

# 기록 창: 열고 찍은 뒤 그 창만 WM_CLOSE (Esc가 본 창으로 가서 취소되지 않게)
[W]::SetForegroundWindow($p.MainWindowHandle) | Out-Null; Key "^l"; Start-Sleep 2; Shot "15-log-window"
$lw = [W]::GetForegroundWindow()
if ($lw -ne $p.MainWindowHandle) { [W]::Close($lw) }
Start-Sleep 1

# 진행 중 Esc 취소
[W]::SetForegroundWindow($p.MainWindowHandle) | Out-Null
Key "{ESC}"; Start-Sleep 2; Shot "17-cancelled"
$p.Kill()
Start-Sleep 2

# ───── 가상 장치(DSPU_DEMO=1, DEMO 포트)로 실제 업데이트 끝까지: AGV TYPE·ID 표시 · 기록 · history.csv ─────
Remove-Item "$set\logs" -Recurse -Force -ErrorAction SilentlyContinue
@{ LastFile = $Out; Recent = "$Out"; Theme = 'Light'; UpdateAuto = '0'; Baud = '460800'; Port = 'DEMO'; WinW = '1000'; WinH = '720'; WinX = '0'; WinY = '0' } |
  ConvertTo-Json | Set-Content "$set\settings.json" -Encoding utf8
$env:DSPU_DEMO = '1'
$p = Start-Process $Exe -PassThru
WaitApp $p
[W]::SetForegroundWindow($p.MainWindowHandle) | Out-Null
$win = $AE::FromHandle($p.MainWindowHandle)
Shot "18-demo-port"
# 처음 쓰는 펌웨어 파일: 지우기 전에 장치 TYPE·ID 확인 창이 뜸 → 캡처 후 '이 장치에 쓰기'
function ConfirmFirstUse([string]$shot) {
  $c = New-Object System.Windows.Automation.PropertyCondition($AE::NameProperty, "이 장치에 쓰기")
  for ($i = 0; $i -lt 60; $i++) {
    $e = $AE::RootElement.FindFirst($TS::Descendants, $c)
    if ($e) { if ($shot) { Shot $shot }; ClickEl $e; Write-Host "first-use confirmed"; return }
    Start-Sleep -Milliseconds 500
  }
  Write-Host "first-use dialog not shown"
}
$doneCond = New-Object System.Windows.Automation.OrCondition(
  (New-Object System.Windows.Automation.PropertyCondition($AE::NameProperty, "다음 장치 업데이트 (F5)")),
  (New-Object System.Windows.Automation.PropertyCondition($AE::NameProperty, "다시 시도 (F5)")))
Key "{F5}"; ConfirmFirstUse "27-first-use-confirm"; Start-Sleep 2; Shot "19-demo-running"
for ($i = 0; $i -lt 90; $i++) { if ($win.FindFirst($TS::Descendants, $doneCond)) { Write-Host "done after $i s"; break }; Start-Sleep 1 }
Start-Sleep 2
Shot "20-demo-done-agv"
# 처음부터 다시 쓰기(Ctrl+F5)
[W]::SetForegroundWindow($p.MainWindowHandle) | Out-Null; Key "^{F5}"; Start-Sleep 1; Shot "44-rewrite-running"
for ($i = 0; $i -lt 90; $i++) { Start-Sleep 1; if ($i -gt 5 -and $win.FindFirst($TS::Descendants, $doneCond)) { Write-Host "rewrite done after $i s"; break } }
Start-Sleep 2; Shot "45-rewrite-done"
[W]::SetForegroundWindow($p.MainWindowHandle) | Out-Null; Key "^l"; Start-Sleep 2; Shot "21-demo-log-agv"
$lw = [W]::GetForegroundWindow()
if ($lw -ne $p.MainWindowHandle) { [W]::Close($lw) }
Start-Sleep 1
$p.Kill()
Start-Sleep 2

# 재실행 + 다른 펌웨어(.out 변경)로 한 번 더: 이전 결과 다시 표시 · 펌웨어 변경 구분선
$out2 = Join-Path (Split-Path $Out) "app_2808_v2.out"
python tools/make_sample_out.py $out2 1
(Get-Item $out2).LastWriteTime = (Get-Date).AddMinutes(-5)
@{ LastFile = $out2; Recent = "$out2|$Out"; Theme = 'Light'; UpdateAuto = '0'; Baud = '460800'; Port = 'DEMO'; ConfirmFirstUse = '0'; WinW = '1000'; WinH = '720'; WinX = '0'; WinY = '0' } |
  ConvertTo-Json | Set-Content "$set\settings.json" -Encoding utf8
$env:DSPU_DEMO_AGV = '83:12'
$p = Start-Process $Exe -PassThru
WaitApp $p
[W]::SetForegroundWindow($p.MainWindowHandle) | Out-Null
$win = $AE::FromHandle($p.MainWindowHandle)
Shot "23-restart-history"
# '장치에 쓰기 전에 확인'을 끈 상태: 처음 쓰는 파일이어도 확인 창 없이 끝나야 함
Key "{F5}"
for ($i = 0; $i -lt 90; $i++) { Start-Sleep 1; if ($i -gt 5 -and $win.FindFirst($TS::Descendants, $doneCond)) { Write-Host "done2 after $i s"; break } }
Start-Sleep 2
Shot "24-firmware-changed-separator"
[W]::SetForegroundWindow($p.MainWindowHandle) | Out-Null; Key "^t"; Start-Sleep 2; Shot "25-table-per-agv"
$tw = [W]::GetForegroundWindow()
$twe = $AE::FromHandle($tw)
$mode = $twe.FindFirst($TS::Descendants, (New-Object System.Windows.Automation.PropertyCondition($AE::ControlTypeProperty, [System.Windows.Automation.ControlType]::ComboBox)))
if ($mode) { ClickEl $mode; Start-Sleep 1; ClickEl (Find "전체 기록" $AE::RootElement); Start-Sleep 1 }
$res = $twe.FindAll($TS::Descendants, (New-Object System.Windows.Automation.PropertyCondition($AE::ControlTypeProperty, [System.Windows.Automation.ControlType]::ComboBox)))
# 콤보 순서: 보기 · 파일 · 결과
if ($res.Count -ge 3) {
  ClickEl $res[2]; Start-Sleep 1; ClickEl (Find "전체 결과" $AE::RootElement); Start-Sleep 1; Shot "46-table-current-file"
  ClickEl $res[1]; Start-Sleep 1; ClickEl (Find "모든 파일" $AE::RootElement); Start-Sleep 1
}
Shot "26-table-all"
if ($tw -ne $p.MainWindowHandle) { [W]::Close($tw) }
Start-Sleep 1
$p.Kill()
Remove-Item Env:DSPU_DEMO
Remove-Item Env:DSPU_DEMO_AGV -ErrorAction SilentlyContinue

# ───── 파라미터: 단독(Ctrl+E) → 범위 밖 입력 → 저장 확인 → 저장 결과, 이어서 미리 정한 값을 업데이트 후 적용 ─────
function StartDemo([string]$after) {
  @{ LastFile = $Out; Recent = "$Out"; Theme = 'Light'; UpdateAuto = '0'; Baud = '460800'; Port = 'DEMO'; ParamAfter = $after; WinW = '1000'; WinH = '720'; WinX = '0'; WinY = '0' } |
    ConvertTo-Json | Set-Content "$set\settings.json" -Encoding utf8
  $env:DSPU_DEMO = '1'
  $script:p = Start-Process $Exe -PassThru
  WaitApp $script:p
  [W]::SetForegroundWindow($script:p.MainWindowHandle) | Out-Null
  $script:win = $AE::FromHandle($script:p.MainWindowHandle)
}
function WaitName([string]$name, [int]$sec) {
  $c = New-Object System.Windows.Automation.PropertyCondition($AE::NameProperty, $name)
  for ($i = 0; $i -lt $sec * 2; $i++) {
    if ($AE::RootElement.FindFirst($TS::Descendants, $c)) { return $true }
    Start-Sleep -Milliseconds 500
  }
  Write-Host "timeout: $name"; return $false
}
function FocusParam([string]$name) {
  # 화면 밖 줄도 스크롤되게 클릭 대신 포커스
  $e = Find "$name 새 값" $AE::RootElement
  if ($e) { $e.SetFocus(); Start-Sleep -Milliseconds 400 }
}
function SetParam([string]$name, [string]$value) { FocusParam $name; Key "^a"; Key $value }
# 파라미터 창은 넓은 화면에서 세 열: 해상도를 올려서 찍고, 좁은 화면(두 열)은 원래 해상도에서 따로
function SetRes([int]$w, [int]$h) {
  try { Set-DisplayResolution -Width $w -Height $h -Force | Out-Null; Start-Sleep 3 } catch { Write-Host "resolution: $_" }
}
$old = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
StartDemo '0'
Key "^e"; WaitName "DRS 새 값" 60 | Out-Null; Start-Sleep 1; Shot "42-parameters-narrow"
$p.Kill(); Start-Sleep 2
SetRes 1366 768
StartDemo '0'
Key "^e"; WaitName "DRS 새 값" 60 | Out-Null; Start-Sleep 1; Shot "32-parameters"
Key "speed{ENTER}"; Shot "40-parameters-search"; Key "^f"; Key "{ESC}"
FocusParam "ACC"; Key "{UP}"; Key "{UP}"; FocusParam "LOS"; Key "{PGUP}"; Shot "41-parameters-step"; Key "{ESC}"; FocusParam "ACC"; Key "{ESC}"
SetParam "DRS" "99"; Shot "33-parameters-out-of-range"
SetParam "DRS" "35"; SetParam "WS" "20.5"; Shot "34-parameters-edited"
ClickEl (Find "장치에 저장 (2개)" $AE::RootElement); Start-Sleep 1; Shot "35-parameters-confirm"
ClickEl (Find "장치에 저장" $AE::RootElement); Start-Sleep 4; Shot "36-parameters-saved"
ClickEl (Find "닫기" $AE::RootElement); Start-Sleep 2; Shot "37-parameters-done"
$p.Kill(); Start-Sleep 2
# 미리 정한 값: 정하는 창 → 시작 전 화면 → 업데이트가 끝나면 자동 저장
StartDemo '0'
ClickEl (Find "적용할 값 정하기" $win); WaitName "DRS 새 값" 20 | Out-Null; Start-Sleep 1
SetParam "DRS" "35"; SetParam "JSP" "40"; SetParam "WS" "20.5"; Shot "38-preset-edit"
ClickEl (Find "저장 (3개)" $AE::RootElement); Start-Sleep 1; Shot "43-preset-ready"
Key "{F5}"; WaitName "완료, 케이블 빼고 전원 다시 켜기" 120 | Out-Null; Start-Sleep 1; Shot "39-preset-applied"
$p.Kill(); Start-Sleep 2
Remove-Item Env:DSPU_DEMO
SetRes $old.Width $old.Height

# 펌웨어 폴더: 켤 때 .out 목록(수정시간 내림차순) → 목록에서 다른 파일 선택 → 새로 고침 → 없는 폴더
$fw = Join-Path (Split-Path $Out) "firmware"
New-Item -ItemType Directory -Force $fw | Out-Null
# 이름순 · 생성시간순과 수정시간순이 서로 다르게
$names = 'agv181_v2.3.out', 'agv181_v2.1.out', 'agv181_v2.4.out', 'agv83_v1.9.out', 'agv181_v2.2.out', 'agv83_v1.8.out', 'agv83_v1.7.out', 'agv181_v2.0.out'
for ($i = 0; $i -lt $names.Count; $i++) {
  $f = Join-Path $fw $names[$i]
  python tools/make_sample_out.py $f $i
  (Get-Item $f).CreationTime = (Get-Date).AddDays($i - 20)
  (Get-Item $f).LastWriteTime = (Get-Date).AddDays(-$i).AddMinutes(-7)
}
function StartWith([string]$folder, [string]$last) {
  @{ LastFile = $last; Recent = $last; FirmwareFolder = $folder; Theme = 'Light'; UpdateAuto = '0'; Baud = '460800'; WinW = '1000'; WinH = '720'; WinX = '0'; WinY = '0' } |
    ConvertTo-Json | Set-Content "$set\settings.json" -Encoding utf8
  $script:p = Start-Process $Exe -PassThru
  WaitApp $script:p
  [W]::SetForegroundWindow($script:p.MainWindowHandle) | Out-Null
  $script:win = $AE::FromHandle($script:p.MainWindowHandle)
}
StartWith $fw (Join-Path $fw $names[1]); Shot "28-folder-list"
ClickEl (Find $names[2] $win); Start-Sleep 1; Shot "29-folder-pick"
Remove-Item (Join-Path $fw $names[3])
Copy-Item (Join-Path $fw $names[0]) (Join-Path $fw "agv181_v2.5.out")
(Get-Item (Join-Path $fw "agv181_v2.5.out")).LastWriteTime = Get-Date
ClickEl (Find "폴더 새로 고침" $win); Start-Sleep 1; Shot "30-folder-refresh"
$p.Kill(); Start-Sleep 2
StartWith "C:\fw\none" ""; Shot "31-folder-missing"
$p.Kill(); Start-Sleep 2

# history.csv를 메모장으로 열어 캡처
$hist = Get-ChildItem "$set" -Recurse -Filter history.csv | Select-Object -First 1
if ($hist) {
  Get-Content $hist.FullName | Write-Host
  $n = Start-Process notepad.exe $hist.FullName -PassThru
  Start-Sleep 4
  $n.Refresh()
  [W]::SetForegroundWindow($n.MainWindowHandle) | Out-Null
  Shot "22-demo-history-csv"
  $n.Kill()
} else { Write-Host "history.csv not found under $set" }

