using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace IPhoneFotos;

/// <summary>Rutas, ajustes y ficheros persistentes de la app.</summary>
public static class Store
{
    public static readonly string Root = OperatingSystem.IsMacOS()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "iPhoneFotos")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "iPhoneFotos");
    public static readonly string Thumbs = Path.Combine(Root, "thumbs");
    public static readonly string Preview = Path.Combine(Root, "preview");
    public static readonly string Devices = Path.Combine(Root, "devices");
    public static readonly string WebViewData = Path.Combine(Root, "WebView2");
    static readonly string SettingsFile = Path.Combine(Root, "settings.json");
    static readonly string LogFile = Path.Combine(Root, "log.txt");

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    static readonly object logGate = new();

    public static void Init()
    {
        foreach (var d in new[] { Root, Thumbs, Preview, Devices }) Directory.CreateDirectory(d);
        // La vista previa es temporal: se vacía en cada arranque.
        try { foreach (var f in Directory.EnumerateFiles(Preview)) File.Delete(f); } catch { }
    }

    /// <summary>Solo para pruebas: carpeta de destino que no toca los ajustes ni el registro de descargas.</summary>
    public static readonly string? TestDest = Environment.GetEnvironmentVariable("IPHONEFOTOS_TEST_DEST");

    public static string DefaultDest =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "iPhone");

    public static JsonObject DefaultSettings() => new()
    {
        ["dest"] = DefaultDest,
        ["layout"] = "ym",          // none | y | ym | ymd
        ["naming"] = "orig",        // orig | date
        ["live"] = true,            // guardar el vídeo de las Live Photos
        ["heic"] = "keep",          // keep | jpg | both
        ["tile"] = 150,
        ["range"] = "1m",
        ["type"] = "all",
        ["hideDone"] = false,
        ["sort"] = "desc",
        ["openWhenDone"] = false,
        ["autoStart"] = true,       // abrir sola al conectar el iPhone
        ["tipDismissed"] = false,
        ["customFrom"] = "",
        ["customTo"] = "",
        ["origToo"] = false,        // fotos editadas: guardar también la original
        ["icloud"] = true,          // incluir la carpeta de Fotos de iCloud (iCloud para Windows)
        ["icloudDir"] = "",         // "" = buscarla sola
    };

    /// <summary>¿Actualizar sola? (ajuste «autoUpdate», por defecto sí).</summary>
    public static bool LoadUpdateSetting() { try { return (bool?)LoadSettings()["autoUpdate"] ?? true; } catch { return true; } }

    public static JsonObject LoadSettings()
    {
        var s = DefaultSettings();
        try
        {
            if (File.Exists(SettingsFile) && JsonNode.Parse(File.ReadAllText(SettingsFile)) is JsonObject saved)
                foreach (var kv in saved) s[kv.Key] = kv.Value?.DeepClone();
        }
        catch (Exception ex) { Log("settings: " + ex.Message); }
        if (string.IsNullOrWhiteSpace((string?)s["dest"])) s["dest"] = DefaultDest;
        return s;
    }

    public static void SaveSettings(JsonObject s) => WriteAtomic(SettingsFile, s.ToJsonString(Json));

    public static void WriteAtomic(string path, string text)
    {
        try
        {
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, text, Encoding.UTF8);
            File.Move(tmp, path, true);
        }
        catch (Exception ex) { Log($"write {path}: {ex.Message}"); }
    }

    public static T? ReadJson<T>(string path)
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json) : default; }
        catch (Exception ex) { Log($"read {path}: {ex.Message}"); return default; }
    }

    public static string DeviceDir(string serial)
    {
        var d = Path.Combine(Devices, Safe(serial));
        Directory.CreateDirectory(d);
        return d;
    }

    public static string Safe(string s)
    {
        var bad = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder();
        foreach (var c in s) sb.Append(bad.Contains(c) ? '_' : c);
        return sb.Length == 0 ? "device" : sb.ToString();
    }

    public static string Hash(string s)
    {
        var b = SHA1.HashData(Encoding.UTF8.GetBytes(s));
        return Convert.ToHexString(b, 0, 8).ToLowerInvariant();
    }

    public static void Log(string msg)
    {
        try
        {
            lock (logGate)
            {
                var fi = new FileInfo(LogFile);
                if (fi.Exists && fi.Length > 2_000_000) fi.Delete();
                File.AppendAllText(LogFile, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {msg}{Environment.NewLine}");
            }
        }
        catch { }
    }
}
