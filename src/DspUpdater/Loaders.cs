using System;
using System.IO;
using System.Reflection;
using DspUpdater.Core;

namespace DspUpdater;

/// <summary>1단 로더 · 플래시 커널 찾기: exe 옆 loaders 폴더 → exe에 포함된 것</summary>
public static class Loaders
{
    public static string FolderPath =>
        Path.Combine(Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory, "loaders");

    public static LoaderSet Load()
    {
        string s1 = Path.Combine(FolderPath, "stage1.bin"), k = Path.Combine(FolderPath, "kernel.bin");
        if (File.Exists(s1) && File.Exists(k))
            return LoaderSet.FromBytes(File.ReadAllBytes(s1), File.ReadAllBytes(k), $"폴더 ({FolderPath})");

        byte[]? es1 = Resource("Loaders.stage1.bin"), ek = Resource("Loaders.kernel.bin");
        if (es1 != null && ek != null) return LoaderSet.FromBytes(es1, ek, "프로그램에 포함");

        throw new FileNotFoundException(
            "1단 로더와 플래시 커널이 없습니다. firmware 폴더를 CCS로 빌드해 stage1.bin, kernel.bin을 " +
            $"{FolderPath} 에 두거나 firmware/bin에 커밋해 다시 배포하세요.");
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
