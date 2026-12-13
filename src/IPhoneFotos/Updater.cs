using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace IPhoneFotos;

/// <summary>
/// Actualizaciones desde las releases de GitHub (crazyramirez/turbo-gallery, antes iphone-fotos). Busca la última al arrancar y luego
/// cada 2 horas (antes si falló: a los 5, 15, 30 y 60 minutos; a los 10 si la versión de este sistema aún se está
/// compilando; en cuanto vuelve la red o el equipo sale de reposo). Pregunta con ETag, así que mirar no gasta
/// cupo de GitHub si no hay nada nuevo. Baja el archivo a %LOCALAPPDATA%\iPhoneFotos\update, comprueba su
/// SHA-256 con el que publica GitHub y su versión, y la deja lista. La ventana la instala sola cuando no molesta
/// (app escondida, o tú sin tocar el ordenador un rato, y nada en marcha) o al pulsar «Reiniciar»:
/// el .exe en marcha se renombra a .old, el nuevo ocupa su sitio y se relanza.
/// </summary>
public sealed class Updater
{
    const string Repo = "crazyramirez/turbo-gallery";
    /// <summary>El archivo de la release para este sistema: el .exe de Windows o el .zip con la app de Mac.</summary>
    static string Asset => OperatingSystem.IsMacOS()
        ? (System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "TurboGallery-mac-arm64.zip" : "TurboGallery-mac-x64.zip")
        : "TurboGallery.exe";
    /// <summary>Nombre del archivo cuando la app se llamaba iPhone Fotos (por si una release solo lo trae así).</summary>
    static string OldAsset => Asset.Replace("TurboGallery", "iPhoneFotos");
    public static readonly string Dir = Path.Combine(Store.Root, "update");
    static readonly string PendingFile = Path.Combine(Dir, "pending.json");

    readonly Action<object> post;
    readonly Func<bool> enabled;
    readonly System.Threading.Timer timer;
    int busy;
    DateTime next = DateTime.MinValue;   // próxima comprobación (hora real: tras un reposo toca enseguida)
    int fails;
    string? etag, etagTag;
    static readonly TimeSpan Every = TimeSpan.FromHours(2);
    public string State { get; private set; } = "idle";   // idle | checking | none | downloading | ready | error
    public string? Latest { get; private set; }
    public string? Notes { get; private set; }
    public string? Error { get; private set; }
    public int Pct { get; private set; }

    public static Version Current => Version.TryParse(Application.ProductVersion.Split('+')[0], out var v) ? v : new Version(0, 0);

    public Updater(Action<object> post, Func<bool> enabled)
    {
        this.post = post;
        this.enabled = enabled;
        var p = Pending();
        if (p != null) { State = "ready"; Latest = p.Version; Notes = p.Notes; }
        next = DateTime.UtcNow.AddSeconds(20);
        timer = new System.Threading.Timer(_ => Tick(), null, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1));
        System.Net.NetworkInformation.NetworkChange.NetworkAvailabilityChanged += (_, e) =>
        {
            if (e.IsAvailable && State is "error" or "idle") next = DateTime.UtcNow.AddSeconds(15);
        };
    }

    void Tick()
    {
        if (!enabled() || State is "ready" or "downloading" or "checking") return;
        if (DateTime.UtcNow >= next) _ = Check(false);
    }

    /// <summary>Cuándo volver a mirar: con un poco de azar para no ir todos a la vez.</summary>
    void Plan(TimeSpan wait) => next = DateTime.UtcNow + wait + TimeSpan.FromSeconds(Random.Shared.Next(0, 120));

    /// <summary>Minutos sin tocar teclado ni ratón para que se pueda reiniciar la app con la ventana abierta.</summary>
    public static readonly TimeSpan IdleToInstall = TimeSpan.FromMinutes(20);

    /// <summary>
    /// ¿Instalar ya la versión bajada? Sí si está activada la automática, no hay nada en marcha y no molesta:
    /// la app está escondida, o la ventana está abierta pero llevas un buen rato sin usar el ordenador.
    /// </summary>
    public bool ShouldInstall(bool hidden, bool busy, TimeSpan idle) =>
        State == "ready" && enabled() && !busy && (hidden || idle >= IdleToInstall);

    public void Send() => post(new { type = "update", state = State, version = Latest, current = Current.ToString(3), notes = Notes, pct = Pct, error = Error });

    sealed record PendingInfo(string Version, string Path, string Sha256, string? Notes);

    /// <summary>Una actualización ya bajada y comprobada que es más nueva que esta versión.</summary>
    static PendingInfo? Pending()
    {
        try
        {
            if (!File.Exists(PendingFile)) return null;
            var p = JsonSerializer.Deserialize<PendingInfo>(File.ReadAllText(PendingFile));
            if (p == null || !File.Exists(p.Path) || !Version.TryParse(p.Version, out var v) || v <= Current) { Clean(); return null; }
            if (!Sha(p.Path).Equals(p.Sha256, StringComparison.OrdinalIgnoreCase)) { Clean(); return null; }
            return p;
        }
        catch { return null; }
    }

    static void Clean() { try { if (Directory.Exists(Dir)) Directory.Delete(Dir, true); } catch { } }

    static string Sha(string path)
    {
        using var f = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(f)).ToLowerInvariant();
    }

    public async Task Check(bool manual)
    {
        if (Interlocked.Exchange(ref busy, 1) == 1) return;
        try
        {
            if (State == "ready") { Send(); return; }
            State = "checking"; Error = null; Send();
            Plan(Every);   // si algo va mal se acorta abajo
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("TurboGallery", Current.ToString(3)));
            http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repo}/releases/latest");
            if (etag != null && !manual) req.Headers.TryAddWithoutValidation("If-None-Match", etag);
            using var head = await http.SendAsync(req);
            if (head.StatusCode == System.Net.HttpStatusCode.NotModified && etagTag != null)
            {
                fails = 0; State = "none"; Latest = etagTag; Send();   // nada nuevo desde la última vez
                return;
            }
            head.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await head.Content.ReadAsStringAsync());
            var r = doc.RootElement;
            string tag = r.GetProperty("tag_name").GetString() ?? "";
            fails = 0;
            if (!Version.TryParse(tag.TrimStart('v', 'V'), out var latest) || latest <= Current)
            {
                etag = head.Headers.ETag?.ToString(); etagTag = tag.TrimStart('v', 'V');
                State = "none"; Latest = etagTag; Send();
                if (manual) Store.Log($"actualización: al día (v{Current.ToString(3)})");
                return;
            }
            etag = null;
            Latest = latest.ToString(3);
            Notes = r.TryGetProperty("body", out var b) ? b.GetString() : null;
            JsonElement? asset = null;
            foreach (var a in r.GetProperty("assets").EnumerateArray())
            {
                var name = a.GetProperty("name").GetString();
                if (name == Asset || (name == OldAsset && asset == null)) asset = a;
            }
            if (asset == null)
            {
                // La versión de este sistema aún se está compilando (Actions): se mira más tarde.
                Store.Log($"actualización: v{Latest} aún sin {Asset}");
                State = "none"; Latest = Current.ToString(3); Send();
                Plan(TimeSpan.FromMinutes(10));
                return;
            }
            string url = asset.Value.GetProperty("browser_download_url").GetString()!;
            // El SHA-256 que calcula GitHub del archivo subido (o, si no lo da, el de las notas).
            string? want = asset.Value.TryGetProperty("digest", out var d) && d.GetString() is string dg && dg.StartsWith("sha256:") ? dg[7..] : null;
            if (want == null && Notes != null)
            {
                var m = System.Text.RegularExpressions.Regex.Match(Notes, @"SHA-256[^`]*`[^`]*`:\s*`([0-9a-fA-F]{64})`");
                if (m.Success) want = m.Groups[1].Value;
            }
            if (want == null) throw new Exception("GitHub no da el SHA-256 del archivo");

            Store.Log($"actualización: bajando v{Latest}");
            State = "downloading"; Pct = 0; Send();
            Directory.CreateDirectory(Dir);
            string dest = Path.Combine(Dir, $"TurboGallery-{Latest}{Path.GetExtension(Asset)}"), tmp = dest + ".part";
            using (var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead))
            {
                resp.EnsureSuccessStatusCode();
                long total = resp.Content.Headers.ContentLength ?? 0, got = 0;
                await using var src = await resp.Content.ReadAsStreamAsync();
                await using var f = File.Create(tmp);
                var buf = new byte[1 << 16];
                int n, last = -1;
                while ((n = await src.ReadAsync(buf)) > 0)
                {
                    await f.WriteAsync(buf.AsMemory(0, n));
                    got += n;
                    int pct = total > 0 ? (int)(got * 100 / total) : 0;
                    if (pct / 5 != last / 5) { last = pct; Pct = pct; Send(); }
                }
            }
            string sha = Sha(tmp);
            if (!sha.Equals(want, StringComparison.OrdinalIgnoreCase)) { File.Delete(tmp); throw new Exception("el SHA-256 del archivo bajado no coincide"); }
            if (OperatingSystem.IsWindows())
            {
                var fv = FileVersionInfo.GetVersionInfo(tmp).ProductVersion?.Split('+')[0];
                if (!Version.TryParse(fv, out var got2) || got2 != latest) { File.Delete(tmp); throw new Exception($"el archivo dice ser la versión {fv}"); }
            }
            File.Move(tmp, dest, true);
            File.WriteAllText(PendingFile, JsonSerializer.Serialize(new PendingInfo(Latest, dest, sha, Notes)));
            Store.Log($"actualización: v{Latest} lista ({sha})");
            State = "ready"; Send();
        }
        catch (Exception ex)
        {
            Store.Log("actualización: " + ex.Message);
            fails++;
            Plan(TimeSpan.FromMinutes(fails switch { 1 => 5, 2 => 15, 3 => 30, _ => 60 }));
            State = "error"; Error = ex is HttpRequestException ? "Sin conexión con GitHub." : ex.Message; Send();
        }
        finally { Volatile.Write(ref busy, 0); }
    }

    /// <summary>
    /// Pone el .exe nuevo en el sitio del actual y lo arranca. Devuelve false si no se pudo (y no toca nada).
    /// </summary>
    public static bool Install(string[] args)
    {
        var p = Pending();
        var exe = Environment.ProcessPath;
        if (p == null || exe == null) return false;
        if (OperatingSystem.IsMacOS()) return InstallMac(p, exe, args);
        string old = exe + ".old";
        try
        {
            try { File.Delete(old); } catch { }
            File.Move(exe, old);   // Windows deja renombrar el .exe en marcha
            try { File.Copy(p.Path, exe, true); }
            catch { File.Move(old, exe); throw; }
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false };
            foreach (var a in args) psi.ArgumentList.Add(a);
            psi.ArgumentList.Add("--updated");
            psi.ArgumentList.Add(Environment.ProcessId.ToString());
            Process.Start(psi);
            Store.Log($"actualización: instalada v{p.Version}, se relanza");
            return true;
        }
        catch (Exception ex)
        {
            Store.Log("actualización: no se pudo instalar: " + ex.Message);
            return false;
        }
    }

    /// <summary>.app en la que corre este proceso (…/Turbo Gallery.app/Contents/MacOS/TurboGallery).</summary>
    static string? MacBundle(string exe)
    {
        var d = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(exe)));
        return d != null && d.EndsWith(".app", StringComparison.OrdinalIgnoreCase) ? d : null;
    }

    static int Run(string file, params string[] args)
    {
        var psi = new ProcessStartInfo(file) { UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var pr = Process.Start(psi)!;
        pr.WaitForExit(120000);
        return pr.ExitCode;
    }

    /// <summary>Mac: descomprime la .app nueva, la pone en el sitio de la actual (que pasa a .old) y la abre.
    /// Si la nueva trae otro nombre (iPhone Fotos.app → Turbo Gallery.app) se queda con el nuevo, en la misma carpeta.</summary>
    static bool InstallMac(PendingInfo p, string exe, string[] args)
    {
        var bundle = MacBundle(exe);
        if (bundle == null) return false;
        string work = Path.Combine(Dir, "new");
        try
        {
            if (Directory.Exists(work)) Directory.Delete(work, true);
            Directory.CreateDirectory(work);
            if (Run("/usr/bin/ditto", "-x", "-k", p.Path, work) != 0) throw new Exception("no se pudo descomprimir");
            var app = Directory.GetDirectories(work, "*.app").FirstOrDefault() ?? throw new Exception("el zip no trae la app");
            Run("/usr/bin/xattr", "-dr", "com.apple.quarantine", app);
            var target = Path.Combine(Path.GetDirectoryName(bundle)!, Path.GetFileName(app));
            if (target != bundle && Directory.Exists(target)) target = bundle;   // ya hay otra con ese nombre: no se toca
            var old = target + ".old";   // AfterUpdate la busca junto a la app nueva
            if (Directory.Exists(old)) Directory.Delete(old, true);
            Directory.Move(bundle, old);   // macOS deja mover la app en marcha
            try { Directory.Move(app, target); }
            catch { Directory.Move(old, bundle); throw; }
            if (target != bundle) Store.Log($"actualización: la app pasa a llamarse {Path.GetFileName(target)}");
            var open = new List<string> { "-n", target, "--args" };
            open.AddRange(args);
            open.Add("--updated");
            open.Add(Environment.ProcessId.ToString());
            var psi = new ProcessStartInfo("/usr/bin/open") { UseShellExecute = false };
            foreach (var a in open) psi.ArgumentList.Add(a);
            Process.Start(psi);
            Store.Log($"actualización: instalada v{p.Version}, se relanza");
            return true;
        }
        catch (Exception ex)
        {
            Store.Log("actualización: no se pudo instalar: " + ex.Message);
            return false;
        }
    }

    /// <summary>Al arrancar: espera a que cierre la versión anterior y limpia lo que dejó.</summary>
    public static string[] AfterUpdate(string[] args)
    {
        int i = Array.IndexOf(args, "--updated");
        if (i < 0) return args;
        if (i + 1 < args.Length && int.TryParse(args[i + 1], out int pid))
            try { Process.GetProcessById(pid).WaitForExit(15000); } catch { }
        var exe = Environment.ProcessPath;
        if (exe != null && OperatingSystem.IsMacOS() && MacBundle(exe) is string b)
            try { if (Directory.Exists(b + ".old")) Directory.Delete(b + ".old", true); } catch { }
        else if (exe != null) for (int k = 0; k < 20; k++) { try { File.Delete(exe + ".old"); break; } catch { Thread.Sleep(250); } }
        Clean();
        return args.Where((_, k) => k != i && k != i + 1).ToArray();
    }
}
