using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;

namespace IPhoneFotos;

/// <summary>
/// El ayudante nativo (iCloudHelper, Swift): ventana de iCloud con WKWebView y el icono de la barra de menús.
/// Se habla con él por líneas JSON. Es la ventana de iCloud del Mac (como ICloudView en Windows).
/// </summary>
sealed class MacHelper : ICloudWeb, IDisposable
{
    Process? proc;
    int nextId;
    readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> pending = new();
    readonly object gate = new();
    volatile bool loginVisible;

    /// <summary>Avisos del menú: open, quit, autoStart (con su valor).</summary>
    public event Action<string, bool>? Menu;
    /// <summary>La ventana de iCloud se cerró.</summary>
    public event Action? Closed;
    /// <summary>Algo bajado desde la web de iCloud (archivo en la carpeta de paso).</summary>
    public event Action<string>? Downloaded;

    static string Staging => Path.Combine(Store.Root, "icloud-dl");

    public bool Available => File.Exists(HelperPath);
    static string HelperPath => Path.Combine(AppContext.BaseDirectory, "iCloudHelper");

    void Start()
    {
        lock (gate)
        {
            if (proc is { HasExited: false }) return;
            var psi = new ProcessStartInfo(HelperPath)
            {
                UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            Directory.CreateDirectory(Staging);
            psi.ArgumentList.Add(Staging);
            proc = Process.Start(psi) ?? throw new IOException("no arranca el ayudante de iCloud");
            var p = proc;
            new Thread(() => ReadLoop(p)) { IsBackground = true, Name = "iCloudHelper" }.Start();
            p.ErrorDataReceived += (_, e) => { if (!string.IsNullOrEmpty(e.Data)) Store.Log("ayudante: " + e.Data); };
            p.BeginErrorReadLine();
        }
    }

    void ReadLoop(Process p)
    {
        try
        {
            string? line;
            while ((line = p.StandardOutput.ReadLine()) != null)
            {
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var m = doc.RootElement;
                    if (m.TryGetProperty("event", out var ev))
                    {
                        switch (ev.GetString())
                        {
                            case "closed": loginVisible = false; Closed?.Invoke(); break;
                            case "download":
                                if (m.TryGetProperty("path", out var dp) && dp.GetString() is string path
                                    && Path.GetFullPath(path).StartsWith(Path.GetFullPath(Staging) + Path.DirectorySeparatorChar))
                                    Downloaded?.Invoke(path);
                                break;
                            case "menu":
                                Menu?.Invoke(m.GetProperty("action").GetString() ?? "",
                                    m.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.True);
                                break;
                        }
                        continue;
                    }
                    if (m.TryGetProperty("id", out var idv) && idv.ValueKind == JsonValueKind.Number && pending.TryRemove(idv.GetInt32(), out var tcs))
                        tcs.TrySetResult(m.Clone());
                }
                catch (Exception ex) { Store.Log("ayudante (respuesta): " + ex.Message); }
            }
        }
        catch { }
        foreach (var kv in pending) if (pending.TryRemove(kv.Key, out var t)) t.TrySetException(new IOException("el ayudante de iCloud se cerró"));
        loginVisible = false;
    }

    async Task<JsonElement> Call(object cmd, int timeoutMs = 120000)
    {
        Start();
        int id = Interlocked.Increment(ref nextId);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = tcs;
        var json = JsonSerializer.Serialize(cmd);
        // Se añade el id al objeto.
        json = "{\"id\":" + id + "," + json[1..];
        lock (gate) { proc!.StandardInput.WriteLine(json); proc.StandardInput.Flush(); }
        var done = await Task.WhenAny(tcs.Task, Task.Delay(timeoutMs));
        if (done != tcs.Task) { pending.TryRemove(id, out _); throw new TimeoutException("el ayudante de iCloud no responde"); }
        var r = await tcs.Task;
        if (r.TryGetProperty("error", out var err)) throw new IOException("iCloud: " + err.GetString());
        return r;
    }

    public async Task EnsureAsync() => await Call(new { cmd = "ensure" });

    public async Task<JsonElement?> EvalAsync(string js)
    {
        var r = await Call(new { cmd = "eval", js });
        if (!r.TryGetProperty("json", out var j) || j.GetString() is not string s) return null;
        using var doc = JsonDocument.Parse(s);
        return doc.RootElement.Clone();
    }

    public async Task ShowLoginAsync(string text)
    {
        loginVisible = true;
        await Call(new { cmd = "show", text });
    }

    public void HideLogin()
    {
        loginVisible = false;
        _ = Call(new { cmd = "hide" }).ContinueWith(_ => { });
    }

    public bool LoginVisible => loginVisible;

    /// <summary>Visor de Fotos de iCloud (ver, borrar, editar o descargar con la cuenta de la app).</summary>
    public async Task ShowViewerAsync(string text)
    {
        await Call(new { cmd = "show", text });
    }

    public void SetStatus(string text) => _ = Call(new { cmd = "status", text }).ContinueWith(_ => { });

    public async Task ClearAsync() => await Call(new { cmd = "clear" });

    public async Task PersistAsync()
    {
        var r = await Call(new { cmd = "persist", days = 30 });
        if (r.TryGetProperty("n", out var n) && n.GetInt32() > 0) Store.Log($"iCloud: sesión guardada en este Mac ({n.GetInt32()} cookies)");
    }

    /// <summary>Icono de la barra de menús con el estado de «Abrir al conectar el iPhone».</summary>
    public void SetMenu(bool autoStart, string version)
    {
        try { _ = Call(new { cmd = "menu", autoStart, version }).ContinueWith(t => { if (t.Exception != null) Store.Log("menú: " + t.Exception.InnerException?.Message); }); }
        catch (Exception ex) { Store.Log("menú: " + ex.Message); }
    }

    public void Dispose()
    {
        try { proc?.StandardInput.Close(); } catch { }
        try { if (proc is { HasExited: false } && !proc.WaitForExit(1500)) proc.Kill(); } catch { }
    }
}
