namespace DspUpdater.Core;

public static class Cmd
{
    public const byte Ping = 0x01;
    public const byte Write = 0x02;
    public const byte Go = 0x03;
    public const byte Baud = 0x04;
    public const byte Erase = 0x10;
    public const byte Program = 0x11;
    public const byte Crc = 0x12;
    public const byte Reset = 0x13;
    public const byte EeRead = 0x14;
    public const byte EeWrite = 0x15;
}

public static class Status
{
    public const byte Ok = 0;
    public const byte BadLength = 1;
    public const byte BadCommand = 2;
    public const byte BadAddress = 3;
    public const byte FlashError = 4;
    public const byte VerifyError = 5;

    /// <summary>커널이 ERASE · PROG 응답의 Flash 상태 자리에 넣는 값: CSM 잠김</summary>
    public const ushort CsmLocked = 0xC5;

    public static string Describe(byte s) => s switch
    {
        Ok => "정상",
        BadLength => "길이 오류",
        BadCommand => "지원하지 않는 명령",
        BadAddress => "주소 범위 오류",
        FlashError => "플래시 API 오류",
        VerifyError => "기록 값 비교 오류",
        _ => $"알 수 없는 상태 {s}",
    };
}

/// <summary>장치가 오류 상태를 돌려줌 (재시도해도 같은 결과)</summary>
public sealed class DeviceException(byte cmd, byte status, ushort flashStatus) :
    Exception($"장치 오류: 명령 0x{cmd:X2}, {Status.Describe(status)}" +
              (status == Status.FlashError ? flashStatus == Status.CsmLocked ? " (CSM 보안 잠김)" : $" (Flash API 상태 {flashStatus})" : ""))
{
    public byte Command { get; } = cmd;
    public byte StatusCode { get; } = status;
    public ushort FlashStatus { get; } = flashStatus;

    /// <summary>CSM 암호가 0xFFFF가 아니라 커널이 플래시를 풀지 못함</summary>
    public bool CsmLocked => StatusCode == Status.FlashError && FlashStatus == Status.CsmLocked;
}

/// <summary>응답이 없거나 깨짐 (통신 문제)</summary>
public sealed class LinkException(string message, string? fix = null, string? detail = null) : Exception(message)
{
    /// <summary>현장에서 할 일 (화면에 표시). 없으면 화면이 일반 안내를 씀</summary>
    public string? Fix { get; } = fix;

    /// <summary>기록용 원문 (화면에는 Message · Fix만)</summary>
    public string? Detail { get; } = detail;

    /// <summary>장치가 아직 플래시를 지우는 중일 수 있어 전원을 끄면 안 되는 시간(초). 0이면 바로 꺼도 됨</summary>
    public int HoldPowerSeconds { get; init; }

    /// <summary>장치 대기 중 아무 응답도 없었음 (연속 작업에서 '대기 종료'로 처리)</summary>
    public bool NoResponse { get; init; }
}

/// <summary>프레임 만들기 · 읽기 (docs/protocol.md)</summary>
public static class Frame
{
    public const int MaxPayload = 4 + 2 * 512;
    public const int MaxDataWords = 512;

    public static byte[] Build(byte cmd, byte seq, ReadOnlySpan<byte> payload, bool response = false)
    {
        var f = new byte[8 + payload.Length];
        f[0] = response ? (byte)0x5A : (byte)0xA5;
        f[1] = response ? (byte)0xA5 : (byte)0x5A;
        f[2] = cmd;
        f[3] = seq;
        f[4] = (byte)payload.Length;
        f[5] = (byte)(payload.Length >> 8);
        payload.CopyTo(f.AsSpan(6));
        ushort crc = Crc.Crc16(f.AsSpan(2, 4 + payload.Length));
        f[6 + payload.Length] = (byte)crc;
        f[7 + payload.Length] = (byte)(crc >> 8);
        return f;
    }

    /// <summary>
    /// 응답 프레임 하나 읽기. 시작 표시를 찾을 때까지 앞의 잡음은 버림.
    /// 시간 초과 · CRC 불일치면 null
    /// </summary>
    public static (byte Cmd, byte Seq, byte[] Payload)? Read(ISerialLink link, int timeoutMs, bool response = true) =>
        Read(link, timeoutMs, out _, response);

    /// <summary>
    /// 응답 프레임 하나 읽기. timedOut = 시작 표시 전에 아무것도 안 옴(남은 시간을 다 씀).
    /// false인 null = 깨진 프레임(잡음 · CRC 오류 · 중간 끊김): 남은 시간 동안 다시 읽을 만함
    /// </summary>
    public static (byte Cmd, byte Seq, byte[] Payload)? Read(ISerialLink link, int timeoutMs, out bool timedOut, bool response = true)
    {
        byte s0 = response ? (byte)0x5A : (byte)0xA5, s1 = response ? (byte)0xA5 : (byte)0x5A;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int Remaining() => Math.Max(1, timeoutMs - (int)sw.ElapsedMilliseconds);
        timedOut = false;

        int prev = -1;
        while (true)
        {
            if (sw.ElapsedMilliseconds > timeoutMs)
            {
                timedOut = true;
                return null;
            }
            int b = link.ReadByte(Remaining());
            if (b < 0)
            {
                timedOut = true;
                return null;
            }
            if (prev == s0 && b == s1) break;
            prev = b;
        }
        var head = new byte[4];
        for (int i = 0; i < 4; i++)
        {
            int b = link.ReadByte(Math.Min(Remaining(), 200));
            if (b < 0) return null;
            head[i] = (byte)b;
        }
        int len = head[2] | (head[3] << 8);
        if (len > MaxPayload) return null;
        var rest = new byte[len + 2];
        // 데이터 바이트 사이 간격은 짧음: 바이트당 넉넉히 200 ms
        for (int i = 0; i < rest.Length; i++)
        {
            int b = link.ReadByte(200);
            if (b < 0) return null;
            rest[i] = (byte)b;
        }
        var all = new byte[4 + len];
        head.CopyTo(all, 0);
        Array.Copy(rest, 0, all, 4, len);
        ushort crc = (ushort)(rest[len] | (rest[len + 1] << 8));
        if (Crc.Crc16(all) != crc) return null;
        return (head[0], head[1], rest[..len]);
    }

    public static void PutU16(List<byte> p, ushort v)
    {
        p.Add((byte)v);
        p.Add((byte)(v >> 8));
    }

    public static void PutU32(List<byte> p, uint v)
    {
        PutU16(p, (ushort)v);
        PutU16(p, (ushort)(v >> 16));
    }

    public static ushort U16(ReadOnlySpan<byte> b, int at) => (ushort)(b[at] | (b[at + 1] << 8));
    public static uint U32(ReadOnlySpan<byte> b, int at) => U16(b, at) | ((uint)U16(b, at + 2) << 16);
}
