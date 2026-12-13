using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace IPhoneFotos;

/// <summary>
/// Actualizaciones desde las releases de GitHub (crazyramirez/iphone-fotos). Busca la última al arrancar y cada
/// 6 horas, baja iPhoneFotos.exe a %LOCALAPPDATA%\iPhoneFotos\update, comprueba su SHA-256 con el que publica
/// GitHub y su versión, y la deja lista. Se instala al pulsar «Reiniciar» o al abrir la app la próxima vez:
/// el .exe en marcha se renombra a .old, el nuevo ocupa su sitio y se relanza.
/// </summary>
public sealed class Updater
{
    const string Repo = "crazyramirez/iphone-fotos", Asset = "iPhoneFotos.exe";
    public static readonly string Dir = Path.Combine(Store.Root, "update");
    static readonly string PendingFile = Path.Combine(Dir, "pending.json");

    readonly Action<object> post;
    readonly Func<bool> enabled;
    readonly System.Threading.Timer timer;
    int busy;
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
        timer = new System.Threading.Timer(_ => { if (this.enabled()) _ = Check(false); }, null, TimeSpan.FromSeconds(20), TimeSpan.FromHours(6));
    }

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
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("iPhoneFotos", Current.ToString(3)));
            http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            using var doc = JsonDocument.Parse(await http.GetStringAsync($"https://api.github.com/repos/{Repo}/releases/latest"));
            var r = doc.RootElement;
            string tag = r.GetProperty("tag_name").GetString() ?? "";
            if (!Version.TryParse(tag.TrimStart('v', 'V'), out var latest) || latest <= Current)
            {
                State = "none"; Latest = tag.TrimStart('v', 'V'); Send();
                if (manual) Store.Log($"actualización: al día (v{Current.ToString(3)})");
                return;
            }
            Latest = latest.ToString(3);
            Notes = r.TryGetProperty("body", out var b) ? b.GetString() : null;
            JsonElement? asset = null;
            foreach (var a in r.GetProperty("assets").EnumerateArray())
                if (a.GetProperty("name").GetString() == Asset) asset = a;
            if (asset == null) throw new Exception("la release no trae " + Asset);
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
            string dest = Path.Combine(Dir, $"iPhoneFotos-{Latest}.exe"), tmp = dest + ".part";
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
            var fv = FileVersionInfo.GetVersionInfo(tmp).ProductVersion?.Split('+')[0];
            if (!Version.TryParse(fv, out var got2) || got2 != latest) { File.Delete(tmp); throw new Exception($"el archivo dice ser la versión {fv}"); }
            File.Move(tmp, dest, true);
            File.WriteAllText(PendingFile, JsonSerializer.Serialize(new PendingInfo(Latest, dest, sha, Notes)));
            Store.Log($"actualización: v{Latest} lista ({sha})");
            State = "ready"; Send();
        }
        catch (Exception ex)
        {
            Store.Log("actualización: " + ex.Message);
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

    /// <summary>Al arrancar: espera a que cierre la versión anterior y limpia lo que dejó.</summary>
    public static string[] AfterUpdate(string[] args)
    {
        int i = Array.IndexOf(args, "--updated");
        if (i < 0) return args;
        if (i + 1 < args.Length && int.TryParse(args[i + 1], out int pid))
            try { Process.GetProcessById(pid).WaitForExit(15000); } catch { }
        var exe = Environment.ProcessPath;
        if (exe != null) for (int k = 0; k < 20; k++) { try { File.Delete(exe + ".old"); break; } catch { Thread.Sleep(250); } }
        Clean();
        return args.Where((_, k) => k != i && k != i + 1).ToArray();
    }
}
