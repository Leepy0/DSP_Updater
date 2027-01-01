namespace DspUpdater.Core;

/// <summary>
/// 알림 소리를 코드로 만듦 (16비트 모노 PCM WAV). Windows 기본 알림음은 PC의 소리 구성에 따라 성공과 실패가 비슷하게 들리거나
/// 꺼져 있을 수 있어, 장치 쪽에 있는 작업자가 귀로 구분할 수 있게 횟수와 높이가 다른 소리를 직접 냄
/// </summary>
public static class Tone
{
    public const int SampleRate = 22050;

    /// <summary>성공: 높은 소리 짧게 한 번</summary>
    public static byte[] Success() => Wav((1047, 200));

    /// <summary>실패 · 정지: 낮은 소리 두 번</summary>
    public static byte[] Failure() => Wav((330, 240), (0, 120), (330, 240));

    /// <summary>음을 차례로 이어 붙임. Hz가 0이면 쉼. 음의 앞뒤 8 ms는 서서히 키우고 줄임 (딱 소리 방지)</summary>
    public static byte[] Wav(params (double Hz, int Ms)[] notes)
    {
        var pcm = new List<short>();
        foreach (var (hz, ms) in notes)
        {
            int n = SampleRate * ms / 1000, ramp = Math.Min(SampleRate * 8 / 1000, n / 2);
            for (int i = 0; i < n; i++)
            {
                if (hz <= 0) { pcm.Add(0); continue; }
                double t = (double)i / SampleRate;
                // 기본음 + 3배음: 스피커가 작은 노트북에서도 묻히지 않게
                double v = Math.Sin(2 * Math.PI * hz * t) + 0.3 * Math.Sin(2 * Math.PI * 3 * hz * t);
                double gain = ramp == 0 ? 1 : Math.Min(1, Math.Min((double)i / ramp, (double)(n - 1 - i) / ramp));
                pcm.Add((short)(v / 1.3 * gain * 0.6 * short.MaxValue));
            }
        }
        using var ms2 = new MemoryStream();
        using (var w = new BinaryWriter(ms2, System.Text.Encoding.ASCII, leaveOpen: true))
        {
            int bytes = pcm.Count * 2;
            w.Write("RIFF"u8);
            w.Write(36 + bytes);
            w.Write("WAVEfmt "u8);
            w.Write(16);
            w.Write((short)1);              // PCM
            w.Write((short)1);              // 모노
            w.Write(SampleRate);
            w.Write(SampleRate * 2);        // 초당 바이트
            w.Write((short)2);              // 블록 크기
            w.Write((short)16);             // 비트
            w.Write("data"u8);
            w.Write(bytes);
            foreach (short v in pcm) w.Write(v);
        }
        return ms2.ToArray();
    }
}
