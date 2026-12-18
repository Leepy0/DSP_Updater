namespace DspUpdater.Core;

/// <summary>TMS320F2808 메모리 배치와 클럭 계산 (주소는 16비트 워드 단위)</summary>
public static class F2808
{
    public const uint FlashStart = 0x3E8000;
    public const uint FlashEnd = 0x3F7FFF;          // 포함
    public const uint SectorWords = 0x4000;
    public const uint EntryPoint = 0x3F7FF6;        // BEGIN (code_start), 2워드
    public const uint CsmPwlStart = 0x3F7FF8;       // CSM 암호 8워드
    public const uint CsmPwlEnd = 0x3F7FFF;

    public const uint Stage1ConfigAddr = 0x00B800;
    public const ushort Stage1ConfigMagic = 0x5331;      // 'S1'
    public const uint KernelConfigAddr = 0x008000;
    public const ushort KernelConfigMagic = 0x4B31;      // 'K1'

    /// <summary>섹터 이름과 Flash API 마스크. D가 가장 낮은 주소</summary>
    public static readonly (char Name, uint Start, ushort Mask)[] Sectors =
    {
        ('D', 0x3E8000, 0x0008),
        ('C', 0x3EC000, 0x0004),
        ('B', 0x3F0000, 0x0002),
        ('A', 0x3F4000, 0x0001),
    };

    public static int SectorIndex(uint addr) => addr is < FlashStart or > FlashEnd ? -1 : (int)((addr - FlashStart) / SectorWords);

    public static bool InFlash(uint addr) => addr is >= FlashStart and <= FlashEnd;

    /// <summary>SYSCLK = OSCCLK × DIV / 2 (F280x PLLCR). 목표 이하에서 가장 가까운 DIV(1~10)</summary>
    public static int PllDiv(double oscMHz, double sysclkMHz)
    {
        int div = (int)Math.Floor(2 * sysclkMHz / oscMHz + 1e-9);
        return Math.Clamp(div, 1, 10);
    }

    public static double SysclkMHz(double oscMHz, int div) => oscMHz * div / 2;

    /// <summary>BRR = LSPCLK / (8 × baud) − 1. 실제 보율과 오차(%)</summary>
    public static (ushort Brr, double Actual, double ErrorPct) Brr(double lspclkHz, int baud)
    {
        double brr = Math.Round(lspclkHz / (8.0 * baud) - 1);
        brr = Math.Clamp(brr, 1, 0xFFFF);
        double actual = lspclkHz / ((brr + 1) * 8);
        return ((ushort)brr, actual, (actual - baud) / baud * 100);
    }
}
