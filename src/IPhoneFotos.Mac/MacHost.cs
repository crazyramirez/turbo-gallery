using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Photino.NET;

namespace IPhoneFotos;

/// <summary>
/// La ventana de Mac: la misma interfaz web que en Windows dentro de una ventana nativa (WKWebView).
/// La interfaz, las miniaturas y la vista previa se sirven desde 127.0.0.1 con una ruta secreta (vídeo con rangos).
/// </summary>
sealed class MacHost
{
    readonly JsonObject settings = Store.LoadSettings();
    readonly DeviceService device;
    readonly Updater updater;
    readonly string token = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
    readonly HttpListener http = new();
    PhotinoWindow win = null!;
    volatile bool webReady;
    bool updateNoticed;

    public MacHost()
    {
        device = new DeviceService(Post);
        updater = new Updater(OnUpdate, () => (bool?)settings["autoUpdate"] ?? true);
        device.DeviceArrived += _ => Ui(() => { try { win.SetMinimized(false); } catch { } });
        device.DeviceDest += dest => Ui(() =>
        {
            var cur = (string?)settings["dest"] ?? Store.DefaultDest;
            if (string.IsNullOrWhiteSpace(dest)) { device.RememberDest(cur); return; }
            if (!Directory.Exists(dest) || dest == cur) return;
            settings["dest"] = dest;
            Store.SaveSettings(settings);
            SendInit();
        });
    }

    public void Run()
    {
        int port = FreePort();
        http.Prefixes.Add($"http://127.0.0.1:{port}/{token}/");
        http.Start();
        _ = Task.Run(Serve);
        device.Start();
        device.SetCloud(false, "");   // la carpeta de iCloud para Windows no existe en el Mac

        bool dev = Environment.GetEnvironmentVariable("IPHONEFOTOS_WEB") != null;
        win = new PhotinoWindow()
            .SetTitle("iPhone Fotos")
            .SetUseOsDefaultSize(false)
            .SetSize(1320, 860)
            .SetMinSize(940, 620)
            .Center()
            .SetDevToolsEnabled(dev)
            .SetContextMenuEnabled(dev)
            .RegisterWebMessageReceivedHandler((_, msg) => OnMessage(msg))
            .RegisterWindowClosingHandler((_, _) => { device.Dispose(); return false; })
            .Load($"http://127.0.0.1:{port}/{token}/index.html");
        win.WaitForClose();
        try { http.Stop(); } catch { }
    }

    static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }

    void Ui(Action a) { try { win?.Invoke(a); } catch { } }

    void Post(object msg)
    {
        string json;
        try { json = JsonSerializer.Serialize(msg, Store.Json); }
        catch (Exception ex) { Store.Log("serializar: " + ex.Message); return; }
        if (!webReady || win == null) return;
        Ui(() => win.SendWebMessage(json));
    }

    void SendInit() => Post(new { type = "init", settings, version = Application.ProductVersion, platform = "mac" });

    // ---------- servidor local ----------

    async Task Serve()
    {
        while (http.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = await http.GetContextAsync(); } catch { return; }
            _ = Task.Run(() => { try { Handle(ctx); } catch (Exception ex) { Store.Log("http: " + ex.Message); try { ctx.Response.Abort(); } catch { } } });
        }
    }

    void Handle(HttpListenerContext ctx)
    {
        var res = ctx.Response;
        var path = Uri.UnescapeDataString(ctx.Request.Url!.AbsolutePath);
        var pre = "/" + token + "/";
        if (!path.StartsWith(pre)) { res.StatusCode = 404; res.Close(); return; }
        path = path[pre.Length..];
        if (path == "") path = "index.html";
        if (path.StartsWith("thumbs/") || path.StartsWith("preview/"))
        {
            var dir = path.StartsWith("thumbs/") ? Store.Thumbs : Store.Preview;
            ServeFile(ctx, Path.Combine(dir, Path.GetFileName(path[(path.IndexOf('/') + 1)..])));
            return;
        }
        Stream? s = null;
        var devDir = Environment.GetEnvironmentVariable("IPHONEFOTOS_WEB");
        if (devDir != null && File.Exists(Path.Combine(devDir, path))) s = File.OpenRead(Path.Combine(devDir, path));
        s ??= Assembly.GetExecutingAssembly().GetManifestResourceStream("web/" + path);
        if (s == null) { res.StatusCode = 404; res.Close(); return; }
        using (s)
        {
            res.ContentType = Mime(path);
            res.Headers["Cache-Control"] = "no-store";
            s.CopyTo(res.OutputStream);
        }
        res.Close();
    }

    static string Mime(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".html" => "text/html; charset=utf-8", ".js" => "text/javascript; charset=utf-8", ".css" => "text/css; charset=utf-8",
        ".svg" => "image/svg+xml", ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".gif" => "image/gif", ".webp" => "image/webp",
        ".heic" => "image/heic", ".mp4" or ".m4v" => "video/mp4", ".mov" => "video/quicktime", _ => "application/octet-stream",
    };

    static void ServeFile(HttpListenerContext ctx, string file)
    {
        var res = ctx.Response;
        if (!File.Exists(file)) { res.StatusCode = 404; res.Close(); return; }
        using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        long len = fs.Length, a = 0, b = len - 1;
        res.ContentType = Mime(file);
        res.Headers["Accept-Ranges"] = "bytes";
        // Rangos para poder saltar dentro de los vídeos (WKWebView los pide siempre).
        var m = System.Text.RegularExpressions.Regex.Match(ctx.Request.Headers["Range"] ?? "", @"bytes=(\d*)-(\d*)");
        if (m.Success && len > 0)
        {
            if (m.Groups[1].Value == "") a = Math.Max(0, len - long.Parse(m.Groups[2].Value));
            else { a = long.Parse(m.Groups[1].Value); if (m.Groups[2].Value != "") b = Math.Min(long.Parse(m.Groups[2].Value), len - 1); }
            if (a >= len) { res.StatusCode = 416; res.Headers["Content-Range"] = $"bytes */{len}"; res.Close(); return; }
            res.StatusCode = 206;
            res.Headers["Content-Range"] = $"bytes {a}-{b}/{len}";
        }
        else res.Headers["Cache-Control"] = "max-age=31536000";
        res.ContentLength64 = b - a + 1;
        fs.Position = a;
        var buf = new byte[1 << 16];
        long left = b - a + 1;
        try
        {
            while (left > 0)
            {
                int n = fs.Read(buf, 0, (int)Math.Min(buf.Length, left));
                if (n <= 0) break;
                res.OutputStream.Write(buf, 0, n);
                left -= n;
            }
        }
        catch { }   // el visor cortó la petición
        try { res.Close(); } catch { }
    }

    // ---------- actualizaciones ----------

    void OnUpdate(object msg)
    {
        Post(msg);
        if (updater?.State != "ready" || updateNoticed) return;
        updateNoticed = true;
    }

    void InstallUpdate()
    {
        if (device.Busy) { Post(new { type = "update", state = "ready", version = updater.Latest, current = Updater.Current.ToString(3), busy = true }); return; }
        if (Updater.Install([])) { device.Dispose(); Environment.Exit(0); }
        else Post(new { type = "update", state = "error", version = updater.Latest, current = Updater.Current.ToString(3), error = "No se pudo reemplazar la app (¿está fuera de Aplicaciones o protegida?). Bájala de GitHub." });
    }

    // ---------- mensajes de la interfaz ----------

    static void Open(params string[] args)
    {
        var psi = new ProcessStartInfo("/usr/bin/open") { UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        try { Process.Start(psi); } catch (Exception ex) { Store.Log("open: " + ex.Message); }
    }

    DownloadOptions CurrentOptions() => new()
    {
        Dest = (string?)settings["dest"] ?? Store.DefaultDest,
        Layout = (string?)settings["layout"] ?? "ym",
        Naming = (string?)settings["naming"] ?? "orig",
        Live = (bool?)settings["live"] ?? true,
        Heic = (string?)settings["heic"] ?? "keep",
        Originals = (bool?)settings["origToo"] ?? false,
    };

    void OnMessage(string raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var m = doc.RootElement;
            switch (m.GetProperty("type").GetString())
            {
                case "ready":
                    webReady = true;
                    SendInit();
                    device.Hello();
                    updater.Send();
                    break;
                case "checkUpdate": _ = updater.Check(true); break;
                case "installUpdate": InstallUpdate(); break;
                case "openReleases": Open("https://github.com/crazyramirez/iphone-fotos/releases/latest"); break;
                case "want": device.SetWanted(Strings(m, "visible"), Strings(m, "ahead"), Strings(m, "hq"), Strings(m, "hqAhead")); break;
                case "download": device.StartDownload(Strings(m, "ids"), CurrentOptions()); break;
                case "cancel": device.CancelDownload(); break;
                case "preview": device.RequestPreview(m.TryGetProperty("id", out var pid) && pid.ValueKind == JsonValueKind.String ? pid.GetString() : null); break;
                case "rescan": device.Rescan(); break;
                case "saveSettings":
                    if (JsonNode.Parse(m.GetProperty("settings").GetRawText()) is JsonObject ns)
                    {
                        var destBefore = (string?)settings["dest"];
                        foreach (var kv in ns) settings[kv.Key] = kv.Value?.DeepClone();
                        Store.SaveSettings(settings);
                        if ((string?)settings["dest"] is string nd && nd != destBefore) device.RememberDest(nd);
                    }
                    break;
                case "pickFolder": _ = Task.Run(PickFolder); break;
                case "openICloud": Open("https://www.icloud.com/photos/"); break;
                case "openFolder":
                    var dir = m.TryGetProperty("path", out var dp) ? dp.GetString() : (string?)settings["dest"];
                    if (!string.IsNullOrEmpty(dir)) { Directory.CreateDirectory(dir); Open(dir); }
                    break;
                case "reveal":
                    var rp = m.GetProperty("path").GetString();
                    if (rp != null && File.Exists(rp)) Open("-R", rp);
                    break;
                case "openPath":
                    var op = m.GetProperty("path").GetString();
                    if (op != null && op.StartsWith(Store.Preview) && File.Exists(op)) Open(op);
                    break;
                case "hide": Ui(() => win.SetMinimized(true)); break;
            }
        }
        catch (Exception ex) { Store.Log("mensaje: " + ex); }
    }

    static List<string> Strings(JsonElement m, string name) =>
        m.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array
            ? a.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x != "").ToList()
            : new();

    /// <summary>Selector de carpeta del sistema (AppleScript, sin dependencias).</summary>
    void PickFolder()
    {
        var cur = (string?)settings["dest"] ?? Store.DefaultDest;
        Directory.CreateDirectory(cur);
        string esc(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");
        var script = $"POSIX path of (choose folder with prompt \"Elige dónde guardar las fotos y vídeos del iPhone\" default location (POSIX file \"{esc(cur)}\"))";
        var psi = new ProcessStartInfo("/usr/bin/osascript") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("-e"); psi.ArgumentList.Add(script);
        try
        {
            using var p = Process.Start(psi)!;
            var outp = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit();
            if (p.ExitCode != 0 || outp == "") return;
            var chosen = outp.TrimEnd('/');
            Ui(() =>
            {
                settings["dest"] = chosen;
                Store.SaveSettings(settings);
                device.RememberDest(chosen);
                SendInit();
            });
        }
        catch (Exception ex) { Store.Log("elegir carpeta: " + ex.Message); }
    }
}
