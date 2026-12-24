using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DspUpdater.Core;

namespace DspUpdater;

/// <summary>GitHub 정식 릴리스 (태그 vX.Y.Z)</summary>
public sealed record ReleaseInfo(Version Version, string Notes, string PageUrl, string AssetUrl, long Size,
                                 string? Sha256, string? Sha256Url, DateTimeOffset Published);

/// <summary>받아서 검증까지 끝난 새 exe. Path = exe 옆에 미리 복사해 둔 .new (종료할 때 이름만 바꿈)</summary>
public sealed record PendingUpdate(Version Version, string Path, string Sha256);

/// <summary>업데이트 실패: 사용자 문구(원인) + 해결</summary>
public sealed class UpdateException(string message, string fix, Exception? inner = null) : Exception(message, inner)
{
    public string Fix { get; } = fix;

    /// <summary>받아 둔 파일이 없거나 손상됨 → 다시 받아야 함</summary>
    public bool DropPending { get; init; }
}

/// <summary>
/// 자동 업데이트: GitHub 최신 정식 릴리스 확인 → 서명한 매니페스트로 SHA-256 확인 → 받기 → exe 옆 .new로 복사 → 종료할 때 이름만 바꿈.
/// 매니페스트(DspUpdater.json)는 CI가 비밀 키로 서명(DspUpdater.json.sig)하고, 프로그램은 아래 공개 키로 확인:
/// 릴리스 파일만 바꿔치기해서는(같은 곳의 해시도 함께 바꿔도) 설치되지 않음.
/// .old는 한 세대 보관해 '이전 버전으로 되돌리기'에 씀
/// </summary>
public static class Updater
{
    public const string Repo = "Leepy0/DSP_Updater";
    public const string AssetName = "DspUpdater.exe";
    private const string ManifestName = "DspUpdater.json";

    /// <summary>
    /// 매니페스트 서명 확인용 공개 키 (ECDSA P-256). 짝인 비밀 키는 저장소 Actions 비밀값 UPDATE_SIGNING_KEY에만 있음.
    /// 키를 바꿀 때는 새 공개 키를 넣은 버전을 옛 키로 서명해 한 번 배포한 뒤 비밀값을 바꿈
    /// </summary>
    public const string SigningPublicKeyPem = """
        -----BEGIN PUBLIC KEY-----
        MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAErwwikWc8c9bimSnRGbC/8qcADBD9
        mQpt0tU1YN66hAZFJSm1UehYoss95pYCHci90JvQRCsD+iS3YeskOP+ccA==
        -----END PUBLIC KEY-----
        """;

    /// <summary>받는 중 이 시간 동안 데이터가 한 바이트도 안 오면 중단</summary>
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(30);
    public static string ReleasesPage => $"https://github.com/{Repo}/releases";

    /// <summary>사용법 안내 페이지 (docs/guide, GitHub Pages)</summary>
    public const string GuidePage = "https://leepy0.github.io/DSP_Updater/";

    /// <summary>최신 정식 버전 exe 고정 주소 (버전이 바뀌어도 같음, 브라우저로 직접 받기)</summary>
    public static string DownloadUrl => $"https://github.com/{Repo}/releases/latest/download/{AssetName}";

    private const string PendingKey = "UpdatePending";
    private static readonly HttpClient Http;   // 버전(User-Agent)을 읽은 뒤 만들어야 하므로 정적 생성자에서

    static Updater()
    {
        // CI가 Version · SourceRevisionId(커밋) · BuildChannel을 넣음. InformationalVersion = "0.7.0+<커밋>"
        Assembly asm = typeof(Updater).Assembly;
        string info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";
        string[] parts = info.Split('+', 2);
        CurrentVersion = Versions.TryParse(parts[0], out Version v) ? v : Versions.Normalize(asm.GetName().Version ?? new Version(0, 0, 0));
        Commit = parts.Length > 1 && parts[1].Length >= 7 ? parts[1][..7] : null;
        Channel = asm.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "BuildChannel")?.Value ?? "";
        Http = CreateClient();
    }

    public static Version CurrentVersion { get; }
    public static string VersionText => CurrentVersion.ToString(3);
    public static string? Commit { get; }

    /// <summary>release = 정식, dev = main 테스트 빌드, local = 로컬 빌드</summary>
    public static string Channel { get; }

    public static string ChannelName => Channel switch
    {
        "release" => "정식 배포",
        "dev" => "테스트 빌드",
        _ => "로컬 빌드",
    };

    /// <summary>CI로 만든 exe만 스스로 교체 (로컬 빌드는 bin 폴더라 교체하지 않음)</summary>
    public static bool CanSelfUpdate => Channel is "release" or "dev" && ExePath != null;

    public static string? ExePath => Environment.ProcessPath;
    private static string? OldPath => ExePath != null ? ExeSwap.OldPath(ExePath) : null;

    /// <summary>원격 버전이 받을 만한 새 버전인지 (테스트 빌드는 같은 번호의 정식 배포도 받음)</summary>
    public static bool IsNewer(Version remote) => Versions.IsNewer(remote, CurrentVersion, Channel);

    private static string UpdateDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DspUpdater", "updates");

    private static HttpClient CreateClient()
    {
        // 시스템 프록시 사용 + 사내 프록시가 Windows 로그인 인증을 요구해도 통과
        var handler = new HttpClientHandler
        {
            UseProxy = true,
            DefaultProxyCredentials = CredentialCache.DefaultCredentials,
            AutomaticDecompression = DecompressionMethods.All,
        };
        var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };   // 시간 제한은 호출마다 토큰으로
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"DspUpdater/{VersionText}");
        return http;
    }

    // ───────────── 확인 ─────────────

    /// <summary>
    /// 최신 정식 릴리스 (prerelease · draft 제외). 정식 릴리스가 없거나 exe가 없으면 null.
    /// 사내망은 api.github.com이 막혀 있어 github.com 주소(매니페스트 · 리다이렉트)를 먼저 쓰고 API는 마지막에
    /// </summary>
    public static async Task<ReleaseInfo?> GetLatestAsync(CancellationToken ct)
    {
        Exception? first = null;
        foreach (Func<CancellationToken, Task<ReleaseInfo?>> source in new Func<CancellationToken, Task<ReleaseInfo?>>[]
                 { FromManifestAsync, FromRedirectAsync, FromApiAsync })
        {
            try
            {
                ReleaseInfo? r = await source(ct);
                if (r != null) return r;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                first ??= ex;   // 다음 방법으로
            }
        }
        if (first != null) throw first;
        return null;
    }

    /// <summary>릴리스에 함께 올린 DspUpdater.json (버전 · SHA-256 · 크기 · 변경 내용). 없으면 null. 서명은 받기 전에 따로 확인</summary>
    private static async Task<ReleaseInfo?> FromManifestAsync(CancellationToken ct)
    {
        using HttpResponseMessage res = await Http.GetAsync($"https://github.com/{Repo}/releases/latest/download/{ManifestName}", ct);
        if (res.StatusCode == HttpStatusCode.NotFound) return null;
        res.EnsureSuccessStatusCode();
        UpdateManifest m = UpdateManifest.Parse(await ReadLimitedAsync(res, 256 * 1024, ct), Repo);
        string tag = "v" + m.Version.ToString(3);
        return new ReleaseInfo(m.Version, m.NotesFor(CurrentVersion), m.Page, $"{ReleasesPage}/download/{tag}/{m.File}", m.Size, m.Sha256,
            $"{ReleasesPage}/download/{tag}/{m.File}.sha256", m.Published == DateTimeOffset.MinValue ? DateTimeOffset.Now : m.Published);
    }

    /// <summary>매니페스트가 없는 릴리스: releases/latest → releases/tag/vX.Y.Z 로 넘어가는 주소에서 버전만 읽음</summary>
    private static async Task<ReleaseInfo?> FromRedirectAsync(CancellationToken ct)
    {
        using HttpResponseMessage res = await Http.GetAsync($"{ReleasesPage}/latest", HttpCompletionOption.ResponseHeadersRead, ct);
        res.EnsureSuccessStatusCode();
        string final = res.RequestMessage?.RequestUri?.AbsolutePath ?? "";
        int i = final.LastIndexOf("/tag/", StringComparison.Ordinal);
        if (i < 0 || !Versions.TryParse(Uri.UnescapeDataString(final[(i + 5)..]), out Version version)) return null;
        string tag = "v" + version.ToString(3);
        return new ReleaseInfo(version, "", $"{ReleasesPage}/tag/{tag}", $"{ReleasesPage}/download/{tag}/{AssetName}", 0,
            null, $"{ReleasesPage}/download/{tag}/{AssetName}.sha256", DateTimeOffset.Now);
    }

    /// <summary>GitHub API (집 · 사외망)</summary>
    private static async Task<ReleaseInfo?> FromApiAsync(CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repo}/releases/latest");
        req.Headers.Accept.ParseAdd("application/vnd.github+json");
        using HttpResponseMessage res = await Http.SendAsync(req, ct);
        if (res.StatusCode == HttpStatusCode.NotFound) return null;
        if (res.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            throw new UpdateException("GitHub 접속 횟수 초과", "약 1시간 뒤 다시 확인");
        res.EnsureSuccessStatusCode();

        using JsonDocument doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
        JsonElement r = doc.RootElement;
        if (!Versions.TryParse(Str(r, "tag_name"), out Version version)) return null;

        JsonElement? exe = null;
        string? shaUrl = null;
        foreach (JsonElement a in r.GetProperty("assets").EnumerateArray())
        {
            string name = Str(a, "name");
            if (name.Equals(AssetName, StringComparison.OrdinalIgnoreCase)) exe = a;
            else if (name.Equals(AssetName + ".sha256", StringComparison.OrdinalIgnoreCase)) shaUrl = Str(a, "browser_download_url");
        }
        if (exe is not JsonElement e) return null;

        // GitHub가 계산한 해시(digest)가 있으면 우선, 없으면 함께 올린 .sha256 파일
        string digest = Str(e, "digest");
        string? sha = digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? digest[7..] : null;
        DateTimeOffset published = DateTimeOffset.TryParse(Str(r, "published_at"), out DateTimeOffset p) ? p : DateTimeOffset.Now;
        return new ReleaseInfo(version, Str(r, "body"), Str(r, "html_url") is { Length: > 0 } page ? page : ReleasesPage,
            Str(e, "browser_download_url"), e.TryGetProperty("size", out JsonElement s) ? s.GetInt64() : 0, sha, shaUrl, published);
    }

    // ───────────── 받기 ─────────────

    /// <summary>
    /// 새 exe 받기 → 서명한 매니페스트의 SHA-256으로 검증 → exe 옆 .new로 복사. 이미 받아 둔 같은 파일이 있으면 그대로 씀
    /// </summary>
    public static async Task<PendingUpdate> DownloadAsync(ReleaseInfo r, IProgress<double> progress, CancellationToken ct)
    {
        string exe = ExePath ?? throw new UpdateException("실행 파일 위치를 찾을 수 없음", "릴리스 페이지에서 직접 받기");
        UpdateManifest m = await SignedManifestAsync(r, ct);
        Directory.CreateDirectory(UpdateDir);
        string target = Path.Combine(UpdateDir, $"DspUpdater_{m.Version.ToString(3)}.exe");
        if (!(File.Exists(target) && await Task.Run(() => ExeSwap.HashFile(target), ct) == m.Sha256))
            await DownloadFileAsync(AssetUrl(m), target, m, progress, ct);
        string staged;
        try
        {
            staged = await Task.Run(() => ExeSwap.Stage(target, exe, m.Sha256), ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new UpdateException($"프로그램 폴더에 새 파일 복사 실패 ({ex.Message})", "'파일로 저장'으로 받아 직접 교체", ex);
        }
        ExeSwap.TryDelete(target);
        return new PendingUpdate(m.Version, staged, m.Sha256);
    }

    /// <summary>
    /// 지정한 위치에 최신 exe 저장 (다른 PC에 옮기거나 직접 바꿀 때). 서명 · SHA-256 검증은 자동 업데이트와 같음.
    /// 프로그램이 직접 받은 파일은 '인터넷에서 받음' 표시가 없어 SmartScreen 경고가 뜨지 않음 (서명 검증을 거친 파일만 저장)
    /// </summary>
    public static async Task DownloadToAsync(ReleaseInfo r, string path, IProgress<double> progress, CancellationToken ct)
    {
        UpdateManifest m = await SignedManifestAsync(r, ct);
        await DownloadFileAsync(AssetUrl(m), path, m, progress, ct);
    }

    private static string AssetUrl(UpdateManifest m) => $"{ReleasesPage}/download/v{m.Version.ToString(3)}/{m.File}";

    /// <summary>
    /// 그 버전 릴리스의 DspUpdater.json과 서명(.sig)을 받아 공개 키로 확인. 확인 방법(매니페스트 · 리다이렉트 · API)과
    /// 상관없이 받기 전에는 항상 이 경로를 거침: 서명이 없거나 틀리면 받지 않음
    /// </summary>
    private static async Task<UpdateManifest> SignedManifestAsync(ReleaseInfo r, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(IdleTimeout);
        try
        {
            return await FetchSignedManifestAsync(r, limit.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new UpdateException($"릴리스 정보 받기 중 {IdleTimeout.TotalSeconds:0}초 동안 응답 없음", "네트워크와 프록시 확인");
        }
    }

    private static async Task<UpdateManifest> FetchSignedManifestAsync(ReleaseInfo r, CancellationToken ct)
    {
        string tag = "v" + r.Version.ToString(3);
        string url = $"{ReleasesPage}/download/{tag}/{ManifestName}";
        byte[] json, sig;
        using (HttpResponseMessage res = await Http.GetAsync(url, ct))
        {
            if (res.StatusCode == HttpStatusCode.NotFound)
                throw new UpdateException("릴리스에 서명 정보 없음", "릴리스 페이지에서 직접 받기");
            res.EnsureSuccessStatusCode();
            json = await ReadLimitedAsync(res, 256 * 1024, ct);
        }
        using (HttpResponseMessage res = await Http.GetAsync(url + ".sig", ct))
        {
            if (res.StatusCode == HttpStatusCode.NotFound)
                throw new UpdateException("서명 없는 릴리스라 받지 않음", "배포 담당자에게 문의");
            res.EnsureSuccessStatusCode();
            sig = await ReadLimitedAsync(res, 4096, ct);
        }
        if (!UpdateManifest.VerifySignature(json, sig, SigningPublicKeyPem))
            throw new UpdateException("릴리스 서명이 맞지 않아 받지 않음", "파일이 변조됐을 수 있음, 배포 담당자에게 문의");
        UpdateManifest m;
        try
        {
            m = UpdateManifest.Parse(json, Repo);
        }
        catch (InvalidDataException ex)
        {
            throw new UpdateException($"릴리스 정보 오류 ({ex.Message})", "릴리스 페이지에서 직접 받기", ex);
        }
        if (m.Version != r.Version)
            throw new UpdateException($"릴리스 정보의 버전 불일치 ({m.Version.ToString(3)}, {r.Version.ToString(3)})", "릴리스 페이지에서 직접 받기");
        return m;
    }

    private static async Task<byte[]> ReadLimitedAsync(HttpResponseMessage res, int max, CancellationToken ct)
    {
        if (res.Content.Headers.ContentLength > max) throw new UpdateException("응답이 너무 큼", "잠시 뒤 다시 확인");
        await using Stream s = await res.Content.ReadAsStreamAsync(ct);
        var ms = new MemoryStream();
        var buf = new byte[8192];
        int n;
        while ((n = await s.ReadAsync(buf, ct)) > 0)
        {
            if (ms.Length + n > max) throw new UpdateException("응답이 너무 큼", "잠시 뒤 다시 확인");
            ms.Write(buf, 0, n);
        }
        return ms.ToArray();
    }

    /// <summary>임시 파일(.partial)로 받고 SHA-256이 맞을 때만 target으로 옮김. 30초 동안 데이터가 없거나 크기를 넘으면 중단</summary>
    private static async Task DownloadFileAsync(string url, string target, UpdateManifest m, IProgress<double> progress, CancellationToken ct)
    {
        string part = target + ".partial";
        try
        {
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
            idle.CancelAfter(IdleTimeout);
            using (HttpResponseMessage res = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, idle.Token))
            {
                res.EnsureSuccessStatusCode();
                long total = m.Size;
                await using Stream src = await res.Content.ReadAsStreamAsync(idle.Token);
                await using var dst = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                var buf = new byte[81920];
                long done = 0;
                double reported = -1;
                int n;
                while (true)
                {
                    idle.CancelAfter(IdleTimeout);
                    n = await src.ReadAsync(buf, idle.Token);
                    if (n <= 0) break;
                    done += n;
                    if (done > total) throw new UpdateException("받은 파일이 예상 크기보다 큼", "네트워크 확인 후 다시 받기");
                    await dst.WriteAsync(buf.AsMemory(0, n), ct);
                    double pct = done * 100.0 / total;
                    if (pct - reported >= 1)
                    {
                        progress.Report(pct);
                        reported = pct;
                    }
                }
                await dst.FlushAsync(ct);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            ExeSwap.TryDelete(part);
            throw new UpdateException($"받기 중 {IdleTimeout.TotalSeconds:0}초 동안 응답 없음", "네트워크와 프록시 확인 후 다시 받기");
        }
        catch (Exception)
        {
            ExeSwap.TryDelete(part);   // 취소 · 끊김: 반쯤 받은 파일을 남기지 않음
            throw;
        }

        string actual = await Task.Run(() => ExeSwap.HashFile(part), ct);
        if (!actual.Equals(m.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            ExeSwap.TryDelete(part);
            throw new UpdateException("받은 파일 손상 (SHA-256 불일치)", "네트워크 확인 후 다시 받기");
        }
        File.Move(part, target, overwrite: true);
    }

    // ───────────── 받아 둔 업데이트 (설정에 기록) ─────────────

    public static PendingUpdate? LoadPending(IDictionary<string, string> settings)
    {
        if (!settings.TryGetValue(PendingKey, out string? v)) return null;
        string[] p = v.Split('|');
        if (p.Length == 3 && Versions.TryParse(p[0], out Version ver) && IsNewer(ver) && File.Exists(p[1]))
            return new PendingUpdate(ver, p[1], p[2]);
        // 이미 적용됐거나 파일이 없어짐
        if (p.Length >= 2) TryDelete(p[1]);
        settings.Remove(PendingKey);
        return null;
    }

    public static void SavePending(IDictionary<string, string> settings, PendingUpdate? p)
    {
        if (p == null) settings.Remove(PendingKey);
        else settings[PendingKey] = $"{p.Version.ToString(3)}|{p.Path}|{p.Sha256}";
    }

    // ───────────── 교체 · 되돌리기 ─────────────

    /// <summary>exe 폴더에 쓸 수 있는지 (Program Files · 읽기 전용 공유 폴더면 자동 교체 불가)</summary>
    public static bool CanWriteExeDir()
    {
        string? dir = ExePath != null ? Path.GetDirectoryName(ExePath) : null;
        if (dir == null) return false;
        string probe = Path.Combine(dir, $".dspu-write-test-{Environment.ProcessId}");
        try
        {
            File.WriteAllBytes(probe, Array.Empty<byte>());
            File.Delete(probe);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>받아 둔 exe로 교체 (현재 exe → .old, .new → exe, 이름 바꾸기 두 번). 실패하면 현재 exe를 그대로 두고 예외</summary>
    public static void Apply(PendingUpdate p)
    {
        string exe = ExePath ?? throw new UpdateException("실행 파일 위치를 찾을 수 없음", "릴리스 페이지에서 직접 받기");
        if (!p.Path.Equals(ExeSwap.StagedPath(exe), StringComparison.OrdinalIgnoreCase))
            throw new UpdateException("프로그램 위치가 바뀌어 받아 둔 업데이트를 쓸 수 없음", "프로그램 정보(F1)에서 다시 받기") { DropPending = true };
        try
        {
            ExeSwap.Apply(exe, p.Sha256);
        }
        catch (InvalidDataException ex)
        {
            throw new UpdateException("받아 둔 업데이트 파일이 없거나 손상됨", "프로그램 정보(F1)에서 다시 받기", ex) { DropPending = true };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new UpdateException($"프로그램 교체 실패 ({ex.Message})", "열려 있는 DSP Updater를 모두 닫고 다시 시도", ex);
        }
    }

    /// <summary>되돌릴 이전 버전 (.old) 버전 문자열, 없으면 null</summary>
    public static string? OldVersionText
    {
        get
        {
            string? old = OldPath;
            if (old == null || !File.Exists(old)) return null;
            string? pv = FileVersionInfo.GetVersionInfo(old).ProductVersion;
            return pv != null && Versions.TryParse(pv.Split('+')[0], out Version v) ? v.ToString(3) : "이전 버전";
        }
    }

    /// <summary>.old로 되돌림: 현재 exe → .rollback (다음 실행 때 삭제), .old → exe</summary>
    public static void Rollback() =>
        Rollback(ExePath ?? throw new UpdateException("실행 파일 위치를 찾을 수 없음", "릴리스 페이지에서 이전 버전 직접 받기"));

    internal static void Rollback(string exe) => ExeSwap.Rollback(exe);

    /// <summary>같은 exe가 다른 창으로도 실행 중인지 (그러면 닫을 때 교체를 미룸)</summary>
    public static bool OtherInstanceRunning()
    {
        string? exe = ExePath;
        if (exe == null) return false;
        try
        {
            using Process self = Process.GetCurrentProcess();
            foreach (Process p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe)))
            {
                using (p)
                {
                    if (p.Id == self.Id) continue;
                    try
                    {
                        if (string.Equals(p.MainModule?.FileName, exe, StringComparison.OrdinalIgnoreCase)) return true;
                    }
                    catch (Exception)
                    {
                        return true;   // 확인할 수 없으면 안전하게 다른 창이 있다고 봄
                    }
                }
            }
        }
        catch (Exception)
        {
        }
        return false;
    }

    /// <summary>같은 경로의 exe를 새로 실행 (교체 후 다시 시작)</summary>
    public static void Restart()
    {
        if (ExePath == null) return;
        Process.Start(new ProcessStartInfo(ExePath) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(ExePath) ?? "" });
    }

    /// <summary>시작할 때: 되돌리기 잔여 파일 · 중단된 받기 정리</summary>
    public static void CleanupLeftovers()
    {
        if (ExePath != null)
        {
            TryDelete(ExePath + ".rollback");
            TryDelete(ExeSwap.StagedPath(ExePath) + ".tmp");
        }
        try
        {
            if (!Directory.Exists(UpdateDir)) return;
            foreach (string f in Directory.GetFiles(UpdateDir, "*.partial")) TryDelete(f);
        }
        catch (Exception)
        {
            // 정리 실패는 무시
        }
    }

    /// <summary>탐색기에서 파일 선택해 보여주기</summary>
    public static void ShowInFolder(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception)
        {
            // 탐색기 실행 실패는 무시
        }
    }

    public static void OpenPage(string url)
    {
        // 셸로 여는 주소는 이 저장소의 https 페이지와 사용법 페이지만 (매니페스트 값이 바뀌어도 다른 프로그램이 실행되지 않게)
        if (url != GuidePage && !url.StartsWith($"https://github.com/{Repo}", StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception)
        {
            // 브라우저 실행 실패는 무시
        }
    }

    // ───────────── 공통 ─────────────

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static void TryDelete(string path) => ExeSwap.TryDelete(path);
}
