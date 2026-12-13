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
}

/// <summary>
/// Habla con Fotos de iCloud usando la sesión que el usuario abrió en la app (página oficial de Apple; la app no
/// ve la contraseña). Sabe si hay sesión, deja entrar y salir y, por el identificador de cada foto
/// (ZCLOUDASSETGUID del iPhone), pide los enlaces de descarga del original, la versión editada y el vídeo de la
/// Live Photo. Solo lee: nunca cambia nada en la fototeca de iCloud.
/// </summary>
public sealed class ICloudSession(ICloudWeb web)
{
    /// <summary>State: ok | login (sin sesión) | noweb (cuenta sin acceso por web) | error.</summary>
    public sealed record Account(string State, string? Name, string? Email);

    public async Task<Account> AccountAsync()
    {
        try
        {
            await web.EnsureAsync();
            var v = await web.EvalAsync(Js.Validate);
            if (v is not { ValueKind: JsonValueKind.Object } o) return new("error", null, null);
            string? S(string k) => o.TryGetProperty(k, out var x) && x.ValueKind == JsonValueKind.String ? x.GetString() : null;
            return new(S("state") ?? "error", S("name"), S("email"));
        }
        catch (Exception ex) { Store.Log("iCloud estado: " + ex.Message); return new("error", null, null); }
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
        await web.ClearAsync();
        Store.Log("iCloud: sesión cerrada");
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
              if (r.status === 401 || r.status === 421 || r.status === 403) return { login: true };
              const j = await r.json();
              if (!j.dsInfo) return { login: true };
              if (j.dsInfo.isWebAccessAllowed === false || !j.webservices || !j.webservices.ckdatabasews) return { noweb: true };
              window.__ipf = { at: Date.now(), name: j.dsInfo.fullName || null, email: j.dsInfo.primaryEmail || j.dsInfo.appleId || null, base: j.webservices.ckdatabasews.url + '/database/1/com.apple.photos.cloud/production/private/records/lookup?remapEnums=true&dsid=' + encodeURIComponent(j.dsInfo.dsid) };
              return window.__ipf;
            };
            """;

        public const string Validate = "(async()=>{" + Setup + """
              try {
                const s = await ipfSetup(true);
                return { state: s.login ? 'login' : s.noweb ? 'noweb' : 'ok', name: s.name || null, email: s.email || null };
              } catch (e) { return { state: 'error' }; }
            })()
            """;

        public const string Logout = """
            (async()=>{
              try { await fetch('https://setup.icloud.com/setup/ws/1/logout', { method: 'POST', credentials: 'include', body: JSON.stringify({ trustBrowsers: false, allBrowsers: false }) }); } catch (e) {}
              window.__ipf = null;
              return true;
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
