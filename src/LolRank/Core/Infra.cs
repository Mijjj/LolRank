using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LolRank.Core;

/// <summary>数据目录与 JSON 持久化。</summary>
public static class Store
{
    public static readonly string DataDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LolRank");

    public static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    static Store() => Directory.CreateDirectory(DataDir);

    public static string PathOf(string name) => Path.Combine(DataDir, name);

    public static T Load<T>(string name) where T : new()
    {
        try
        {
            var p = PathOf(name);
            if (File.Exists(p))
                return JsonSerializer.Deserialize<T>(File.ReadAllText(p), JsonOpts) ?? new T();
        }
        catch (Exception ex)
        {
            Log.Warn($"读取 {name} 失败: {ex.Message}");
        }
        return new T();
    }

    public static void Save<T>(string name, T value)
    {
        var p = PathOf(name);
        var tmp = p + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(value, JsonOpts));
        File.Move(tmp, p, true);
    }
}

public static class Log
{
    public static event Action<string>? Line;
    private static readonly object Lock = new();

    public static void Info(string m) => Write("INFO", m);
    public static void Warn(string m) => Write("WARN", m);
    public static void Debug(string m) => Write("DEBUG", m);

    private static void Write(string level, string msg)
    {
        var line = $"{DateTime.Now:HH:mm:ss} [{level}] {msg}";
        lock (Lock)
        {
            try { File.AppendAllText(Store.PathOf("lolrank.log"), line + Environment.NewLine); } catch { }
        }
        if (level != "DEBUG") Line?.Invoke(line);
    }

    /// <summary>WeGame 接口请求/响应原文，用于核对字段。</summary>
    public static void Capture(string text)
    {
        lock (Lock)
        {
            try
            {
                File.AppendAllText(Store.PathOf("wegame-capture.log"),
                    $"===== {DateTime.Now:yyyy-MM-dd HH:mm:ss} =====\n{text}\n\n");
            }
            catch { }
        }
    }
}

/// <summary>宽松的 JsonNode 取值工具（数字可能是字符串等情况）。</summary>
public static class J
{
    public static string? Str(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        return v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : v.ToJsonString();
    }

    public static bool TryNum(JsonNode? n, out double value)
    {
        value = 0;
        if (n is not JsonValue v) return false;
        switch (v.GetValueKind())
        {
            case JsonValueKind.Number:
                value = v.GetValue<double>();
                return true;
            case JsonValueKind.String:
                return double.TryParse(v.GetValue<string>(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out value);
            default:
                return false;
        }
    }

    public static long? Long(JsonNode? n) => TryNum(n, out var d) ? (long)d : null;
    public static int? Int(JsonNode? n) => TryNum(n, out var d) ? (int)d : null;

    public static bool? Bool(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        return v.GetValueKind() switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String => string.Equals(v.GetValue<string>(), "Win", StringComparison.OrdinalIgnoreCase)
                                    || string.Equals(v.GetValue<string>(), "true", StringComparison.OrdinalIgnoreCase),
            _ => null,
        };
    }
}
