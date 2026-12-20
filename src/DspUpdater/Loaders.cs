using System;
using System.IO;
using System.Reflection;
using DspUpdater.Core;

namespace DspUpdater;

/// <summary>
/// 1단 로더 · 플래시 커널 찾기: exe 옆 loaders 폴더(시험용, 사용자가 확인한 경우만) → exe에 포함된 것.
/// 장치 RAM에서 실행되는 코드이므로, 공유 폴더 등에 놓인 외부 로더는 화면에서 확인을 받은 뒤에만 씀
/// </summary>
public static class Loaders
{
    public static string FolderPath =>
        Path.Combine(Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory, "loaders");

    /// <summary>exe 옆 loaders 폴더에 stage1.bin · kernel.bin이 있는지</summary>
    public static bool ExternalPresent =>
        File.Exists(Path.Combine(FolderPath, "stage1.bin")) && File.Exists(Path.Combine(FolderPath, "kernel.bin"));

    public static bool IsExternal(LoaderSet set) => set.Source.StartsWith("폴더", StringComparison.Ordinal);

    public static LoaderSet Load(bool allowExternal = false)
    {
        string s1 = Path.Combine(FolderPath, "stage1.bin"), k = Path.Combine(FolderPath, "kernel.bin");
        if (allowExternal && File.Exists(s1) && File.Exists(k))
            return LoaderSet.FromBytes(File.ReadAllBytes(s1), File.ReadAllBytes(k), $"폴더 ({FolderPath})");

        byte[]? es1 = Resource("Loaders.stage1.bin"), ek = Resource("Loaders.kernel.bin");
        if (es1 != null && ek != null) return LoaderSet.FromBytes(es1, ek, "프로그램에 포함");

        throw new FileNotFoundException(
            "1단 로더·플래시 커널 없음 · stage1.bin, kernel.bin을 " +
            $"{FolderPath} 에 두거나 firmware/bin에 커밋 후 재배포");
    }

    private static byte[]? Resource(string name)
    {
        using Stream? s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name);
        if (s == null) return null;
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }
}
