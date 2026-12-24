using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

using DspUpdater.Core;

namespace DspUpdater;

/// <summary>
/// 연결 막대: 포트(PC와 변환기)와 장치(변환기와 보드)를 따로 보여 줌. 어느 쪽이 끊겼는지 바로 알 수 있게.
/// 장치는 업데이트나 파라미터 작업을 시작해야 통신하므로, 그 전에는 연결됐다고 말하지 않음
/// </summary>
public partial class MainWindow
{
    private enum DeviceLink { None, Waiting, Connected, Closed, NoResponse, Failed }

    private const string IcoEmpty = "\uEA3A";

    private DeviceLink? _deviceLink;

    private void ShowPortState()
    {
        PortEmpty.Visibility = PortBox.SelectedItem == null ? Visibility.Visible : Visibility.Collapsed;
        if (SelectedPort is string p) SetPortPill(IcoOk, $"{p} 감지됨", "SystemFillColorSuccessBrush", null);
        else if (!_portsLoaded) SetPortPill(IcoSync, "포트 찾는 중", "TextFillColorSecondaryBrush", null);
        else SetPortPill(IcoWarn, _lostPort != null ? $"{_lostPort} 분리됨" : "포트 없음", "SystemFillColorCautionBrush", "SystemFillColorCautionBackgroundBrush");
    }

    private void SetDeviceLink(DeviceLink s)
    {
        if (_deviceLink == s) return;
        _deviceLink = s;
        var (icon, text, brush, back) = s switch
        {
            DeviceLink.Waiting => (IcoSync, "장치 응답 대기 중", "AccentTextFillColorPrimaryBrush", "SystemFillColorAttentionBackgroundBrush"),
            DeviceLink.Connected => (IcoOk, $"장치 연결됨 · {_liveBaud:N0} bps", "SystemFillColorSuccessBrush", "SystemFillColorSuccessBackgroundBrush"),
            DeviceLink.Closed => (IcoEmpty, "장치 연결 종료", "TextFillColorSecondaryBrush", null),
            DeviceLink.NoResponse => (IcoError, "장치 응답 없음", "SystemFillColorCriticalBrush", "SystemFillColorCriticalBackgroundBrush"),
            DeviceLink.Failed => (IcoError, "장치 통신 실패", "SystemFillColorCriticalBrush", "SystemFillColorCriticalBackgroundBrush"),
            _ => (IcoEmpty, "장치 연결 전", "TextFillColorSecondaryBrush", (string?)null),
        };
        SetPill(DevicePill, DevicePillIcon, DevicePillText, icon, text, brush, back);
        LinkLine.SetResourceReference(Border.BackgroundProperty,
            s == DeviceLink.Connected ? "SystemFillColorSuccessBrush" : "ControlStrongStrokeColorDefaultBrush");
    }

    /// <summary>실패한 곳 표시: 포트를 못 열었으면 포트 쪽, 열었으면 장치 쪽</summary>
    private void ShowLinkFailure(Exception ex, bool opened)
    {
        if (!opened)
        {
            SetPortPill(IcoError, ex is UnauthorizedAccessException ? $"{SelectedPort} 사용 중" : $"{SelectedPort} 열기 실패",
                "SystemFillColorCriticalBrush", "SystemFillColorCriticalBackgroundBrush");
            SetDeviceLink(DeviceLink.None);
        }
        else if (ex is LinkException { NoResponse: true }) SetDeviceLink(DeviceLink.NoResponse);
        else if (ex is LinkException or IOException or TimeoutException or UnauthorizedAccessException) SetDeviceLink(DeviceLink.Failed);
    }

    /// <summary>작업이 끝나 포트를 닫음: 연결됐던 장치는 '종료', 기다리다 멈췄으면 '연결 전'. 실패 표시는 그대로 둠</summary>
    private void EndDeviceLink()
    {
        if (_deviceLink == DeviceLink.Connected) SetDeviceLink(DeviceLink.Closed);
        else if (_deviceLink == DeviceLink.Waiting) SetDeviceLink(DeviceLink.None);
    }

    private void SetPortPill(string icon, string text, string brush, string? back) =>
        SetPill(PortPill, PortPillIcon, PortPillText, icon, text, brush, back);

    private static void SetPill(Border pill, TextBlock icon, TextBlock label, string glyph, string text, string brush, string? back)
    {
        icon.Text = glyph;
        label.Text = text;
        icon.SetResourceReference(TextBlock.ForegroundProperty, brush);
        // 바탕을 칠한 상태는 테두리도 같은 색: 옅은 바탕만으로는 밝은 화면에서 구분이 안 됨
        pill.SetResourceReference(Border.BorderBrushProperty, back != null ? brush : "ControlStrokeColorDefaultBrush");
        if (back != null) pill.SetResourceReference(Border.BackgroundProperty, back);
        else pill.Background = Brushes.Transparent;
    }
}
