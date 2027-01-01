using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using DspUpdater.Core;

namespace DspUpdater;

/// <summary>COM 포트 이름과 장치 설명 (예: "COM7 · USB-SERIAL CH340")</summary>
public sealed record PortInfo(string Name, string Description)
{
    public string Display => Description.Length > 0 ? $"{Name} · {Description}" : Name;

    /// <summary>USB-시리얼 변환기로 보이는지 (블루투스 · 모뎀 · 도킹 포트보다 먼저 고름)</summary>
    public bool LooksUsbSerial =>
        Regex.IsMatch(Description, "USB|CH34|CP21|FTDI|PL23|Prolific|Silicon Labs|UART", RegexOptions.IgnoreCase) &&
        !Description.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase);

    /// <summary>시연용 가상 장치 포트. 환경 변수 DSPU_DEMO=1일 때만 목록에 나옴</summary>
    public const string DemoPort = "DEMO";

    public static bool DemoEnabled => Environment.GetEnvironmentVariable("DSPU_DEMO") == "1";

    public const string DemoDescription = "시연용 가상 장치";

    /// <summary>포트 이름만 (빠름). 장치 설명은 Enumerate가 WMI로 읽음</summary>
    public static string[] Names() => DemoEnabled ? [.. SerialPortLink.PortNames(), DemoPort] : SerialPortLink.PortNames();

    /// <summary>포트 목록 + WMI 장치 이름. WMI가 실패하면 이름만. UI 스레드 밖에서 호출</summary>
    public static IReadOnlyList<PortInfo> Enumerate()
    {
        string[] names = SerialPortLink.PortNames();
        var desc = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var searcher = new System.Management.ManagementObjectSearcher(
                "SELECT Name FROM Win32_PnPEntity WHERE Name LIKE '%(COM%)'");
            foreach (var o in searcher.Get())
            {
                string? n = o["Name"] as string;
                if (n == null) continue;
                Match m = Regex.Match(n, @"^(.*)\((COM\d+)\)\s*$");
                if (m.Success) desc[m.Groups[2].Value] = m.Groups[1].Value.Trim();
            }
        }
        catch (Exception ex) when (ex is System.Management.ManagementException or UnauthorizedAccessException
                                       or System.Runtime.InteropServices.COMException or PlatformNotSupportedException
                                       or TypeInitializationException)
        {
            // 설명 없이 이름만
        }
        var list = names.Select(n => new PortInfo(n, desc.TryGetValue(n, out string? d) ? d : "")).ToList();
        if (DemoEnabled) list.Add(new PortInfo(DemoPort, DemoDescription));
        return list;
    }
}
