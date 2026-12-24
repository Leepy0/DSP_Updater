using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DspUpdater.Core;

/// <summary>버전 문자열: "v0.7.1" · "0.7.1" · "0.7.1-dev.3" → 0.7.1 (3자리로 맞춤)</summary>
public static class Versions
{
    public static bool TryParse(string? s, out Version v)
    {
        v = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(s)) return false;
        string t = s.Trim().TrimStart('v', 'V').Split('-', '+')[0];
        if (!Version.TryParse(t, out Version? parsed)) return false;
        v = Normalize(parsed);
        return true;
    }

    public static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build));

    /// <summary>
    /// 받을 만한 새 버전인지. 테스트 빌드(dev)는 csproj 버전을 그대로 쓰므로 같은 번호의 정식 배포도 새 버전으로 봄
    /// </summary>
    public static bool IsNewer(Version remote, Version current, string channel) =>
        remote > current || (channel == "dev" && remote == current);
}

/// <summary>정식 릴리스의 DspUpdater.json (CI가 만들고 DspUpdater.json.sig로 서명)</summary>
public sealed record UpdateManifest(Version Version, string File, string Sha256, long Size, string Page, string Notes, DateTimeOffset Published)
{
    /// <summary>이 버전만의 노트. 0.10.1까지의 릴리스에는 없음</summary>
    public string VersionNotes { get; init; } = "";

    /// <summary>이전 버전들의 '필수:' 줄</summary>
    public IReadOnlyList<(Version Version, string Text)> Required { get; init; } = [];

    /// <summary>
    /// 지금 버전에서 올릴 때 보여 줄 노트: 건너뛴 버전의 '필수:' 줄 + 새 버전 노트.
    /// Notes에는 지난 '필수:' 줄이 모두 들어 있음 (0.10.1 이하 프로그램은 Notes를 그대로 표시하므로)
    /// </summary>
    public string NotesFor(Version current) =>
        VersionNotes.Length == 0
            ? Notes
            : string.Join("\n", Required.Where(r => r.Version > current && r.Version < Version).Select(r => r.Text).Append(VersionNotes));

    private static readonly Regex FileName = new("^[A-Za-z0-9._-]{1,64}\\.exe$", RegexOptions.CultureInvariant);
    private static readonly Regex Hex64 = new("^[0-9a-fA-F]{64}$", RegexOptions.CultureInvariant);

    /// <summary>
    /// 매니페스트 읽기 · 검사. file은 같은 릴리스의 파일 이름만(경로 · ../ 금지), page는 이 저장소의 github.com 주소만 허용
    /// </summary>
    public static UpdateManifest Parse(ReadOnlySpan<byte> json, string repo)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json.ToArray());
            JsonElement m = doc.RootElement;
            if (!Versions.TryParse(Str(m, "version"), out Version version)) throw new InvalidDataException("매니페스트 버전 형식 오류");
            string file = Str(m, "file");
            if (!FileName.IsMatch(file)) throw new InvalidDataException("매니페스트 파일 이름 형식 오류");
            string sha = Str(m, "sha256");
            if (!Hex64.IsMatch(sha)) throw new InvalidDataException("매니페스트 SHA-256 형식 오류");
            long size = m.TryGetProperty("size", out JsonElement s) && s.ValueKind == JsonValueKind.Number ? s.GetInt64() : 0;
            if (size <= 0 || size > 512L * 1024 * 1024) throw new InvalidDataException("매니페스트 파일 크기 오류");
            string prefix = $"https://github.com/{repo}/";
            string page = Str(m, "page");
            if (!page.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) page = $"https://github.com/{repo}/releases/tag/v{version.ToString(3)}";
            DateTimeOffset published = DateTimeOffset.TryParse(Str(m, "published"), out DateTimeOffset p) ? p : DateTimeOffset.MinValue;
            return new UpdateManifest(version, file, sha.ToLowerInvariant(), size, page, Str(m, "notes"), published)
            {
                VersionNotes = Str(m, "versionNotes").Trim(),
                Required = RequiredLines(m),
            };
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("매니페스트 JSON 형식 오류", ex);
        }
    }

    /// <summary>
    /// 서명 확인: ECDSA P-256 / SHA-256, DER 서명 (openssl dgst -sha256 -sign). 매니페스트 바이트 그대로에 대한 서명
    /// </summary>
    public static bool VerifySignature(ReadOnlySpan<byte> json, ReadOnlySpan<byte> signature, string publicKeyPem)
    {
        if (signature.IsEmpty || string.IsNullOrWhiteSpace(publicKeyPem)) return false;
        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportFromPem(publicKeyPem);
            return ecdsa.VerifyData(json, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    /// <summary>표시용 글이라 형식이 다른 항목은 건너뜀 (업데이트 자체를 막지 않음)</summary>
    private static List<(Version, string)> RequiredLines(JsonElement m)
    {
        var list = new List<(Version, string)>();
        if (!m.TryGetProperty("required", out JsonElement arr) || arr.ValueKind != JsonValueKind.Array) return list;
        foreach (JsonElement e in arr.EnumerateArray())
            if (Versions.TryParse(Str(e, "version"), out Version v) && Str(e, "text").Trim() is { Length: > 0 } text)
                list.Add((v, text));
        return list;
    }

    private static string Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
}

/// <summary>프로그램에 표시하는 노트를 '필수:' 줄과 나머지로 나눔 (중요도에 따라 따로 표시)</summary>
public static class ReleaseNotes
{
    private const string Mark = "필수:";

    public static (IReadOnlyList<string> Required, IReadOnlyList<string> Other) Split(string notes)
    {
        var required = new List<string>();
        var other = new List<string>();
        foreach (string raw in notes.Split('\n'))
        {
            string line = raw.Trim();
            string text = line.StartsWith("- ", StringComparison.Ordinal) ? line[2..].Trim() : line;
            if (text.StartsWith(Mark, StringComparison.Ordinal)) required.Add(text[Mark.Length..].Trim());
            else if (line.Length > 0) other.Add(line);
        }
        return (required, other);
    }
}

/// <summary>
/// 실행 중인 exe 교체. 실행 중인 exe는 덮어쓸 수 없지만 이름은 바꿀 수 있으므로
/// 받기가 끝났을 때 새 exe를 같은 폴더에 .new로 미리 복사해 두고(Stage), 닫을 때는 이름만 두 번 바꿈(Apply).
/// 같은 볼륨 안의 이름 바꾸기라 끝나는 데 수 ms: 닫는 중 PC 종료 · 전원 차단에도 잘린 exe가 남지 않음
/// </summary>
public static class ExeSwap
{
    public static string StagedPath(string exe) => exe + ".new";
    public static string OldPath(string exe) => exe + ".old";

    /// <summary>검증한 파일을 exe 옆 .new로 복사 → 디스크 반영 → 해시 다시 확인</summary>
    public static string Stage(string verifiedFile, string exe, string sha256)
    {
        string staged = StagedPath(exe);
        string tmp = staged + ".tmp";
        using (FileStream src = File.OpenRead(verifiedFile))
        using (var dst = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            src.CopyTo(dst);
            dst.Flush(flushToDisk: true);
        }
        if (!HashFile(tmp).Equals(sha256, StringComparison.OrdinalIgnoreCase))
        {
            TryDelete(tmp);
            throw new IOException("새 실행 파일 복사본 손상 (SHA-256 불일치)");
        }
        File.Move(tmp, staged, overwrite: true);
        return staged;
    }

    /// <summary>exe → .old, .new → exe. 둘째가 실패하면 원래대로. 해시가 다르면 아무것도 바꾸지 않음</summary>
    public static void Apply(string exe, string sha256)
    {
        string staged = StagedPath(exe), old = OldPath(exe);
        if (!File.Exists(staged) || !HashFile(staged).Equals(sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("교체할 새 실행 파일(.new) 없음 또는 손상");
        if (File.Exists(old)) File.Delete(old);
        File.Move(exe, old);
        try
        {
            File.Move(staged, exe);
        }
        catch (Exception)
        {
            File.Move(old, exe);   // 원래대로
            throw;
        }
    }

    /// <summary>.old로 되돌림: 현재 exe → .rollback (다음 실행 때 삭제), .old → exe</summary>
    public static void Rollback(string exe)
    {
        string old = OldPath(exe);
        string tmp = exe + ".rollback";
        if (!File.Exists(old)) throw new FileNotFoundException("이전 버전 파일(.old) 없음", old);
        if (File.Exists(tmp)) File.Delete(tmp);
        File.Move(exe, tmp);
        try
        {
            File.Move(old, exe);
        }
        catch (Exception)
        {
            File.Move(tmp, exe);
            throw;
        }
    }

    public static string HashFile(string path)
    {
        using FileStream fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    public static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception)
        {
            // 사용 중이면 다음에 다시
        }
    }
}
