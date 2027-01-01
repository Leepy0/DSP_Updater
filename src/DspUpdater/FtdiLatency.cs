using System;
using System.IO;
using Microsoft.Win32;

namespace DspUpdater;

/// <summary>
/// FTDI USB-시리얼 변환기의 지연 시간(Latency Timer). 받은 데이터를 이 시간만큼 모았다가 PC에 넘기므로,
/// 짧은 응답을 하나씩 기다리는 통신은 왕복마다 이만큼 늦어짐. 기본값 16 ms, 드라이버 설정(장치 관리자)에서 1~255 ms로 바꿀 수 있음.
/// 읽기만 함: 바꾸려면 관리자 권한이 필요하고 변환기를 다시 꽂아야 적용됨
/// </summary>
public static class FtdiLatency
{
    /// <summary>이 COM 포트가 FTDI 변환기면 설정된 지연 시간(ms). FTDI가 아니거나 읽을 수 없으면 null</summary>
    public static int? Read(string port)
    {
        try
        {
            using RegistryKey? bus = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\FTDIBUS");
            if (bus == null) return null;
            foreach (string device in bus.GetSubKeyNames())
            {
                using RegistryKey? dev = bus.OpenSubKey(device);
                if (dev == null) continue;
                foreach (string instance in dev.GetSubKeyNames())
                {
                    using RegistryKey? p = dev.OpenSubKey($@"{instance}\Device Parameters");
                    if (p?.GetValue("PortName") is string name && string.Equals(name, port, StringComparison.OrdinalIgnoreCase) &&
                        p.GetValue("LatencyTimer") is int ms)
                        return ms;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
        }
        return null;
    }
}
