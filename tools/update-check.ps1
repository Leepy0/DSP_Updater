# 프로그램 업데이트를 실제 최신 릴리스로 시험하고 화면을 캡처 (Windows 러너용, hosts 파일을 바꾸므로 개인 PC에서 실행하지 말 것)
param([string]$Exe, [string]$Dir = "shots")
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/capture-lib.ps1"

$set = "$env:LOCALAPPDATA\DspUpdater"
$app = "C:\dspu-update\DspUpdater.exe"
$hosts = "$env:SystemRoot\System32\drivers\etc\hosts"
$hostsText = [IO.File]::ReadAllText($hosts)
$failed = @()
function Check([bool]$ok, [string]$what) {
  Write-Host "$(if ($ok) { 'OK  ' } else { 'FAIL' }) $what"
  if (-not $ok) { $script:failed += $what }
}
# 새로 설치한 상태로 시작
function StartApp([string]$theme) {
  Get-Process DspUpdater -ErrorAction SilentlyContinue | Stop-Process -Force
  Start-Sleep 1
  Remove-Item (Split-Path $app), $set -Recurse -Force -ErrorAction SilentlyContinue
  New-Item -ItemType Directory -Force (Split-Path $app), $set | Out-Null
  Copy-Item $Exe $app
  @{ Theme = $theme; UpdateAuto = '1'; WinW = '1000'; WinH = '720'; WinX = '0'; WinY = '0' } | ConvertTo-Json | Set-Content "$set\settings.json" -Encoding utf8
  $script:p = Start-Process $app -PassThru
  WaitApp $script:p
  [W]::SetForegroundWindow($script:p.MainWindowHandle) | Out-Null
  Start-Sleep 6   # 시작 3초 뒤 자동 확인
}
# 정보 창을 열고 돌려줌
function OpenAbout { Key "{F1}"; Start-Sleep 1; return (Find "프로그램 정보" $AE::RootElement) }
function WaitIn($root, [string]$name, [int]$sec) {
  $c = New-Object System.Windows.Automation.PropertyCondition($AE::NameProperty, $name)
  for ($i = 0; $i -lt $sec * 4; $i++) {
    if ($root.FindFirst($TS::Descendants, $c)) { return $true }
    Start-Sleep -Milliseconds 250
  }
  return $false
}
function Texts($root) {
  $c = New-Object System.Windows.Automation.PropertyCondition($AE::ControlTypeProperty, [System.Windows.Automation.ControlType]::Text)
  return @($root.FindAll($TS::Descendants, $c) | ForEach-Object { $_.Current.Name })
}

try {
  # 1) 새 버전 안내 (밝은 · 어두운 테마)
  StartApp 'Dark'; $about = OpenAbout; Shot "51-update-available-dark"
  StartApp 'Light'; $about = OpenAbout; Shot "50-update-available"
  Check ([bool]((Texts $about) -match '^필수 ')) "건너뛴 버전의 필수 안내 표시"

  # 2) 파일 서버가 막힘: 이유가 보이고 프로그램은 그대로
  Add-Content $hosts "`n127.0.0.1 release-assets.githubusercontent.com`n127.0.0.1 objects.githubusercontent.com"
  ipconfig /flushdns | Out-Null
  Start-Sleep 100   # 이미 맺은 연결이 정리될 때까지
  ClickEl (Find "업데이트" $about)
  Start-Sleep 12; Shot "52-update-failed"
  Check ([bool]((Texts $about) -match '^업데이트 실패: ')) "실패 이유 표시"
  Check (-not $p.HasExited) "실패해도 프로그램 유지"
  [IO.File]::WriteAllText($hosts, $hostsText); ipconfig /flushdns | Out-Null

  # 3) 장치 작업 중(장치 대기): 받기만 하고 다시 시작하지 않음
  $env:DSPU_DEMO = $null
  StartApp 'Light'
  Key "^e"; Start-Sleep 2; Shot "53-device-busy"
  $about = OpenAbout
  ClickEl (Find "업데이트" $about)
  Check (WaitIn $about "다시 시작해 적용" 40) "작업 중 받기 완료"
  Start-Sleep 3; Shot "54-update-deferred"
  Check ([bool]((Texts $about) -match '장치 작업 중')) "미룬 이유 표시"
  Check (-not $p.HasExited) "장치 작업 중에는 다시 시작하지 않음"

  # 4) 업데이트 한 번으로 받기 · 교체 · 다시 시작
  StartApp 'Light'; $about = OpenAbout
  $latest = ((Texts $about) -match '^새 버전 (\S+) 있음$')[0] -replace '^새 버전 (\S+) 있음$', '$1'
  $old = $p.Id
  ClickEl (Find "업데이트" $about)
  Start-Sleep -Milliseconds 300; Shot "55-update-downloading"
  $new = $null
  for ($i = 0; $i -lt 60 -and -not $new; $i++) { Start-Sleep 1; $new = Get-Process DspUpdater -ErrorAction SilentlyContinue | Where-Object Id -ne $old }
  Check ([bool]$new) "업데이트 후 자동으로 다시 시작"
  if ($new) { WaitApp $new; Shot "56-update-restarted" }
  $ver = (Get-Item $app).VersionInfo.ProductVersion
  Check ($latest -and $ver.StartsWith($latest)) "실행 파일 교체: $ver (안내한 버전 $latest)"
  Check ($p.HasExited) "이전 프로그램 종료"
}
finally {
  [IO.File]::WriteAllText($hosts, $hostsText)
  Get-Process DspUpdater -ErrorAction SilentlyContinue | Stop-Process -Force
  Remove-Item $set -Recurse -Force -ErrorAction SilentlyContinue
}
if ($failed) { throw "실패 $($failed.Count)건: $($failed -join ', ')" }
