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
    bool updateNoticed, quitting, hintShown;
    readonly bool startHidden;
    readonly MacHelper helper = new();
    readonly ICloudSession icloud;
    readonly PhotoManager manager;
    readonly System.Threading.Timer autoUpd;

    [System.Runtime.InteropServices.DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    static extern double CGEventSourceSecondsSinceLastEventType(int stateId, uint eventType);

    /// <summary>Tiempo sin tocar teclado ni ratón en el Mac.</summary>
    static TimeSpan IdleTime()
    {
        try { return TimeSpan.FromSeconds(CGEventSourceSecondsSinceLastEventType(1, uint.MaxValue)); }   // HID, cualquier evento
        catch { return TimeSpan.Zero; }
    }

    bool AutoStart => (bool?)settings["autoStart"] ?? true;

    public MacHost(bool startHidden)
    {
        this.startHidden = startHidden;
        device = new DeviceService(Post);
        icloud = new ICloudSession(helper);
        manager = new PhotoManager(device, icloud, icloud.LoginAsync, Post);
        if (helper.Available) device.ResolveCloud = ResolveCloud;
        updater = new Updater(OnUpdate, () => (bool?)settings["autoUpdate"] ?? true);
        // Cada minuto: si hay versión nueva lista y no molesta, se pone sola (ver Updater.ShouldInstall).
        autoUpd = new System.Threading.Timer(_ =>
        {
            _ = icloud.KeepAsync();
            bool hidden = IsHidden, busy = device.Busy || manager.Busy || helper.LoginVisible;
            var idle = hidden ? TimeSpan.MaxValue : IdleTime();
            if (updater.ShouldInstall(hidden, busy, idle))
            {
                Store.Log("actualización: se pone sola (" + (hidden ? "app escondida" : "sin uso") + ")");
                Ui(() => InstallUpdate(hidden ? ["--tray"] : []));
            }
        }, null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
        helper.Closed += () => device.RefreshLibrary();
        helper.Downloaded += path => Task.Run(() =>
        {
            var opt = CurrentOptions();
            var name = Path.GetFileName(path);
            helper.SetStatus($"Guardando {name}…");
            var r = CloudImport.Process(path, opt);
            Store.Log($"iCloud: {name} -> guardadas {r.Saved}, ya estaban {r.Skipped}, errores {r.Errors.Count}");
            helper.SetStatus(r.Saved + r.Skipped == 0 ? $"No se pudo guardar {name}: {string.Join("; ", r.Errors.Take(2))}"
                : $"✓ {r.Saved} {(r.Saved == 1 ? "guardada" : "guardadas")}" + (r.Skipped > 0 ? $", {r.Skipped} ya estaban" : "")
                  + $" en {opt.Dest}" + (r.Errors.Count > 0 ? $" · {r.Errors.Count} con error" : ""));
        });
        helper.Menu += (action, value) =>
        {
            switch (action)
            {
                case "open": ShowMain(); break;
                case "quit": Quit(); break;
                case "autoStart":
                    Ui(() => { settings["autoStart"] = value; Store.SaveSettings(settings); ApplyAutoStart(); SendInit(); });
                    break;
            }
        };
        device.DeviceArrived += name =>
        {
            if (!AutoStart && IsHidden) return;
            ShowMain();
            Notify("iPhone conectado", $"{name}: elige qué fotos quieres sacar.");
        };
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
            .SetTitle("Turbo Gallery")
            .SetUseOsDefaultSize(false)
            .SetSize(1320, 860)
            .SetMinSize(940, 620)
            .SetDevToolsEnabled(dev)
            .SetContextMenuEnabled(dev)
            .RegisterWebMessageReceivedHandler((_, msg) => OnMessage(msg))
            .RegisterWindowClosingHandler((_, _) => OnClosing())
            .Load($"http://127.0.0.1:{port}/{token}/index.html");
        RestoreBounds();
        if (startHidden) win.SetMinimized(true);
        ApplyAutoStart();
        helper.SetMenu(AutoStart, Application.ProductVersion);   // icono en la barra de menús
        win.WaitForClose();
        try { http.Stop(); } catch { }
        helper.Dispose();
    }

    // ---------- ventana, barra de menús y arranque ----------

    bool IsHidden { get { try { return win == null || win.Minimized; } catch { return false; } } }

    /// <summary>Cerrar la ventana: si debe abrirse sola al conectar el iPhone, se queda en la barra de menús.</summary>
    bool OnClosing()
    {
        SaveBounds();
        if (!quitting && AutoStart)
        {
            win.SetMinimized(true);
            if (!hintShown)
            {
                hintShown = true;
                Notify("Turbo Gallery sigue atenta", "Se abrirá sola cuando conectes tu iPhone. Para cerrarla del todo: icono de la barra de menús › Salir.");
            }
            return true;   // no se cierra
        }
        quitting = true;
        device.Dispose();
        return false;
    }

    void Quit()
    {
        quitting = true;
        // Sin bloquear: Quit puede venir del hilo que lee al ayudante (y guardar la sesión necesita ese hilo).
        _ = Task.Run(async () => { await icloud.KeepBeforeExitAsync(); Ui(() => { SaveBounds(); win.Close(); }); });
    }

    void ShowMain()
    {
        Ui(() => { try { win.SetMinimized(false); } catch { } });
        // Traer la app al frente (aunque otra tenga el foco).
        var bundle = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", ".."));
        if (bundle.EndsWith(".app", StringComparison.OrdinalIgnoreCase)) Open(bundle);
    }

    static void Notify(string title, string text)
    {
        static string Q(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");
        var psi = new ProcessStartInfo("/usr/bin/osascript") { UseShellExecute = false };
        psi.ArgumentList.Add("-e");
        psi.ArgumentList.Add($"display notification \"{Q(text)}\" with title \"{Q(title)}\"");
        try { Process.Start(psi); } catch { }
    }

    /// <summary>Arrancar al iniciar sesión en el Mac (LaunchAgent), escondida, para abrirse al conectar el iPhone.</summary>
    void ApplyAutoStart()
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "LaunchAgents");
            var plist = Path.Combine(dir, "com.crazyramirez.iphonefotos.plist");
            var exe = Environment.ProcessPath;
            if (!AutoStart || exe == null) { if (File.Exists(plist)) File.Delete(plist); return; }
            Directory.CreateDirectory(dir);
            string X(string s) => System.Security.SecurityElement.Escape(s) ?? s;
            File.WriteAllText(plist, $$"""
                <?xml version="1.0" encoding="UTF-8"?>
                <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
                <plist version="1.0"><dict>
                  <key>Label</key><string>com.crazyramirez.iphonefotos</string>
                  <key>ProgramArguments</key><array><string>{{X(exe)}}</string><string>--tray</string></array>
                  <key>RunAtLoad</key><true/>
                  <key>ProcessType</key><string>Interactive</string>
                </dict></plist>
                """);
        }
        catch (Exception ex) { Store.Log("arranque al iniciar sesión: " + ex.Message); }
    }

    void RestoreBounds()
    {
        try
        {
            if (settings["win"] is JsonObject b && (int?)b["w"] is int w && (int?)b["h"] is int h && w >= 940 && h >= 620)
            {
                win.SetSize(w, h);
                if ((int?)b["x"] is int x && (int?)b["y"] is int y) win.SetLocation(new System.Drawing.Point(x, y));
                if ((bool?)b["max"] == true) win.SetMaximized(true);
            }
            else win.Center();
        }
        catch { try { win.Center(); } catch { } }
    }

    void SaveBounds()
    {
        try
        {
            if (win.Minimized) return;
            settings["win"] = new JsonObject { ["x"] = win.Left, ["y"] = win.Top, ["w"] = win.Width, ["h"] = win.Height, ["max"] = win.Maximized };
            Store.SaveSettings(settings);
        }
        catch { }
    }

    // ---------- iCloud ----------

    Dictionary<string, CloudRes>? ResolveCloud(List<string> guids)
    {
        try
        {
            var t = icloud.LookupAsync(guids);
            return t.Wait(120000) ? t.Result : null;
        }
        catch (Exception ex) { Store.Log("iCloud: " + ex.GetBaseException().Message); return null; }
    }

    const string NoWebMsg = "Tu cuenta de iCloud no deja ver las fotos por web (Protección avanzada de datos). En el iPhone: Ajustes › tu nombre › iCloud › activa «Acceder a los datos de iCloud en la web».";

    async Task DownloadWithICloud(List<string> ids, int n)
    {
        if (!helper.Available) { device.StartDownload(ids, CurrentOptions()); return; }
        string text = $"Inicia sesión en iCloud para bajar {(n == 1 ? "la foto que solo está" : $"las {n:N0} fotos que solo están")} en iCloud. La descarga empezará sola. Marca «Mantener la sesión iniciada» para no tener que volver a entrar.";
        var st = await icloud.LoginAsync(text);
        if (st == "ok") { device.StartDownload(ids, CurrentOptions()); ShowMain(); await SendICloudAccount(); return; }
        Post(new { type = "dl", phase = "error", msg = st == "noweb" ? NoWebMsg
            : $"Para bajar {(n == 1 ? "la foto que solo está" : $"las {n:N0} que solo están")} en iCloud hace falta iniciar sesión en iCloud." });
    }

    async Task SendICloudAccount()
    {
        if (!helper.Available) { Post(new { type = "icloudAcct", state = "error" }); return; }
        Post(new { type = "icloudAcct", state = "busy" });
        var a = await icloud.AccountAsync();
        Post(new { type = "icloudAcct", state = a.State, name = a.Name, email = a.Email });
    }

    async Task ICloudLogin()
    {
        var st = await icloud.LoginAsync("Inicia sesión con tu Apple ID. Al terminar, vuelve a la app. Marca «Mantener la sesión iniciada» para no tener que volver a entrar.");
        if (st == "ok") ShowMain();
        if (st == "noweb") Post(new { type = "dl", phase = "error", msg = NoWebMsg });
        await SendICloudAccount();
    }

    async Task ICloudLogout()
    {
        Post(new { type = "icloudAcct", state = "busy" });
        await icloud.LogoutAsync();
        await SendICloudAccount();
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
        // Con la automática activada la pone el temporizador cuando no molesta; si no, se avisa.
        if (IsHidden && (bool?)settings["autoUpdate"] == false) Notify("Turbo Gallery", $"Versión {updater.Latest} lista: se pondrá al volver a abrir la app.");
    }

    void InstallUpdate(string[] args)
    {
        if (device.Busy) { Post(new { type = "update", state = "ready", version = updater.Latest, current = Updater.Current.ToString(3), busy = true }); return; }
        SaveBounds();
        icloud.KeepBeforeExitAsync().Wait(2500);   // que al volver a abrir siga la sesión de iCloud
        if (Updater.Install(args)) { device.Dispose(); helper.Dispose(); Environment.Exit(0); }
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
                case "installUpdate": InstallUpdate([]); break;
                case "icloudState": _ = SendICloudAccount(); break;
                case "manage":
                    if (helper.Available) _ = manager.Run(m.GetProperty("action").GetString() ?? "", Strings(m, "ids"));
                    else Post(new { type = "managed", action = "", ok = 0, error = "Falta el ayudante de iCloud de la app." });
                    break;
                case "icloudLogin": _ = ICloudLogin(); break;
                case "icloudLogout": _ = ICloudLogout(); break;
                case "openReleases": Open("https://github.com/crazyramirez/turbo-gallery/releases/latest"); break;
                case "want": device.SetWanted(Strings(m, "visible"), Strings(m, "ahead"), Strings(m, "hq"), Strings(m, "hqAhead")); break;
                case "download":
                    {
                        var ids = Strings(m, "ids");
                        int ic = m.TryGetProperty("ic", out var icv) && icv.ValueKind == JsonValueKind.Number ? icv.GetInt32() : 0;
                        if (ic > 0) _ = DownloadWithICloud(ids, ic);
                        else device.StartDownload(ids, CurrentOptions());
                    }
                    break;
                case "cancel": device.CancelDownload(); break;
                case "preview": device.RequestPreview(m.TryGetProperty("id", out var pid) && pid.ValueKind == JsonValueKind.String ? pid.GetString() : null); break;
                case "rescan": device.Rescan(); break;
                case "saveSettings":
                    if (JsonNode.Parse(m.GetProperty("settings").GetRawText()) is JsonObject ns)
                    {
                        var destBefore = (string?)settings["dest"];
                        bool autoBefore = AutoStart;
                        foreach (var kv in ns) settings[kv.Key] = kv.Value?.DeepClone();
                        Store.SaveSettings(settings);
                        if (AutoStart != autoBefore) { ApplyAutoStart(); helper.SetMenu(AutoStart, Application.ProductVersion); }
                        if ((string?)settings["dest"] is string nd && nd != destBefore) device.RememberDest(nd);
                    }
                    break;
                case "pickFolder": _ = Task.Run(PickFolder); break;
                case "openICloud":
                    if (helper.Available) _ = helper.ShowViewerAsync("Fotos de iCloud. Lo que borres o cambies aquí cambia en iCloud y en todos tus dispositivos. Lo que descargues irá a tu carpeta, ordenado por fecha.");
                    else Open("https://www.icloud.com/photos/");
                    break;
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
                case "theme": break;   // la ventana del Mac sigue el aspecto del sistema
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
