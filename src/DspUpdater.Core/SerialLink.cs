using System.IO.Ports;

namespace DspUpdater.Core;

/// <summary>직렬 통신 추상화 (실제 COM 포트, 테스트용 가상 장치)</summary>
public interface ISerialLink : IDisposable
{
    int BaudRate { get; }
    void SetBaud(int baud);
    void Write(ReadOnlySpan<byte> data);

    /// <summary>한 바이트 읽기. 시간 초과면 -1</summary>
    int ReadByte(int timeoutMs);

    void DiscardInput();

    /// <summary>보낸 바이트가 선로로 다 나갈 때까지 대기</summary>
    void Drain();
}

public sealed class SerialPortLink : ISerialLink
{
    private readonly SerialPort _port;

    public SerialPortLink(string portName, int baud)
    {
        _port = new SerialPort(portName, baud, Parity.None, 8, StopBits.One)
        {
            Handshake = Handshake.None,
            DtrEnable = false,
            RtsEnable = false,
            ReadBufferSize = 64 * 1024,
            WriteBufferSize = 8 * 1024,
            WriteTimeout = 5000,
        };
        _port.Open();
    }

    public int BaudRate => _port.BaudRate;

    public void SetBaud(int baud)
    {
        Drain();
        _port.BaudRate = baud;
    }

    public void Write(ReadOnlySpan<byte> data)
    {
        byte[] buf = data.ToArray();
        _port.Write(buf, 0, buf.Length);
    }

    public int ReadByte(int timeoutMs)
    {
        _port.ReadTimeout = Math.Max(1, timeoutMs);
        try
        {
            return _port.ReadByte();
        }
        catch (TimeoutException)
        {
            return -1;
        }
    }

    public void DiscardInput() => _port.DiscardInBuffer();

    public void Drain()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (_port.BytesToWrite > 0 && sw.ElapsedMilliseconds < 2000) Thread.Sleep(1);
        // 하드웨어 송신 FIFO(16바이트) 비우는 시간
        Thread.Sleep(Math.Max(2, 16 * 10 * 1000 / _port.BaudRate + 1));
    }

    public void Dispose()
    {
        try
        {
            if (_port.IsOpen) _port.Close();
        }
        catch (IOException)
        {
            // USB-시리얼 분리 등
        }
        _port.Dispose();
    }

    public static string[] PortNames() => SerialPort.GetPortNames().Distinct().OrderBy(PortOrder).ToArray();

    private static int PortOrder(string name) => int.TryParse(name.AsSpan(3), out int n) ? n : 999;
}
