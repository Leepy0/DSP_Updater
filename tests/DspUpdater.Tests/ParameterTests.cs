using DspUpdater.Core;

namespace DspUpdater.Tests;

public class ParameterTests
{
    // 레거시 기본값 (1~45)
    private static readonly short[] Defaults =
    [
        30, 25, 13, 0, 0, 1, 11, 11, 10, 0, 50, 10, 20, 0, 0, 0, 22, 5, 35, 0, 0, 202, 40, 60, 3, 181, 0, 7, 1, 0,
        0, 0, 0, 54, 5, 5, 0, 0, 0, 5, 0, 0, 0, 0, 11,
    ];

    private static ushort[] Words(bool newApp = false)
    {
        var w = Enumerable.Repeat((ushort)0xFFFF, 128).ToArray();
        for (int i = 0; i < Defaults.Length; i++) w[i + 1] = (ushort)Defaults[i];
        w[104] = w[105] = w[106] = 0;
        if (newApp) w[50] = ParamTable.NewAppMarker;
        w[0] = ParamTable.Checksum(w);
        return w;
    }

    private static ParamDef Def(int addr, bool newApp = false) => (newApp ? ParamTable.NewApp : ParamTable.Legacy).Single(d => d.Addr == addr);

    [Fact]
    public void Table_FollowsLegacyMenuOrder()
    {
        int[] Group(ParamGroup g) => ParamTable.Legacy.Where(d => d.Group == g).Select(d => d.Addr).ToArray();
        Assert.Equal([1, 2, 3, 7, 8, 14, 17, 19, 22, 23, 24, 25, 26, 28, 32], Group(ParamGroup.Use));
        Assert.Equal([4, 5, 6, 9, 10, 11, 12, 13, 15, 16, 18, 20, 21, 29, 30, 31, 33, 34, 35, 36, 37, 38, 39, 40, 41, 42, 43, 44, 45], Group(ParamGroup.Oth));
        Assert.Equal([27, 104, 105, 106], Group(ParamGroup.Lamp));
        // 앱이 한계를 검사하는 1~45가 빠짐없이 한 번씩
        Assert.Equal(Enumerable.Range(1, 45), ParamTable.Legacy.Where(d => d.InSum).Select(d => d.Addr).Order());
        Assert.Equal(ParamTable.Legacy.Select(d => (d.Addr, d.Group)), ParamTable.NewApp.Select(d => (d.Addr, d.Group)));
    }

    [Theory]
    [InlineData(7, 55, true, true)]
    [InlineData(7, 56, false, false)]
    [InlineData(7, 60, false, false)]
    [InlineData(7, 155, true, false)]       // 앱은 백의 자리를 검사하지 않지만 새 입력으로는 받지 않음
    [InlineData(7, -1, false, false)]
    [InlineData(17, 22, true, true)]
    [InlineData(17, 23, false, false)]
    [InlineData(42, 11, true, true)]
    [InlineData(42, 12, false, false)]
    [InlineData(1, 7, true, true)]
    [InlineData(1, 6, false, false)]
    [InlineData(1, 61, false, false)]
    [InlineData(43, -999, true, true)]
    public void Limits_MatchApp(int addr, int value, bool app, bool input)
    {
        Assert.Equal(app, Def(addr).AppAccepts((short)value));
        Assert.Equal(input, Def(addr).Allows((short)value));
    }

    [Theory]
    [InlineData(22, 202, "20.2")]
    [InlineData(10, -9, "-0.9")]
    [InlineData(43, -5, "-0.05")]
    [InlineData(7, 1, "01")]
    [InlineData(6, 1, "ON")]
    [InlineData(6, 0, "OFF")]
    [InlineData(1, 30, "30")]
    public void Text_LooksLikeFnd_AndRoundTrips(int addr, int raw, string text)
    {
        ParamDef d = Def(addr);
        Assert.Equal(text, d.Format((short)raw));
        Assert.True(d.TryParse(text, out short back));
        Assert.Equal(raw, back);
    }

    [Theory]
    [InlineData(1, 30, 1, 31)]
    [InlineData(1, 60, 1, 60)]
    [InlineData(1, 55, 10, 60)]
    [InlineData(1, 99, 1, 60)]      // 범위 밖에서 시작하면 한계로
    [InlineData(1, 0, 1, 7)]
    [InlineData(7, 5, 1, 10)]       // 06~09는 없는 값
    [InlineData(7, 10, -1, 5)]
    [InlineData(7, 11, 10, 21)]
    [InlineData(7, 55, 1, 55)]
    [InlineData(6, 0, 1, 1)]
    [InlineData(43, 0, -1, -1)]
    public void Step_StaysAllowed(int addr, int from, int delta, int to)
    {
        Assert.Equal(to, Def(addr).Step((short)from, delta));
        Assert.True(Def(addr).Allows((short)to));
    }

    [Theory]
    [InlineData(22, "20.25")]
    [InlineData(1, "30.5")]
    [InlineData(1, "")]
    [InlineData(1, "abc")]
    [InlineData(1, "99999")]
    [InlineData(1, "1e2")]
    [InlineData(1, "79228162514264337593543950335")]
    public void Text_Rejected(int addr, string text) => Assert.False(Def(addr).TryParse(text, out _));

    [Fact]
    public void NewAppMarker_SelectsNewLimitsAndNames()
    {
        Assert.Equal("ACD", ParamTable.For(Words()).Single(d => d.Addr == 28).Name);
        Assert.Equal("SPN", ParamTable.For(Words(newApp: true)).Single(d => d.Addr == 28).Name);
        Assert.False(Def(3, newApp: true).Allows(26));
        Assert.True(Def(3).Allows(26));
        Assert.Equal("202", Def(22, newApp: true).Format(202));
        ushort[] w = Words();
        w[26] = 601;
        Assert.Equal(["ED", "EV_"], ParamTable.For(w).Where(d => d.Addr is 28 or 30).Select(d => d.Name));
    }

    [Fact]
    public void Plan_ChecksumAndInvalid()
    {
        ushort[] w = Words();
        ParamPlan p = ParamTable.Plan(w, new Dictionary<int, short> { [1] = 35, [2] = 25 });
        Assert.Equal([1], p.Changed.Select(d => d.Addr));       // 같은 값은 바뀐 것이 아님
        Assert.Empty(p.Invalid);
        Assert.Equal((ushort)(w[0] + 5), p.Words[0]);

        Assert.Equal([1], ParamTable.Plan(w, new Dictionary<int, short> { [1] = 99 }).Invalid.Select(d => d.Addr));

        // 고치지 않은 값이 범위 밖이어도 막음 (앱이 전체를 기본값으로 되돌림)
        w[12] = 2;
        Assert.Equal([12], ParamTable.Plan(w, new Dictionary<int, short> { [1] = 35 }).Invalid.Select(d => d.Addr));
        Assert.Empty(ParamTable.Plan(w, new Dictionary<int, short> { [12] = 10 }).Invalid);
    }

    [Fact]
    public void Plan_LampOnly_KeepsChecksum()
    {
        ushort[] w = Words();
        ParamPlan p = ParamTable.Plan(w, new Dictionary<int, short> { [104] = 12 });
        Assert.Equal(w[0], p.Words[0]);
        Assert.Equal(12, p.Words[104]);
        Assert.NotEmpty(ParamTable.Plan(w, new Dictionary<int, short> { [104] = 37 }).Invalid);
    }

    [Fact]
    public void Backup_RoundTrips_AndRejectsDamage()
    {
        ushort[] w = Words();
        string text = ParamBackup.ToText(w, new DateTime(2026, 1, 2));
        Assert.Equal(w, ParamBackup.Parse(text));
        Assert.Throws<InvalidDataException>(() => ParamBackup.Parse(""));
        Assert.Throws<InvalidDataException>(() => ParamBackup.Parse("a,b"));
        Assert.Throws<InvalidDataException>(() => ParamBackup.Parse(text[..^10]));
        Assert.Throws<InvalidDataException>(() => ParamBackup.Parse(text + "3,0001"));
    }

    private static (SimulatedDevice Dev, ushort[] Flash) Device()
    {
        LoaderSet l = TestImages.Loaders();
        var dev = new SimulatedDevice(l.Stage1.Entry, l.Kernel.Entry);
        Words().CopyTo(dev.Eeprom!, 0);
        return (dev, dev.Flash.ToArray());
    }

    private static UpdateSession Connect(SimulatedDevice dev)
    {
        var s = new UpdateSession(dev, TestImages.Loaders(), null, new UpdateOptions { TargetBaud = 460800 });
        s.CheckSetup();
        s.Connect(CancellationToken.None);
        return s;
    }

    [Fact]
    public void ParametersOnly_WritesChangedWords_FlashUntouched()
    {
        var (dev, flash) = Device();
        UpdateSession s = Connect(dev);
        Assert.Equal(181, s.Agv!.Type);
        ParameterSession ps = s.Parameters();
        Assert.True(ps.CanWrite);
        ushort[] w = ps.Read();
        ParamPlan plan = ParamTable.Plan(w, new Dictionary<int, short> { [1] = 35, [26] = 182 });
        ushort[] back = ps.Write(w, plan.Words);
        Assert.Equal(plan.Words, back);
        Assert.Equal([1, 26, 0], dev.EepromWrites);     // 체크섬이 마지막
        Assert.True(AgvIdentity.Parse(dev.Eeprom!).ChecksumOk);
        Assert.Equal(flash, dev.Flash);
        Assert.Equal(0, dev.EraseCount);
        // 같은 연결에서 다시 읽고 쓰기
        ushort[] w2 = ps.Read();
        ps.Write(w2, ParamTable.Plan(w2, new Dictionary<int, short> { [1] = 30 }).Words);
        Assert.Equal(30, dev.Eeprom![1]);
    }

    [Fact]
    public void AfterUpdate_SameLink_CanEdit()
    {
        var (dev, s, img) = Sim.Make(new UpdateOptions { TargetBaud = 460800 });
        Words().CopyTo(dev.Eeprom!, 0);
        s.Run(CancellationToken.None);
        ParameterSession ps = s.Parameters();
        ushort[] w = ps.Read();
        ps.Write(w, ParamTable.Plan(w, new Dictionary<int, short> { [25] = 9 }).Words);
        Assert.Equal(9, dev.Eeprom![25]);
        Sim.AssertFlashMatches(dev, img);
    }

    [Fact]
    public void LostWriteResponse_DoesNotWriteTwice()
    {
        var (dev, _) = Device();
        ParameterSession ps = Connect(dev).Parameters();
        ushort[] w = ps.Read();
        dev.DropResponses[Cmd.EeWrite] = 2;
        ps.Write(w, ParamTable.Plan(w, new Dictionary<int, short> { [1] = 35 }).Words);
        Assert.Equal([1, 0], dev.EepromWrites);
    }

    [Fact]
    public void WriteFailure_NamesAddress()
    {
        var (dev, _) = Device();
        ParameterSession ps = Connect(dev).Parameters();
        ushort[] w = ps.Read();
        dev.EepromStuckAddress = 12;
        var ex = Assert.Throws<EepromVerifyException>(() => ps.Write(w, ParamTable.Plan(w, new Dictionary<int, short> { [12] = 15 }).Words));
        Assert.Equal(12, ex.Address);
    }

    [Fact]
    public void ChangedSinceRead_WritesNothing()
    {
        var (dev, _) = Device();
        ParameterSession ps = Connect(dev).Parameters();
        ushort[] w = ps.Read();
        dev.Eeprom![5] = 7;
        Assert.Throws<EepromChangedException>(() => ps.Write(w, ParamTable.Plan(w, new Dictionary<int, short> { [1] = 35 }).Words));
        Assert.Empty(dev.EepromWrites);
    }

    [Fact]
    public void OldKernel_IsReadOnly()
    {
        var (dev, _) = Device();
        dev.KernelMinor = 2;
        ParameterSession ps = Connect(dev).Parameters();
        Assert.False(ps.CanWrite);
        Assert.Equal(Words(), ps.Read());
    }

    // ───────────── 돌고 있는 커널에 이어서 연결 ─────────────

    private static int VirtualMs(SimulatedDevice dev, Action a)
    {
        double t = dev.NowMs;
        a();
        return (int)(dev.NowMs - t);
    }

    [Theory]
    [InlineData(115200, 115200)]
    [InlineData(460800, 460800)]
    [InlineData(230400, 460800)]
    [InlineData(625000, 625000)]
    [InlineData(625000, 460800)]
    [InlineData(625000, 115200)]
    [InlineData(115200, 625000)]
    [InlineData(460800, 625000)]
    [InlineData(460800, 115200)]
    public void SecondConnect_WithoutPowerCycle_JoinsKernel(int first, int second)
    {
        var (dev, _) = Device();
        UpdateSession Open(int baud)
        {
            var s = new UpdateSession(dev, TestImages.Loaders(), null, new UpdateOptions { TargetBaud = baud, WaitDeviceSeconds = 2 });
            s.Connect(CancellationToken.None);
            return s;
        }
        ParameterSession a = Open(first).Parameters();
        ushort[] w = a.Read();
        a.Write(w, ParamTable.Plan(w, new Dictionary<int, short> { [1] = 35 }).Words);

        int ms = VirtualMs(dev, () => Assert.Equal(second, Open(second).CurrentBaud));
        Assert.True(ms < 2700, $"{ms} ms");     // 커널 찾기 전 1.5초 대기 포함. 1단 로더를 다시 보내면 1초를 훨씬 더 넘음
        ParameterSession b = Open(second).Parameters();
        Assert.True(b.CanWrite);
        ushort[] w2 = b.Read();
        Assert.Equal(35, w2[1]);
        b.Write(w2, ParamTable.Plan(w2, new Dictionary<int, short> { [1] = 40 }).Words);
        Assert.Equal(40, dev.Eeprom![1]);
    }

    /// <summary>
    /// 커널은 최근 응답을 seq로 보관함. 새 연결의 seq가 앞 연결의 EEWRITE와 겹쳐도 새 명령이 실제로 실행되어야 함
    /// </summary>
    [Fact]
    public void Join_NeverReplaysOldResponses()
    {
        for (int used = 0; used < 40; used++)
        {
            var (dev, _) = Device();
            Connect(dev);
            var old = new DeviceClient(dev);
            for (int i = 0; i < used; i++) old.EeWrite(1, [(ushort)(30 + i % 2)]);
            UpdateSession s = Connect(dev);
            ParameterSession ps = s.Parameters();
            for (short v = 41; v < 50; v++)
            {
                ushort[] w = ps.Read();
                ps.Write(w, ParamTable.Plan(w, new Dictionary<int, short> { [1] = v }).Words);
                Assert.Equal(v, (short)dev.Eeprom![1]);
            }
        }
    }

    [Fact]
    public void UpdateAfterParameters_JoinsKernel()
    {
        var (dev, _) = Device();
        Connect(dev);
        FirmwareImage img = Sim.Make(new UpdateOptions()).Image;
        var s = new UpdateSession(dev, TestImages.Loaders(), img, new UpdateOptions { TargetBaud = 460800, WaitDeviceSeconds = 2 });
        s.Run(CancellationToken.None);
        Sim.AssertFlashMatches(dev, img);
    }

    /// <summary>도는 커널에 625,000으로 붙으려다 안 되면 460,800 (이미 460,800이면 유지). 커널 RAM은 그대로</summary>
    [Theory]
    [InlineData(115200, 500_000, int.MaxValue)]
    [InlineData(460800, 500_000, int.MaxValue)]
    [InlineData(115200, int.MaxValue, 500_000)]
    [InlineData(460800, int.MaxValue, 500_000)]
    public void Join625000_Unsupported_Uses460800(int first, int portMax, int longFrames)
    {
        var (dev, _) = Device();
        new UpdateSession(dev, TestImages.Loaders(), null, new UpdateOptions { TargetBaud = first, WaitDeviceSeconds = 2 }).Connect(CancellationToken.None);
        (dev.PortMaxBaud, dev.MaxBaudLongFrames) = (portMax, longFrames);
        FirmwareImage img = Sim.Make(new UpdateOptions()).Image;
        var s = new UpdateSession(dev, TestImages.Loaders(), img, new UpdateOptions { TargetBaud = 625000, WaitDeviceSeconds = 2 });
        Assert.Equal(460800, s.Run(CancellationToken.None).Baud);
        Sim.AssertFlashMatches(dev, img);
    }

    /// <summary>115,200 bps가 상한인 COM 포트: 커널을 찾다가 멈추지 않고, 그 속도로 연결</summary>
    [Fact]
    public void SlowPort_ConnectsAndJoins()
    {
        var (dev, _) = Device();
        dev.PortMaxBaud = 115200;
        Assert.Equal(115200, Connect(dev).CurrentBaud);
        Assert.Equal(115200, Connect(dev).CurrentBaud);
        dev.NoResponse = true;
        var s = new UpdateSession(dev, TestImages.Loaders(), null, new UpdateOptions { TargetBaud = 460800, WaitDeviceSeconds = 1 });
        Assert.True(Assert.Throws<LinkException>(() => s.Connect(CancellationToken.None)).NoResponse);
    }

    /// <summary>전원을 그대로 둔 같은 장치에 펌웨어 업데이트를 연달아: 같은 파일이면 생략, 장치 내용이 다르면 다시 씀</summary>
    [Fact]
    public void UpdateTwice_WithoutPowerCycle()
    {
        var opt = new UpdateOptions { TargetBaud = 460800, WaitDeviceSeconds = 2 };
        var (dev, first, img) = Sim.Make(opt);
        Assert.False(first.Run(CancellationToken.None).Unchanged);
        Assert.True(new UpdateSession(dev, TestImages.Loaders(), img, opt).Run(CancellationToken.None).Unchanged);
        for (int i = 0; i < 100; i++) dev.Flash[i] ^= 0x5555;       // 다른 펌웨어가 든 것처럼
        Assert.False(new UpdateSession(dev, TestImages.Loaders(), img, opt).Run(CancellationToken.None).Unchanged);
        Sim.AssertFlashMatches(dev, img);
    }

    [Fact]
    public void ContinuousWork_DoesNotJoinFinishedDevice()
    {
        var (dev, _) = Device();
        Connect(dev);
        var s = new UpdateSession(dev, TestImages.Loaders(), null, new UpdateOptions { TargetBaud = 460800, WaitDeviceSeconds = 1, ReuseKernel = false });
        Assert.True(Assert.Throws<LinkException>(() => s.Connect(CancellationToken.None)).NoResponse);
    }

    [Fact]
    public void OldRunningKernel_IsResetAndReloaded()
    {
        var (dev, _) = Device();
        dev.KernelMinor = 2;
        Connect(dev);
        dev.KernelMinor = 2;
        var log = new List<string>();
        var s = new UpdateSession(dev, TestImages.Loaders(), null, new UpdateOptions { TargetBaud = 460800, WaitDeviceSeconds = 2 }, null, (_, m) => log.Add(m));
        s.Connect(CancellationToken.None);
        Assert.Contains(log, m => m.Contains("장치 리셋"));
        Assert.Contains(log, m => m.Contains("ROM 부트로더 응답"));
    }

    // ───────────── 업데이트 후 적용할 값 ─────────────

    private static ParamPreset Preset(params (int Addr, short Value)[] v) => new(false, v.ToDictionary(x => x.Addr, x => x.Value));

    [Fact]
    public void Preset_RoundTrips_AndDropsBadText()
    {
        ParamPreset p = Preset((1, 35), (43, -5), (22, 205));
        ParamPreset back = ParamPreset.Parse(p.ToText());
        Assert.Equal(p.ToText(), back.ToText());
        Assert.Equal(["DRS 35", "WS 20.5", "C- -0.05"], back.Texts);
        foreach (string bad in new[] { "", "x", "legacy;1", "legacy;1=99", "legacy;1=35;1=36", "legacy;25=3", "legacy;1=35;200=1" })
            Assert.Empty(ParamPreset.Parse(bad).Values);
        Assert.DoesNotContain(ParamPreset.Table(false), d => d.Addr == 25);
    }

    [Fact]
    public void Preset_ChangesOnlyChosenValues()
    {
        ushort[] w = Words();
        var (plan, problem) = Preset((1, 35), (2, 25)).Check(w);
        Assert.Null(problem);
        Assert.Equal([1], plan!.Changed.Select(d => d.Addr));
        for (int a = 2; a < w.Length; a++) Assert.Equal(w[a], plan.Words[a]);
    }

    [Fact]
    public void Preset_WritesNothing_WhenDeviceDoesNotFit()
    {
        Assert.NotNull(Preset((28, 7)).Check(Words(newApp: true)).Problem);      // 새 앱에서는 최저 속도
        Assert.NotNull(Preset((3, 40)).Check(Words(newApp: true)).Problem);      // 새 앱 한계 25
        Assert.NotNull(Preset((1, 35)).Check(Enumerable.Repeat((ushort)0xFFFF, 128).ToArray()).Problem);
        ushort[] w = Words();
        w[12] = 2;
        Assert.Contains("ACC", Preset((1, 35)).Check(w).Problem);
    }

    [Fact]
    public void Preset_AfterUpdate_SameValuesOnEveryDevice()
    {
        ParamPreset p = Preset((1, 35), (11, 40));
        foreach (ushort id in new ushort[] { 3, 7 })
        {
            var (dev, s, _) = Sim.Make(new UpdateOptions { TargetBaud = 460800 });
            ushort[] w = Words();
            w[25] = id;
            w[0] = ParamTable.Checksum(w);
            w.CopyTo(dev.Eeprom!, 0);
            s.Run(CancellationToken.None);
            ParameterSession ps = s.Parameters();
            ushort[] now = ps.Read();
            ps.Write(now, p.Check(now).Plan!.Words);
            Assert.Equal((35, 40, id), (dev.Eeprom![1], dev.Eeprom[11], dev.Eeprom[25]));
        }
    }
}
