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
        Guard(() => _port.BaudRate = baud);
    }

    public void Write(ReadOnlySpan<byte> data)
    {
        byte[] buf = data.ToArray();
        Guard(() => _port.Write(buf, 0, buf.Length));
    }

    public int ReadByte(int timeoutMs)
    {
        try
        {
            _port.ReadTimeout = Math.Max(1, timeoutMs);
            return _port.ReadByte();
        }
        catch (TimeoutException)
        {
            return -1;
        }
        catch (InvalidOperationException ex)
        {
            throw Unplugged(ex);
        }
    }

    public void DiscardInput() => Guard(() => _port.DiscardInBuffer());

    /// <summary>USB-시리얼을 뽑으면 포트가 닫혀 InvalidOperationException이 남 → 통신 끊김(IOException)으로 통일</summary>
    private static void Guard(Action a)
    {
        try
        {
            a();
        }
        catch (InvalidOperationException ex)
        {
            throw Unplugged(ex);
        }
    }

    private static IOException Unplugged(Exception ex) => new("COM 포트 닫힘 (USB-시리얼 분리 또는 케이블 끊김)", ex);

    public void Drain()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            while (_port.BytesToWrite > 0 && sw.ElapsedMilliseconds < 2000) Thread.Sleep(1);
        }
        catch (InvalidOperationException ex)
        {
            throw Unplugged(ex);
        }
        // 하드웨어 송신 FIFO(16바이트) 비우는 시간
        Thread.Sleep(Math.Max(2, 16 * 10 * 1000 / _port.BaudRate + 1));
    }

    public void Dispose()
    {
        // USB-시리얼 분리 뒤에는 Close가 IOException · UnauthorizedAccessException · InvalidOperationException을 낼 수 있음.
        // 어떤 경우에도 핸들은 놓고, 원래 오류(업데이트 실패 원인)를 덮어쓰지 않게 여기서 삼킴
        try
        {
            if (_port.IsOpen) _port.Close();
        }
        catch (Exception)
        {
        }
        finally
        {
            try
            {
                _port.Dispose();
            }
            catch (Exception)
            {
            }
        }
    }

    public static string[] PortNames() => SerialPort.GetPortNames().Distinct().OrderBy(PortOrder).ToArray();

    private static int PortOrder(string name) => int.TryParse(name.AsSpan(3), out int n) ? n : 999;
}
