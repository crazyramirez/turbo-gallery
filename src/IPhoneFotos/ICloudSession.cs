using System.Text.Json;

namespace IPhoneFotos;

/// <summary>La ventana de iCloud de cada sistema (WebView2 en Windows, WKWebView en el Mac).</summary>
public interface ICloudWeb
{
    /// <summary>Prepara iCloud.com (escondido) con la sesión guardada de la app.</summary>
    Task EnsureAsync();
    /// <summary>Ejecuta un script de la app en www.icloud.com y devuelve su resultado (espera promesas).</summary>
    Task<JsonElement?> EvalAsync(string js);
    /// <summary>Enseña la página de Apple para iniciar sesión, con un aviso arriba.</summary>
    Task ShowLoginAsync(string text);
    void HideLogin();
    bool LoginVisible { get; }
    /// <summary>Borra cookies y datos guardados de la sesión (cerrar sesión en este ordenador).</summary>
    Task ClearAsync();
    /// <summary>
    /// Guarda en disco las cookies de sesión de Apple/iCloud (las que se pierden al cerrar el navegador), para que
    /// la sesión siga al reabrir o actualizar la app. Solo las de icloud.com y apple.com, en el perfil de la app.
    /// </summary>
    Task PersistAsync();
    /// <summary>Resumen de las cookies de Apple para el registro: cuántas hay y, de las de la sesión, nombre y
    /// caducidad. Nunca valores.</summary>
    Task<string> CookieSummaryAsync() => Task.FromResult("");
}

/// <summary>
/// Habla con Fotos de iCloud usando la sesión que el usuario abrió en la app (página oficial de Apple; la app no
/// ve la contraseña). Sabe si hay sesión, deja entrar y salir y, por el identificador de cada foto
/// (ZCLOUDASSETGUID del iPhone), pide los enlaces de descarga del original, la versión editada y el vídeo de la
/// Live Photo. Además, a petición del usuario (con confirmación en la interfaz), manda fotos a «Eliminado
/// recientemente», las recupera o cambia su favorita: lo mismo que hace iCloud.com, nada más.
/// </summary>
public sealed class ICloudSession(ICloudWeb web)
{
    /// <summary>State: ok | login (sin sesión) | noweb (cuenta sin acceso por web) | error.</summary>
    public sealed record Account(string State, string? Name, string? Email, string? Why = null);

    bool warm;
    int ticks;
    /// <summary>Marca en disco de que hay una sesión abierta en este ordenador: al arrancar se revisa sola.</summary>
    static readonly string Marker = Path.Combine(Store.Root, "icloud-session");
    /// <summary>Cada cuántos minutos se le pregunta a Apple por la sesión mientras la app está abierta.</summary>
    const int RefreshEvery = 5;

    /// <summary>La última comprobación vio la sesión abierta.</summary>
    public bool SignedIn { get; private set; }

    /// <summary>
    /// Se llama cada minuto. Mantiene viva la sesión de iCloud aunque la app pase horas en la bandeja: al arrancar,
    /// si había sesión, la recupera sin esperar a que haga falta; luego le pregunta a Apple cada pocos minutos (como
    /// hace iCloud.com abierta en un navegador, para que no la cierre por inactividad) y vuelve a guardar las cookies.
    /// </summary>
    public async Task KeepAsync()
    {
        if (Interlocked.Exchange(ref keeping, 1) == 1) return;   // la anterior aún no ha terminado
        try { await KeepCoreAsync(); } finally { Volatile.Write(ref keeping, 0); }
    }

    int keeping;

    async Task KeepCoreAsync()
    {
        ticks++;
        if (!SignedIn)
        {
            if (!warm && File.Exists(Marker))
            {
                var a = await AccountAsync();
                Store.Log(a.State == "ok" ? "iCloud: sesión recuperada al abrir la app" : $"iCloud: no se pudo recuperar la sesión al abrir ({a.State}{(a.Why != null ? ", " + a.Why : "")})");
            }
            return;
        }
        if (ticks % RefreshEvery == 0)
        {
            try
            {
                var a = await Validate();
                if (a.State == "login")
                {
                    SignedIn = false;
                    Store.Log($"iCloud: Apple cerró la sesión ({a.Why ?? "sin motivo"}) · {await web.CookieSummaryAsync()}");
                    return;
                }
            }
            catch (Exception ex) { Store.Log("iCloud renovar sesión: " + ex.Message); }
        }
        await PersistNowAsync();
    }

    async Task PersistNowAsync()
    {
        if (!SignedIn) return;
        try { await web.PersistAsync(); } catch (Exception ex) { Store.Log("iCloud guardar sesión: " + ex.Message); }
    }

    /// <summary>Guarda la sesión antes de cerrar o actualizar, con tope de tiempo para no esperar de más.</summary>
    public Task KeepBeforeExitAsync() => Task.WhenAny(PersistNowAsync(), Task.Delay(2000));

    public async Task<Account> AccountAsync()
    {
        try
        {
            await web.EnsureAsync();
            var a = await Validate();
            // Recién abierta la app, iCloud.com puede tardar unos segundos en recuperar la sesión guardada por su
            // cuenta (con «Mantener la sesión iniciada»): se le da ese margen antes de decir que no hay sesión.
            bool first = !warm;
            for (int k = 0; !warm && a.State == "login" && k < 4; k++) { await Task.Delay(2500); a = await Validate(); }
            warm = true;
            if (first && a.State != "ok" && File.Exists(Marker))
                Store.Log($"iCloud: la sesión guardada no vale ({a.State}{(a.Why != null ? ", " + a.Why : "")}) · {await web.CookieSummaryAsync()}");
            if (a.State is "ok" or "login") SignedIn = a.State == "ok";
            if (a.State == "ok")
            {
                try { if (!File.Exists(Marker)) File.WriteAllText(Marker, ""); } catch { }
                await PersistNowAsync();
            }
            return a;
        }
        catch (Exception ex) { Store.Log("iCloud estado: " + ex.Message); return new("error", null, null); }
    }

    async Task<Account> Validate()
    {
        var v = await web.EvalAsync(Js.Validate);
        if (v is not { ValueKind: JsonValueKind.Object } o) return new("error", null, null);
        string? S(string k) => o.TryGetProperty(k, out var x) && x.ValueKind == JsonValueKind.String ? x.GetString() : null;
        return new(S("state") ?? "error", S("name"), S("email"), S("why"));
    }

    public async Task<string> StateAsync() => (await AccountAsync()).State;

    /// <summary>
    /// Hace falta sesión: si no la hay, enseña la página de Apple y espera. Devuelve ok, noweb o cancel (se cerró).
    /// </summary>
    public async Task<string> LoginAsync(string text)
    {
        var s = await StateAsync();
        if (s is "ok" or "noweb") return s;
        await web.ShowLoginAsync(text);
        while (web.LoginVisible)
        {
            await Task.Delay(2500);
            if (!web.LoginVisible) break;
            s = await StateAsync();
            if (s is "ok" or "noweb") { web.HideLogin(); Store.Log("iCloud: sesión iniciada"); return s; }
        }
        return "cancel";
    }

    /// <summary>Cierra la sesión de iCloud de la app: avisa a Apple y borra los datos guardados en este ordenador.</summary>
    public async Task LogoutAsync()
    {
        try { await web.EnsureAsync(); await web.EvalAsync(Js.Logout); } catch (Exception ex) { Store.Log("iCloud salir: " + ex.Message); }
        SignedIn = false;
        try { File.Delete(Marker); } catch { }
        await web.ClearAsync();
        Store.Log("iCloud: sesión cerrada");
    }

    /// <summary>Cambia campos de fotos (isDeleted, isFavorite). Devuelve id → "ok" o el error de iCloud.</summary>
    /// <summary>progress recibe cuántas van hechas (por tandas, para poder enseñar el avance).</summary>
    public async Task<Dictionary<string, string>> ModifyAsync(List<string> guids, string field, int value, Action<int>? progress = null)
    {
        if (field is not ("isDeleted" or "isFavorite")) throw new ArgumentException(field);
        var result = new Dictionary<string, string>();
        await web.EnsureAsync();
        // Tandas pequeñas al principio del rango para que la barra avance con soltura; máximo 100 por llamada.
        var size = Math.Clamp(guids.Count / 20, 10, 100);
        foreach (var chunk in guids.Chunk(size))
        {
            var js = Js.Modify.Replace("__GUIDS__", JsonSerializer.Serialize(chunk))
                .Replace("__FIELDS__", JsonSerializer.Serialize(new Dictionary<string, object> { [field] = new { value } }));
            var v = await web.EvalAsync(js);
            if (v is not { ValueKind: JsonValueKind.Object } o || !o.TryGetProperty("ok", out var ok) || !ok.GetBoolean())
            {
                string err = v is { ValueKind: JsonValueKind.Object } e && e.TryGetProperty("err", out var x) ? x.ToString() : "sin respuesta";
                foreach (var g in chunk) result[g] = err;
                progress?.Invoke(result.Count);
                continue;
            }
            foreach (var p in o.GetProperty("items").EnumerateObject()) result[p.Name] = p.Value.GetString() ?? "?";
            foreach (var g in chunk) result.TryAdd(g, "no encontrada en iCloud");
            progress?.Invoke(result.Count);
        }
        return result;
    }

    public async Task<Dictionary<string, CloudRes>?> LookupAsync(List<string> guids)
    {
        await web.EnsureAsync();
        var v = await web.EvalAsync(Js.Lookup.Replace("__GUIDS__", JsonSerializer.Serialize(guids)));
        if (v is not { ValueKind: JsonValueKind.Object } o || !o.TryGetProperty("ok", out var ok) || !ok.GetBoolean()) return null;
        var map = new Dictionary<string, CloudRes>();
        foreach (var p in o.GetProperty("items").EnumerateObject())
        {
            var e = p.Value;
            string? S(string k) => e.TryGetProperty(k, out var x) && x.ValueKind == JsonValueKind.String ? x.GetString() : null;
            long L(string k) => e.TryGetProperty(k, out var x) && x.ValueKind == JsonValueKind.Number ? x.GetInt64() : 0;
            var name = S("name"); var url = S("url");
            if (name == null || url == null) continue;
            string? editUrl = S("editUrl");
            string? editName = editUrl == null ? null : EditName(name, S("editType"));
            string mov = Path.ChangeExtension(name, ".MOV");
            map[p.Name] = new CloudRes(name, L("size"), Fill(url, name),
                S("liveUrl") == null ? null : mov, L("liveSize"), S("liveUrl") is string lu ? Fill(lu, mov) : null,
                editName, L("editSize"), editUrl == null ? null : Fill(editUrl, editName!),
                S("medUrl") is string mu ? Fill(mu, "med.jpg") : null);
        }
        return map;
    }

    /// <summary>Los enlaces de Apple traen «${f}» donde va el nombre del archivo.</summary>
    static string Fill(string url, string name) => url.Replace("${f}", Uri.EscapeDataString(name));

    static string EditName(string orig, string? type)
    {
        var ext = type switch
        {
            "public.heic" => ".HEIC", "public.png" => ".PNG", "com.apple.quicktime-movie" => ".MOV", "public.mpeg-4" => ".MP4",
            _ => ".JPG",
        };
        var b = Path.GetFileNameWithoutExtension(orig);
        if (b.StartsWith("IMG_", StringComparison.OrdinalIgnoreCase) && !b.StartsWith("IMG_E", StringComparison.OrdinalIgnoreCase)) b = "IMG_E" + b[4..];
        return b + ext;
    }

    static class Js
    {
        const string Setup = """
            const ipfSetup = async (force) => {
              if (!force && window.__ipf && Date.now() - window.__ipf.at < 600000) return window.__ipf;
              const r = await fetch('https://setup.icloud.com/setup/ws/1/validate', { method: 'POST', credentials: 'include', body: 'null' });
              if (r.status === 401 || r.status === 421 || r.status === 403) return { login: true, why: 'validate ' + r.status };
              const j = await r.json();
              if (!j.dsInfo) return { login: true, why: 'validate ' + r.status + ' sin cuenta' };
              if (j.dsInfo.isWebAccessAllowed === false || !j.webservices || !j.webservices.ckdatabasews) return { noweb: true };
              window.__ipf = { at: Date.now(), name: j.dsInfo.fullName || null, email: j.dsInfo.primaryEmail || j.dsInfo.appleId || null, base: j.webservices.ckdatabasews.url + '/database/1/com.apple.photos.cloud/production/private/records/lookup?remapEnums=true&dsid=' + encodeURIComponent(j.dsInfo.dsid) };
              return window.__ipf;
            };
            """;

        public const string Validate = "(async()=>{" + Setup + """
              try {
                const s = await ipfSetup(true);
                return { state: s.login ? 'login' : s.noweb ? 'noweb' : 'ok', name: s.name || null, email: s.email || null, why: s.why || null };
              } catch (e) { return { state: 'error', why: String(e).slice(0, 120) }; }
            })()
            """;

        public const string Logout = """
            (async()=>{
              try { await fetch('https://setup.icloud.com/setup/ws/1/logout', { method: 'POST', credentials: 'include', body: JSON.stringify({ trustBrowsers: false, allBrowsers: false }) }); } catch (e) {}
              window.__ipf = null;
              return true;
            })()
            """;

        /// <summary>Actualiza campos de CPLAsset (como iCloud.com al borrar, recuperar o marcar favorita).</summary>
        public const string Modify = "(async()=>{" + Setup + """
              let s = await ipfSetup(false);
              if (!s.base) return { ok: false, err: 'login' };
              const call = async (path, body) => {
                const go = () => fetch(s.base.replace('/records/lookup', path), { method: 'POST', credentials: 'include', headers: { 'Content-Type': 'text/plain' }, body: JSON.stringify(body) });
                let r = await go();
                if (r.status === 401 || r.status === 421) { s = await ipfSetup(true); if (!s.base) throw 'login'; r = await go(); }
                if (!r.ok) throw 'http ' + r.status;
                return r.json();
              };
              try {
                const guids = __GUIDS__, fields = __FIELDS__, zoneID = { zoneName: 'PrimarySync' }, out = {};
                const look = await call('/records/lookup', { records: guids.map((g) => ({ recordName: g })), zoneID });
                const ops = [];
                for (const a of look.records || []) {
                  if (a.serverErrorCode || !a.recordChangeTag) { out[a.recordName] = a.serverErrorCode || 'sin versión'; continue; }
                  ops.push({ operationType: 'update', record: { recordName: a.recordName, recordType: a.recordType || 'CPLAsset', recordChangeTag: a.recordChangeTag, fields } });
                }
                if (ops.length) {
                  const m = await call('/records/modify', { operations: ops, zoneID, atomic: false, desiredKeys: Object.keys(fields) });
                  for (const r of m.records || []) out[r.recordName] = r.serverErrorCode ? r.serverErrorCode + (r.reason ? ': ' + r.reason : '') : 'ok';
                }
                return { ok: true, items: out };
              } catch (e) { return { ok: false, err: String(e) }; }
            })()
            """;

        public const string Lookup = "(async()=>{" + Setup + """
              let s = await ipfSetup(false);
              if (!s.base) return { ok: false };
              const post = async (records) => {
                let r = await fetch(s.base, { method: 'POST', credentials: 'include', headers: { 'Content-Type': 'text/plain' }, body: JSON.stringify({ records, zoneID: { zoneName: 'PrimarySync' } }) });
                if (r.status === 401 || r.status === 421) { s = await ipfSetup(true); if (!s.base) throw 'login'; r = await fetch(s.base, { method: 'POST', credentials: 'include', headers: { 'Content-Type': 'text/plain' }, body: JSON.stringify({ records, zoneID: { zoneName: 'PrimarySync' } }) }); }
                if (!r.ok) throw 'http ' + r.status;
                return (await r.json()).records || [];
              };
              try {
                const guids = __GUIDS__;
                const assets = await post(guids.map((g) => ({ recordName: g })));
                const byMaster = {}, out = {};
                for (const a of assets) {
                  const f = a.fields; if (!f || !f.masterRef) continue;
                  const it = out[a.recordName] = {};
                  const ed = f.resJPEGFullRes || f.resVidFullRes;
                  if (ed && ed.value && ed.value.downloadURL) {
                    it.editUrl = ed.value.downloadURL; it.editSize = ed.value.size;
                    const t = f.resJPEGFullRes ? f.resJPEGFullFileType : f.resVidFullFileType; it.editType = t && t.value;
                  }
                  byMaster[f.masterRef.value.recordName] = a.recordName;
                }
                const masters = await post(Object.keys(byMaster).map((m) => ({ recordName: m })));
                for (const m of masters) {
                  const f = m.fields, it = out[byMaster[m.recordName]]; if (!f || !it) continue;
                  try { it.name = decodeURIComponent(escape(atob(f.filenameEnc.value))); } catch (e) { it.name = null; }
                  if (f.resOriginalRes) { it.url = f.resOriginalRes.value.downloadURL; it.size = f.resOriginalRes.value.size; }
                  if (f.resOriginalVidComplRes) { it.liveUrl = f.resOriginalVidComplRes.value.downloadURL; it.liveSize = f.resOriginalVidComplRes.value.size; }
                  if (f.resJPEGMedRes) it.medUrl = f.resJPEGMedRes.value.downloadURL;
                }
                return { ok: true, items: out };
              } catch (e) { return { ok: false, err: String(e) }; }
            })()
            """;
    }
}
