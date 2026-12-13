using System.Diagnostics;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace IPhoneFotos;

/// <summary>
/// iCloud.com (Fotos) dentro de la app. El usuario inicia sesión en la propia página de Apple:
/// la app no ve la contraseña ni expone nada a esa página (sin mensajes ni objetos de la app).
/// Solo se navega por dominios de Apple; lo que se descarga se coloca por fecha en el destino.
/// </summary>
public sealed class ICloudView : Panel, ICloudWeb
{
    const string Home = "https://www.icloud.com/photos/";
    /// <summary>
    /// Archivo de Apple sin código (JSON) en www.icloud.com, sin política que bloquee las consultas. Las consultas de la app (sesión, borrar, descargar)
    /// se hacen desde aquí y no desde la web de Fotos: esa web, al cargarse en una ventana nueva sin «Mantener la
    /// sesión iniciada», cierra ella misma la sesión guardada (borra el token). Solo se carga la web cuando el usuario
    /// la abre o tiene que iniciar sesión.
    /// </summary>
    const string QuietPath = "/.well-known/apple-app-site-association";
    const string Quiet = "https://www.icloud.com" + QuietPath;
    bool webLogged;
    static readonly Color Bar = Color.FromArgb(0x16, 0x17, 0x1B), Fg = Color.FromArgb(0xEC, 0xED, 0xF0),
        Dim = Color.FromArgb(0x9B, 0xA1, 0xAB), Accent = Color.FromArgb(0x0A, 0x84, 0xFF);

    readonly WebView2 wv;
    readonly Label status;
    readonly Func<DownloadOptions> options;
    readonly Action<string> log;
    bool started;
    int active;
    string? lastFile;

    public event Action? Back;

    public ICloudView(Func<DownloadOptions> options, Action<string> log)
    {
        this.options = options;
        this.log = log;
        Dock = DockStyle.Fill;
        BackColor = Color.FromArgb(0x0E, 0x0F, 0x12);
        Visible = false;

        wv = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = BackColor };
        var bar = new Panel { Dock = DockStyle.Top, Height = 46, BackColor = Bar, Padding = new Padding(10, 7, 10, 7) };
        var back = MakeButton("‹  Volver al iPhone", false);
        back.Dock = DockStyle.Left;
        back.Click += (_, _) => Back?.Invoke();
        var title = new Label
        {
            Text = "Fotos de iCloud", AutoSize = false, Dock = DockStyle.Left, Width = 170, ForeColor = Fg,
            TextAlign = ContentAlignment.MiddleLeft, Font = new Font("Segoe UI Semibold", 10.5f), Padding = new Padding(14, 0, 0, 0),
        };
        var open = MakeButton("Abrir carpeta", false);
        open.Dock = DockStyle.Right;
        open.Click += (_, _) => OpenFolder();
        var reload = MakeButton("Recargar", false);
        reload.Dock = DockStyle.Right;
        reload.Click += (_, _) => wv.CoreWebView2?.Reload();
        status = new Label
        {
            AutoSize = false, Dock = DockStyle.Fill, ForeColor = Dim, TextAlign = ContentAlignment.MiddleRight,
            Font = new Font("Segoe UI", 9.5f), Padding = new Padding(0, 0, 12, 0),
            Text = "Elige fotos en iCloud y pulsa el botón de descargar: irán a tu carpeta, ordenadas por fecha.",
        };
        bar.Controls.Add(status);
        bar.Controls.Add(reload);
        bar.Controls.Add(open);
        bar.Controls.Add(title);
        bar.Controls.Add(back);
        Controls.Add(wv);
        Controls.Add(bar);
    }

    static Button MakeButton(string text, bool primary)
    {
        var b = new Button
        {
            Text = text, AutoSize = true, FlatStyle = FlatStyle.Flat, ForeColor = Color.White, Cursor = Cursors.Hand,
            BackColor = primary ? Accent : Color.FromArgb(0x24, 0x26, 0x2C), Font = new Font("Segoe UI", 9.5f),
            Padding = new Padding(8, 0, 8, 0), Margin = new Padding(6, 0, 0, 0),
        };
        b.FlatAppearance.BorderSize = 0;
        b.FlatAppearance.MouseOverBackColor = Color.FromArgb(0x30, 0x33, 0x3A);
        return b;
    }

    public async Task ShowAsync(CoreWebView2Environment env)
    {
        Visible = true;
        BringToFront();
        SetStatus("Fotos de iCloud. Lo que borres o cambies aquí cambia en iCloud y en todos tus dispositivos. Lo que descargues irá a tu carpeta, ordenado por fecha.");
        await EnsureAsync(env);
        OpenWeb();
    }

    /// <summary>Carga la web de Fotos de iCloud si la ventana está en la página de consultas (o fuera de Apple).</summary>
    void OpenWeb()
    {
        var core = wv.CoreWebView2;
        if (core == null) return;
        if (Uri.TryCreate(core.Source, UriKind.Absolute, out var u) && u.Host == "www.icloud.com" && u.AbsolutePath != QuietPath) return;
        core.Navigate(Home);
        if (webLogged) return;
        webLogged = true;
        // Para el registro: si la web de Apple cierra la sesión guardada al cargarse, aquí se ve.
        _ = Task.Delay(8000).ContinueWith(_ => BeginInvoke(async () => { try { log("iCloud tras abrir la web: " + await CookieSummaryAsync()); } catch { } }));
    }

    /// <summary>Entorno de WebView2 de la app (lo pone la ventana al arrancar la interfaz).</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public CoreWebView2Environment? Env { get; set; }

    Task ICloudWeb.EnsureAsync() => Env == null ? throw new InvalidOperationException("WebView2 sin arrancar") : EnsureAsync(Env);

    public async Task ShowLoginAsync(string text)
    {
        Visible = true;
        BringToFront();
        SetStatus(text);
        if (Env != null) { await EnsureAsync(Env); OpenWeb(); }
    }

    public void HideLogin() { if (Visible) Back?.Invoke(); }

    public bool LoginVisible => Visible;

    public async Task ClearAsync()
    {
        if (Env == null) return;
        await EnsureAsync(Env);
        var core = wv.CoreWebView2;
        await core.Profile.ClearBrowsingDataAsync(CoreWebView2BrowsingDataKinds.AllSite);
        core.Navigate(Visible ? Home : Quiet);
    }

    /// <summary>Cuánto se guarda la sesión en este ordenador (Apple la puede cortar antes; entonces se pide entrar).</summary>
    static readonly TimeSpan Keep = TimeSpan.FromDays(30);

    public async Task PersistAsync()
    {
        var core = wv.CoreWebView2;
        if (core == null) return;
        int n = 0;
        foreach (var c in await core.CookieManager.GetCookiesAsync(null))
        {
            var d = c.Domain.TrimStart('.').ToLowerInvariant();
            bool apple = d == "icloud.com" || d.EndsWith(".icloud.com") || d == "apple.com" || d.EndsWith(".apple.com");
            if (!apple || !c.IsSession) continue;
            c.Expires = DateTime.Now + Keep;
            core.CookieManager.AddOrUpdateCookie(c);
            n++;
        }
        if (n > 0) log($"iCloud: sesión guardada en este ordenador ({n} cookies)");
    }

    /// <summary>Para el registro: cookies de Apple guardadas y de sesión, y nombre y caducidad de las de inicio de
    /// sesión (WEBAUTH, DS…). Nunca el valor.</summary>
    public async Task<string> CookieSummaryAsync()
    {
        var core = wv.CoreWebView2;
        if (core == null) return "";
        int saved = 0, session = 0;
        var keys = new List<string>();
        foreach (var c in await core.CookieManager.GetCookiesAsync(null))
        {
            var d = c.Domain.TrimStart('.').ToLowerInvariant();
            if (!(d == "icloud.com" || d.EndsWith(".icloud.com") || d == "apple.com" || d.EndsWith(".apple.com"))) continue;
            if (c.IsSession) session++; else saved++;
            if (c.Name.Contains("WEBAUTH", StringComparison.OrdinalIgnoreCase) || c.Name.Contains("-DS-", StringComparison.OrdinalIgnoreCase) || c.Name.StartsWith("X-APPLE-DS", StringComparison.OrdinalIgnoreCase))
                keys.Add($"{c.Name}@{d}={(c.IsSession ? "sesión" : c.Expires.ToString("yyyy-MM-dd HH:mm"))}");
        }
        return $"cookies de Apple: {saved} guardadas, {session} de sesión" + (keys.Count > 0 ? "; " + string.Join(", ", keys) : "; ninguna de inicio de sesión");
    }

    readonly TaskCompletionSource loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Prepara iCloud.com (visible o no) con la sesión guardada de la app.</summary>
    public async Task EnsureAsync(CoreWebView2Environment env)
    {
        if (started) { await loaded.Task; return; }
        started = true;
        _ = wv.Handle;   // el WebView2 necesita su ventana aunque esté escondido
        await wv.EnsureCoreWebView2Async(env);
        var core = wv.CoreWebView2;
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.IsWebMessageEnabled = false;   // la página no puede hablar con la app
        core.NavigationStarting += (_, e) =>
        {
            if (!Allowed(e.Uri)) { e.Cancel = true; OpenExternal(e.Uri); }
        };
        core.NewWindowRequested += (_, e) =>
        {
            // Ventanas de Apple (p. ej. el inicio de sesión) se abren dentro; lo demás, en el navegador.
            if (!Allowed(e.Uri)) { e.Handled = true; OpenExternal(e.Uri); }
        };
        core.DownloadStarting += OnDownload;
        core.NavigationCompleted += (_, _) => loaded.TrySetResult();
        try { log("iCloud al abrir: " + await CookieSummaryAsync()); } catch { }
        core.Navigate(Visible ? Home : Quiet);
        await loaded.Task;
    }

    /// <summary>
    /// Ejecuta un script de la app en iCloud.com y espera su resultado (promesas incluidas). La página no puede
    /// hablar con la app: es la app la que pregunta, con la sesión que el usuario abrió en la página de Apple.
    /// </summary>
    public async Task<System.Text.Json.JsonElement?> EvalAsync(string js)
    {
        var core = wv.CoreWebView2;
        if (core == null) return null;
        if (!Uri.TryCreate(core.Source, UriKind.Absolute, out var u) || u.Host != "www.icloud.com")
        {
            // Hace falta estar en www.icloud.com para hablar con iCloud (mismo origen que la web de Apple).
            var tcs = new TaskCompletionSource();
            void Done(object? s, CoreWebView2NavigationCompletedEventArgs e) { core.NavigationCompleted -= Done; tcs.TrySetResult(); }
            core.NavigationCompleted += Done;
            core.Navigate(Quiet);
            await Task.WhenAny(tcs.Task, Task.Delay(20000));
        }
        var arg = System.Text.Json.JsonSerializer.Serialize(new { expression = js, awaitPromise = true, returnByValue = true });
        var raw = await core.CallDevToolsProtocolMethodAsync("Runtime.evaluate", arg);
        using var doc = System.Text.Json.JsonDocument.Parse(raw);
        if (doc.RootElement.TryGetProperty("exceptionDetails", out var ex)) { log("iCloud script: " + ex.GetRawText()[..Math.Min(300, ex.GetRawText().Length)]); return null; }
        return doc.RootElement.GetProperty("result").TryGetProperty("value", out var v) ? v.Clone() : null;
    }

    static bool Allowed(string uri)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var u)) return false;
        if (u.Scheme is "about" or "blob" or "data") return true;
        if (u.Scheme != "https") return false;
        var h = u.Host.ToLowerInvariant();
        return h == "icloud.com" || h.EndsWith(".icloud.com") || h == "apple.com" || h.EndsWith(".apple.com")
            || h.EndsWith(".icloud-content.com") || h.EndsWith(".cdn-apple.com") || h.EndsWith(".apple-cloudkit.com");
    }

    static void OpenExternal(string uri)
    {
        if (Uri.TryCreate(uri, UriKind.Absolute, out var u) && u.Scheme is "https" or "http")
            try { Process.Start(new ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true }); } catch { }
    }

    void OnDownload(object? sender, CoreWebView2DownloadStartingEventArgs e)
    {
        // Sin el cuadro de descargas del navegador: se baja a una carpeta de paso y luego se coloca.
        var staging = Path.Combine(Store.Root, "icloud-dl");
        Directory.CreateDirectory(staging);
        var name = Path.GetFileName(e.ResultFilePath);
        if (string.IsNullOrWhiteSpace(name)) name = "iCloud.zip";
        var path = DeviceService.Unique(Path.Combine(staging, name));
        e.ResultFilePath = path;
        e.Handled = true;
        var op = e.DownloadOperation;
        active++;
        SetStatus($"Descargando {name}…");
        op.BytesReceivedChanged += (_, _) =>
        {
            long total = (long)(op.TotalBytesToReceive ?? 0);
            SetStatus(total > 0
                ? $"Descargando {name}: {DeviceService.Fmt(op.BytesReceived)} de {DeviceService.Fmt(total)}"
                : $"Descargando {name}: {DeviceService.Fmt(op.BytesReceived)}");
        };
        op.StateChanged += (_, _) =>
        {
            if (op.State == CoreWebView2DownloadState.InProgress) return;
            active--;
            if (op.State == CoreWebView2DownloadState.Interrupted)
            {
                SetStatus($"No se pudo descargar {name} ({op.InterruptReason}). Prueba otra vez.");
                log($"iCloud descarga interrumpida {name}: {op.InterruptReason}");
                return;
            }
            var opt = options();
            SetStatus($"Guardando {name}…");
            Task.Run(() =>
            {
                var r = CloudImport.Process(path, opt);
                lastFile = r.Last ?? lastFile;
                log($"iCloud: {name} -> guardadas {r.Saved}, ya estaban {r.Skipped}, errores {r.Errors.Count}");
                string msg = r.Saved + r.Skipped == 0 ? $"No se pudo guardar {name}: {string.Join("; ", r.Errors.Take(2))}"
                    : $"✓ {r.Saved} {(r.Saved == 1 ? "guardada" : "guardadas")}" + (r.Skipped > 0 ? $", {r.Skipped} ya estaban" : "")
                      + $" en {opt.Dest}" + (r.Errors.Count > 0 ? $" · {r.Errors.Count} con error" : "");
                SetStatus(msg);
            });
        };
    }

    void SetStatus(string text)
    {
        if (IsDisposed) return;
        if (InvokeRequired) { try { BeginInvoke(() => SetStatus(text)); } catch { } return; }
        status.Text = text;
        status.ForeColor = text.StartsWith("✓") ? Color.FromArgb(0x30, 0xD1, 0x58) : Dim;
    }

    void OpenFolder()
    {
        try
        {
            if (lastFile != null && File.Exists(lastFile)) Process.Start("explorer.exe", $"/select,\"{lastFile}\"");
            else { var d = options().Dest; Directory.CreateDirectory(d); Process.Start("explorer.exe", $"\"{d}\""); }
        }
        catch { }
    }
}
