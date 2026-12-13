using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Win32;

namespace IPhoneFotos;

public sealed class MainForm : Form
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string RunName = "Turbo Gallery";
    const string OldRunName = "iPhone Fotos";   // nombre anterior de la app: se quita al arrancar
    static readonly Color Bg = Color.FromArgb(0x0E, 0x0F, 0x12);
    static readonly Color BgLight = Color.FromArgb(0xF5, 0xF5, 0xF8);
    bool dark = true;

    readonly WebView2 web = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Bg };
    readonly NotifyIcon tray;
    readonly ICloudView icloudView;
    CoreWebView2Environment? webEnv;
    readonly DeviceService device;
    readonly EventWaitHandle showEvent;
    JsonObject settings;
    bool allowShow, webReady, webStarted, quitting, trayHintShown;
    readonly string? devWebDir = Environment.GetEnvironmentVariable("IPHONEFOTOS_WEB");

    public MainForm(bool startHidden)
    {
        allowShow = !startHidden;
        settings = Store.LoadSettings();
        Text = $"Turbo Gallery {Application.ProductVersion}";
        // Tema al arrancar (sin destello): el elegido o, en automático, el de Windows.
        var theme = (string?)settings["theme"] ?? "auto";
        dark = theme == "dark" || (theme != "light" && !WindowsLight());
        BackColor = dark ? Bg : BgLight;
        web.DefaultBackgroundColor = BackColor;
        MinimumSize = new Size(940, 620);
        StartPosition = FormStartPosition.Manual;
        RestoreBounds_();
        using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("app.ico"))
            if (s != null) Icon = new Icon(s);
        Controls.Add(web);
        icloudView = new ICloudView(CurrentOptions, Store.Log);
        icloudView.Back += () => { icloudView.Visible = false; web.Visible = true; web.Focus(); device.RefreshLibrary(); };
        Controls.Add(icloudView);

        tray = new NotifyIcon { Icon = Icon, Text = $"Turbo Gallery {Application.ProductVersion}", Visible = true };
        var menu = new ContextMenuStrip();
        menu.Items.Add("Abrir Turbo Gallery", null, (_, _) => ShowMain());
        var auto = new ToolStripMenuItem("Abrir al conectar el iPhone") { CheckOnClick = true };
        auto.Checked = AutoStart;
        auto.CheckedChanged += (_, _) => { settings["autoStart"] = auto.Checked; ApplyAutoStart(); Store.SaveSettings(settings); PostJson(new { type = "init", settings, version = Application.ProductVersion }); };
        menu.Opening += (_, _) => auto.Checked = AutoStart;
        menu.Items.Add(auto);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Salir", null, (_, _) => Quit());
        tray.ContextMenuStrip = menu;
        tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowMain(); };
        tray.BalloonTipClicked += (_, _) => ShowMain();

        CreateHandle();
        ApplyAutoStart();

        showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, Program.ShowEventName);
        new Thread(() => { while (showEvent.WaitOne()) { if (IsDisposed) return; BeginInvoke(ShowMain); } }) { IsBackground = true }.Start();

        device = new DeviceService(PostFromDevice);
        icloud = new ICloudSession(icloudView);
        manager = new PhotoManager(device, icloud, async text =>
        {
            var s = await icloud.StateAsync();
            if (s is "ok" or "noweb") return s;
            web.Visible = false;
            s = await icloud.LoginAsync(text);
            web.Visible = true;
            return s;
        }, PostJson);
        device.ResolveCloud = ResolveCloud;
        updater = new Updater(OnUpdate, () => (bool?)settings["autoUpdate"] ?? true);
        // Cada minuto: si hay versión nueva lista y no molesta, se pone sola (ver Updater.ShouldInstall).
        var autoUpd = new System.Windows.Forms.Timer { Interval = 60_000 };
        autoUpd.Tick += (_, _) =>
        {
            bool busy = device.Busy || manager.Busy || icloudView.Visible;
            bool hidden = !Visible;
            var idle = hidden ? TimeSpan.MaxValue : IdleTime();
            _ = icloud.KeepAsync();
            if (updater.ShouldInstall(hidden, busy, idle)) { Store.Log("actualización: se pone sola (" + (hidden ? "app escondida" : "sin uso") + ")"); InstallUpdate(hidden ? ["--tray"] : []); }
        };
        autoUpd.Start();
        device.DeviceArrived += name => BeginInvoke(() =>
        {
            if (!AutoStart && !Visible) return;
            if (!Visible || WindowState == FormWindowState.Minimized) ShowMain();
            tray.ShowBalloonTip(3000, "iPhone conectado", $"{name}: elige qué fotos quieres sacar.", ToolTipIcon.Info);
        });
        device.DeviceDest += dest => BeginInvoke(() =>
        {
            // Cada iPhone recuerda su carpeta: al conectarlo se vuelve a ella.
            var cur = (string?)settings["dest"] ?? Store.DefaultDest;
            if (string.IsNullOrWhiteSpace(dest)) { device.RememberDest(cur); return; }
            if (!Directory.Exists(dest)) return;   // movida o borrada: se queda la actual
            if (dest == cur) return;
            settings["dest"] = dest;
            Store.SaveSettings(settings);
            PostJson(new { type = "init", settings, version = Application.ProductVersion });
        });
        device.Start();
        ApplyCloud();
    }

    DownloadOptions CurrentOptions() => new()
    {
        Dest = Store.TestDest ?? (string?)settings["dest"] ?? Store.DefaultDest,
        Layout = (string?)settings["layout"] ?? "ym",
        Naming = (string?)settings["naming"] ?? "orig",
        Live = (bool?)settings["live"] ?? true,
        Heic = (string?)settings["heic"] ?? "keep",
        Originals = (bool?)settings["origToo"] ?? false,
    };

    void ApplyCloud() => device.SetCloud((bool?)settings["icloud"] ?? true, (string?)settings["icloudDir"] ?? "");

    bool AutoStart => settings["autoStart"]?.GetValue<bool>() ?? true;

    // ---------- ventana ----------

    protected override void SetVisibleCore(bool value)
    {
        if (!allowShow) { value = false; if (!IsHandleCreated) CreateHandle(); }
        base.SetVisibleCore(value);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ApplyTitleBar();
    }

    void ApplyTitleBar()
    {
        var c = dark ? Bg : BgLight;
        int on = dark ? 1 : 0, color = c.R | c.G << 8 | c.B << 16;
        DwmSetWindowAttribute(Handle, 20, ref on, 4);       // barra de título oscura o clara
        DwmSetWindowAttribute(Handle, 35, ref color, 4);    // mismo color que la app (Windows 11)
    }

    static bool WindowsLight()
    {
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return k?.GetValue("AppsUseLightTheme") is int v && v == 1;
        }
        catch { return false; }
    }

    void ShowMain()
    {
        allowShow = true;
        if (!Visible) Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
        BringToFront();
        TopMost = true; TopMost = false;   // traer al frente aunque otra app tenga el foco
        _ = StartWeb();
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        _ = StartWeb();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        SaveBounds();
        if (!quitting && e.CloseReason == CloseReason.UserClosing && AutoStart)
        {
            // Sigue vigilando en la bandeja para abrirse al conectar el iPhone.
            e.Cancel = true;
            Hide();
            if (!trayHintShown)
            {
                trayHintShown = true;
                tray.ShowBalloonTip(4000, "Turbo Gallery sigue atenta",
                    "Se abrirá sola cuando conectes tu iPhone. Para cerrarla del todo: clic derecho en este icono › Salir.", ToolTipIcon.Info);
            }
            return;
        }
        quitting = true;
        tray.Visible = false;
        device.Dispose();
        base.OnFormClosing(e);
    }

    async void Quit()
    {
        quitting = true;
        await icloud.KeepBeforeExitAsync();
        Close();
        Application.Exit();
    }

    void RestoreBounds_()
    {
        var b = settings["win"] as JsonObject;
        var wa = Screen.PrimaryScreen!.WorkingArea;
        var r = new Rectangle(wa.X + (wa.Width - 1320) / 2, wa.Y + (wa.Height - 860) / 2, 1320, 860);
        if (b != null)
        {
            var saved = new Rectangle((int)b["x"]!, (int)b["y"]!, (int)b["w"]!, (int)b["h"]!);
            if (Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(saved))) r = saved;
            if ((bool?)b["max"] == true) WindowState = FormWindowState.Maximized;
        }
        Bounds = r;
    }

    void SaveBounds()
    {
        if (!Visible) return;
        var r = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
        settings["win"] = new JsonObject { ["x"] = r.X, ["y"] = r.Y, ["w"] = r.Width, ["h"] = r.Height, ["max"] = WindowState == FormWindowState.Maximized };
        Store.SaveSettings(settings);
    }

    void ApplyAutoStart()
    {
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKey);
            k.DeleteValue(OldRunName, false);
            if (AutoStart) k.SetValue(RunName, $"\"{Environment.ProcessPath}\" --tray");
            else k.DeleteValue(RunName, false);
        }
        catch (Exception ex) { Store.Log("autoarranque: " + ex.Message); }
    }

    // ---------- WebView2 ----------

    async Task StartWeb()
    {
        if (webStarted) return;
        webStarted = true;
        try
        {
            var env = await CoreWebView2Environment.CreateAsync(null, Store.WebViewData);
            webEnv = env;
            icloudView.Env = env;
            await web.EnsureCoreWebView2Async(env);
        }
        catch (Exception ex)
        {
            Store.Log("webview2: " + ex);
            MessageBox.Show(this, "Falta el componente Microsoft Edge WebView2 Runtime.\n\nDescárgalo gratis de microsoft.com (WebView2) y vuelve a abrir la app.",
                "Turbo Gallery", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        var core = web.CoreWebView2;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.IsZoomControlEnabled = false;
        core.Settings.AreBrowserAcceleratorKeysEnabled = devWebDir != null;
        core.Settings.AreDefaultContextMenusEnabled = devWebDir != null;
        core.Settings.AreDevToolsEnabled = devWebDir != null;
        core.Settings.IsGeneralAutofillEnabled = false;
        core.Settings.IsPasswordAutosaveEnabled = false;
        core.AddWebResourceRequestedFilter("https://app.local/*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += ServeApp;
        core.WebMessageReceived += OnWebMessage;
        core.NewWindowRequested += (_, e) => { e.Handled = true; };
        core.Navigate("https://app.local/index.html");
    }

    void ServeApp(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        var path = Uri.UnescapeDataString(new Uri(e.Request.Uri).AbsolutePath.TrimStart('/'));
        if (path == "") path = "index.html";
        // Miniaturas y vista previa las lee la propia app (mismo origen, sin depender de permisos de carpeta).
        if (path.StartsWith("thumbs/") || path.StartsWith("preview/"))
        {
            ServeFile(e, path.StartsWith("thumbs/") ? Store.Thumbs : Store.Preview, path[(path.IndexOf('/') + 1)..]);
            return;
        }
        Stream? s = null;
        if (devWebDir != null)
        {
            var f = Path.Combine(devWebDir, path.Replace('/', '\\'));
            if (File.Exists(f)) s = new MemoryStream(File.ReadAllBytes(f));
        }
        var asm = Assembly.GetExecutingAssembly();
        s ??= asm.GetManifestResourceStream("web/" + path) ?? asm.GetManifestResourceStream("web/" + path.Replace('/', '\\'));
        var env = web.CoreWebView2.Environment;
        if (s == null) { e.Response = env.CreateWebResourceResponse(null, 404, "Not Found", ""); return; }
        var mime = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".html" => "text/html; charset=utf-8",
            ".js" => "text/javascript; charset=utf-8",
            ".css" => "text/css; charset=utf-8",
            ".svg" => "image/svg+xml",
            ".png" => "image/png",
            _ => "application/octet-stream",
        };
        e.Response = env.CreateWebResourceResponse(s, 200, "OK", $"Content-Type: {mime}\nCache-Control: no-store");
    }

    void ServeFile(CoreWebView2WebResourceRequestedEventArgs e, string dir, string name)
    {
        var env = web.CoreWebView2.Environment;
        var file = Path.Combine(dir, Path.GetFileName(name));
        if (!File.Exists(file)) { e.Response = env.CreateWebResourceResponse(null, 404, "Not Found", ""); return; }
        var mime = Path.GetExtension(file).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => "image/jpeg", ".png" => "image/png", ".gif" => "image/gif", ".webp" => "image/webp",
            ".mp4" or ".mov" or ".m4v" => "video/mp4", _ => "application/octet-stream",
        };
        var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        long len = fs.Length;
        string range = "";
        try { range = e.Request.Headers.GetHeader("Range") ?? ""; } catch { }
        // Rangos para poder saltar dentro de los vídeos.
        var m = System.Text.RegularExpressions.Regex.Match(range, @"bytes=(\d*)-(\d*)");
        if (m.Success && len > 0)
        {
            long a = m.Groups[1].Value == "" ? Math.Max(0, len - long.Parse(m.Groups[2].Value)) : long.Parse(m.Groups[1].Value);
            long b = m.Groups[1].Value != "" && m.Groups[2].Value != "" ? Math.Min(long.Parse(m.Groups[2].Value), len - 1) : len - 1;
            if (a >= len) { fs.Dispose(); e.Response = env.CreateWebResourceResponse(null, 416, "Range Not Satisfiable", $"Content-Range: bytes */{len}"); return; }
            fs.Position = a;
            var part = new MemoryStream();
            long left = b - a + 1;
            var buf = new byte[1 << 20];
            while (left > 0) { int n = fs.Read(buf, 0, (int)Math.Min(buf.Length, left)); if (n <= 0) break; part.Write(buf, 0, n); left -= n; }
            fs.Dispose();
            part.Position = 0;
            e.Response = env.CreateWebResourceResponse(part, 206, "Partial Content",
                $"Content-Type: {mime}\nAccept-Ranges: bytes\nContent-Range: bytes {a}-{b}/{len}\nContent-Length: {b - a + 1}");
            return;
        }
        e.Response = env.CreateWebResourceResponse(fs, 200, "OK",
            $"Content-Type: {mime}\nAccept-Ranges: bytes\nContent-Length: {len}\nCache-Control: max-age=31536000");
    }

    void PostFromDevice(object msg)
    {
        // Se serializa en el hilo del iPhone; la interfaz solo recibe el texto.
        string json;
        try { json = JsonSerializer.Serialize(msg, Store.Json); }
        catch (Exception ex) { Store.Log("serializar: " + ex.Message); return; }
        if (IsDisposed || !IsHandleCreated) return;
        try { BeginInvoke(() => { if (webReady) web.CoreWebView2?.PostWebMessageAsJson(json); }); } catch { }
    }

    void PostJson(object msg) => PostFromDevice(msg);

    Updater updater = null!;
    bool updateNoticed;
    readonly ICloudSession icloud;
    readonly PhotoManager manager;

    /// <summary>Desde el hilo del iPhone: enlaces de iCloud de esas fotos (o null si no hay sesión).</summary>
    Dictionary<string, CloudRes>? ResolveCloud(List<string> guids)
    {
        if (webEnv == null || IsDisposed) return null;
        var tcs = new TaskCompletionSource<Dictionary<string, CloudRes>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            BeginInvoke(async () =>
            {
                try { tcs.TrySetResult(await icloud.LookupAsync(guids)); }
                catch (Exception ex) { Store.Log("iCloud: " + ex.Message); tcs.TrySetResult(null); }
            });
        }
        catch { return null; }
        return tcs.Task.Wait(120000) ? tcs.Task.Result : null;
    }

    /// <summary>
    /// Descarga con fotos que solo están en iCloud: si la app no tiene sesión de iCloud, se abre la página de
    /// Apple para iniciarla y, en cuanto está, la descarga empieza sola. Si se vuelve sin iniciarla, no se baja nada.
    /// </summary>
    async Task DownloadWithICloud(List<string> ids, int n)
    {
        if (webEnv == null) return;
        string text = $"Inicia sesión en iCloud para bajar {(n == 1 ? "la foto que solo está" : $"las {n:N0} fotos que solo están")} en iCloud. La descarga empezará sola. Marca «Mantener la sesión iniciada» para no tener que volver a entrar.";
        bool wasHidden = !web.Visible;
        web.Visible = false;
        var st = await icloud.LoginAsync(text);
        web.Visible = true;
        if (st == "ok") { device.StartDownload(ids, CurrentOptions()); _ = SendICloudAccount(); return; }
        PostJson(new { type = "dl", phase = "error", msg = st == "noweb" ? NoWebMsg
            : $"Para bajar {(n == 1 ? "la foto que solo está" : $"las {n:N0} que solo están")} en iCloud hace falta iniciar sesión en iCloud." });
    }

    const string NoWebMsg = "Tu cuenta de iCloud no deja ver las fotos por web (Protección avanzada de datos). En el iPhone: Ajustes › tu nombre › iCloud › activa «Acceder a los datos de iCloud en la web».";

    /// <summary>Estado de la cuenta de iCloud de la app para Ajustes.</summary>
    async Task SendICloudAccount()
    {
        if (webEnv == null) return;
        PostJson(new { type = "icloudAcct", state = "busy" });
        var a = await icloud.AccountAsync();
        PostJson(new { type = "icloudAcct", state = a.State, name = a.Name, email = a.Email });
    }

    async Task ICloudLogin()
    {
        if (webEnv == null) return;
        web.Visible = false;
        var st = await icloud.LoginAsync("Inicia sesión con tu Apple ID. Al terminar volverás sola a la app. Marca «Mantener la sesión iniciada» para no tener que volver a entrar.");
        web.Visible = true;
        if (st == "noweb") PostJson(new { type = "dl", phase = "error", msg = NoWebMsg });
        await SendICloudAccount();
    }

    async Task ICloudLogout()
    {
        if (webEnv == null) return;
        PostJson(new { type = "icloudAcct", state = "busy" });
        await icloud.LogoutAsync();
        await SendICloudAccount();
    }

    void OnUpdate(object msg)
    {
        PostJson(msg);
        if (updater?.State != "ready" || updateNoticed) return;
        updateNoticed = true;
        try
        {
            BeginInvoke(() =>
            {
                // Con la automática activada la pone el temporizador cuando no molesta; si no, se avisa.
                if (!Visible && (bool?)settings["autoUpdate"] == false) tray.ShowBalloonTip(4000, "Turbo Gallery", $"Versión {updater.Latest} lista: se pondrá al volver a abrir la app.", ToolTipIcon.Info);
            });
        }
        catch { }
    }

    async void InstallUpdate(string[] args)
    {
        if (device.Busy) { PostJson(new { type = "update", state = "ready", version = updater.Latest, current = Updater.Current.ToString(3), busy = true }); return; }
        await icloud.KeepBeforeExitAsync();   // que al volver a abrir siga la sesión de iCloud
        SaveBounds();
        if (Updater.Install(args)) Quit();
        else PostJson(new { type = "update", state = "error", version = updater.Latest, current = Updater.Current.ToString(3), error = "No se pudo reemplazar la app (¿está en una carpeta protegida?). Bájala de GitHub." });
    }

    void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var m = doc.RootElement;
            string type = m.GetProperty("type").GetString() ?? "";
            switch (type)
            {
                case "ready":
                    webReady = true;
                    PostJson(new { type = "init", settings, version = Application.ProductVersion });
                    device.Hello();
                    updater.Send();
                    break;
                case "checkUpdate": _ = updater.Check(true); break;
                case "icloudState": _ = SendICloudAccount(); break;
                case "manage":
                    if (webEnv != null) _ = manager.Run(m.GetProperty("action").GetString() ?? "", Strings(m, "ids"));
                    break;
                case "icloudLogin": _ = ICloudLogin(); break;
                case "icloudLogout": _ = ICloudLogout(); break;
                case "installUpdate": InstallUpdate([]); break;
                case "openReleases":
                    Process.Start(new ProcessStartInfo("https://github.com/crazyramirez/turbo-gallery/releases/latest") { UseShellExecute = true });
                    break;
                case "want":
                    device.SetWanted(Strings(m, "visible"), Strings(m, "ahead"), Strings(m, "hq"), Strings(m, "hqAhead"));
                    break;
                case "download":
                    {
                        var ids = Strings(m, "ids");
                        int ic = m.TryGetProperty("ic", out var icv) && icv.ValueKind == JsonValueKind.Number ? icv.GetInt32() : 0;
                        if (ic > 0) _ = DownloadWithICloud(ids, ic);
                        else device.StartDownload(ids, CurrentOptions());
                    }
                    break;
                case "cancel": device.CancelDownload(); break;
                case "preview":
                    device.RequestPreview(m.TryGetProperty("id", out var pid) && pid.ValueKind == JsonValueKind.String ? pid.GetString() : null);
                    break;
                case "rescan": device.Rescan(); break;
                case "theme":
                    {
                        bool d = m.TryGetProperty("dark", out var dv) && dv.GetBoolean();
                        if (d != dark)
                        {
                            dark = d;
                            BackColor = dark ? Bg : BgLight;
                            web.DefaultBackgroundColor = BackColor;
                            if (IsHandleCreated) ApplyTitleBar();
                        }
                    }
                    break;
                case "saveSettings":
                    if (JsonNode.Parse(m.GetProperty("settings").GetRawText()) is JsonObject ns)
                    {
                        bool autoBefore = AutoStart;
                        var destBefore = (string?)settings["dest"];
                        string cloudBefore = $"{settings["icloud"]}|{settings["icloudDir"]}";
                        foreach (var kv in ns) settings[kv.Key] = kv.Value?.DeepClone();
                        Store.SaveSettings(settings);
                        if (AutoStart != autoBefore) ApplyAutoStart();
                        if ($"{settings["icloud"]}|{settings["icloudDir"]}" != cloudBefore) ApplyCloud();
                        if ((string?)settings["dest"] is string nd && nd != destBefore) device.RememberDest(nd);
                    }
                    break;
                case "pickFolder": PickFolder(); break;
                case "pickICloud": PickICloud(); break;
                case "openICloud":
                    if (webEnv != null) { web.Visible = false; _ = icloudView.ShowAsync(webEnv); }
                    break;
                case "getICloud":
                    // iCloud para Windows en Microsoft Store (gratis, de Apple).
                    Process.Start(new ProcessStartInfo("ms-windows-store://pdp/?productid=9PKTQ5699M62") { UseShellExecute = true });
                    break;
                case "openFolder":
                    var dir = m.TryGetProperty("path", out var dp) ? dp.GetString() : (string?)settings["dest"];
                    if (!string.IsNullOrEmpty(dir)) { Directory.CreateDirectory(dir); Process.Start("explorer.exe", $"\"{dir}\""); }
                    break;
                case "reveal":
                    var rp = m.GetProperty("path").GetString();
                    if (rp != null && File.Exists(rp)) Process.Start("explorer.exe", $"/select,\"{rp}\"");
                    break;
                case "openPath":
                    var op = m.GetProperty("path").GetString();
                    if (op != null && op.StartsWith(Store.Preview, StringComparison.OrdinalIgnoreCase) && File.Exists(op))
                        Process.Start(new ProcessStartInfo(op) { UseShellExecute = true });
                    break;
                case "hide": Close(); break;
            }
        }
        catch (Exception ex) { Store.Log("mensaje: " + ex); }
    }

    static List<string> Strings(JsonElement m, string name) =>
        m.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array
            ? a.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x != "").ToList()
            : new();

    void PickFolder()
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = "Elige dónde guardar las fotos y vídeos del iPhone",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true,
            InitialDirectory = (string?)settings["dest"] ?? Store.DefaultDest,
        };
        if (dlg.ShowDialog(this) == DialogResult.OK)
        {
            settings["dest"] = dlg.SelectedPath;
            Store.SaveSettings(settings);
            device.RememberDest(dlg.SelectedPath);
            PostJson(new { type = "init", settings, version = Application.ProductVersion });
        }
    }

    void PickICloud()
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = "Elige la carpeta de Fotos de iCloud (la que crea iCloud para Windows)",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = false,
            InitialDirectory = DeviceService.FindCloudDir() ?? Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
        };
        if (dlg.ShowDialog(this) == DialogResult.OK)
        {
            settings["icloudDir"] = dlg.SelectedPath;
            settings["icloud"] = true;
            Store.SaveSettings(settings);
            ApplyCloud();
            PostJson(new { type = "init", settings, version = Application.ProductVersion });
        }
    }

    [StructLayout(LayoutKind.Sequential)] struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }
    [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

    /// <summary>Tiempo sin tocar teclado ni ratón en todo el ordenador.</summary>
    static TimeSpan IdleTime()
    {
        var li = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        return GetLastInputInfo(ref li) ? TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - li.dwTime)) : TimeSpan.Zero;
    }

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
}
