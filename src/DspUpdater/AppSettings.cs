using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace DspUpdater;

/// <summary>설정 (키-값). %LOCALAPPDATA%\DspUpdater\settings.json</summary>
public sealed class AppSettings
{
    private static readonly string Dir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DspUpdater");

    private static string FilePath => Path.Combine(Dir, "settings.json");

    public Dictionary<string, string> Values { get; private set; } = new();

    public static AppSettings Load()
    {
        var s = new AppSettings();
        try
        {
            if (File.Exists(FilePath))
                s.Values = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(FilePath)) ?? new();
        }
        catch (Exception)
        {
            // 손상된 설정은 기본값으로
        }
        return s;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(Values, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch (Exception)
        {
            // 설정 저장 실패는 무시 (다음 실행 때 기본값)
        }
    }

    public string Get(string key, string fallback) => Values.TryGetValue(key, out string? v) ? v : fallback;

    public int GetInt(string key, int fallback) => int.TryParse(Get(key, ""), out int v) ? v : fallback;

    public double GetDouble(string key, double fallback) =>
        double.TryParse(Get(key, ""), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v) ? v : fallback;

    public bool GetBool(string key, bool fallback) => Values.TryGetValue(key, out string? v) ? v == "1" : fallback;

    public void Set(string key, object value) => Values[key] = value switch
    {
        bool b => b ? "1" : "0",
        double d => d.ToString(System.Globalization.CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "",
    };

    /// <summary>오류 로그 폴더</summary>
    public static string LogDir => Path.Combine(Dir, "logs");
}
