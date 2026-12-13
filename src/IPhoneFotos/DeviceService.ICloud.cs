using System.Net.Http.Headers;

namespace IPhoneFotos;

/// <summary>Dónde bajar de iCloud una foto de la fototeca (enlaces firmados de Apple, valen un rato).</summary>
public sealed record CloudRes(
    string Name, long Size, string Url,
    string? LiveName, long LiveSize, string? LiveUrl,
    string? EditName, long EditSize, string? EditUrl,
    string? MedUrl)
{
    public DateTime At { get; } = DateTime.UtcNow;
}

/// <summary>
/// Lo que solo está en iCloud se baja igual que lo del iPhone: el host (la ventana) pregunta a iCloud con la
/// sesión que el usuario abrió en la app y aquí se descarga el original por su enlace, en la misma carpeta y orden.
/// </summary>
public sealed partial class DeviceService
{
    /// <summary>
    /// Lo pone la ventana: dados identificadores de iCloud (ZCLOUDASSETGUID), devuelve sus enlaces de descarga,
    /// o null si no hay sesión de iCloud. Se llama desde el hilo del iPhone y puede tardar (espera la respuesta).
    /// </summary>
    public Func<List<string>, Dictionary<string, CloudRes>?>? ResolveCloud { get; set; }

    readonly Dictionary<string, CloudRes> cloudRes = new();
    static readonly HttpClient cloudHttp = MakeCloudHttp();

    static HttpClient MakeCloudHttp()
    {
        var h = new HttpClient(new SocketsHttpHandler { AutomaticDecompression = System.Net.DecompressionMethods.None }) { Timeout = Timeout.InfiniteTimeSpan };
        h.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("TurboGallery", "1"));
        return h;
    }

    /// <summary>Enlaces de una foto de iCloud; de paso pide los de las siguientes de la descarga (de 100 en 100).</summary>
    CloudRes? CloudFor(MediaItem it, DownloadJob? j)
    {
        if (it.CloudGuid == null || ResolveCloud == null) return null;
        if (cloudRes.TryGetValue(it.CloudGuid, out var r) && DateTime.UtcNow - r.At < TimeSpan.FromMinutes(40)) return r;
        var want = new List<string> { it.CloudGuid };
        if (j != null)
            for (int k = j.Index + 1; k < j.Ids.Count && want.Count < 100; k++)
                if (items.TryGetValue(j.Ids[k], out var x) && x.Src == "ic" && x.CloudGuid != null && !want.Contains(x.CloudGuid)
                    && !(cloudRes.TryGetValue(x.CloudGuid, out var y) && DateTime.UtcNow - y.At < TimeSpan.FromMinutes(30)))
                    want.Add(x.CloudGuid);
        var got = ResolveCloud(want) ?? throw new CloudSessionException();
        foreach (var kv in got) cloudRes[kv.Key] = kv.Value;
        return got.TryGetValue(it.CloudGuid, out r) ? r : null;
    }

    sealed class CloudSessionException() : IOException("no hay sesión de iCloud abierta en la app");

    /// <summary>Baja un enlace de iCloud a «target» (vía .part, sin dejar nunca un archivo a medias).</summary>
    void CopyUrl(string url, long size, string target, DownloadJob j, string name)
    {
        var part = target + ".part";
        long start = j.DoneBytes;
        try
        {
            using (var resp = cloudHttp.Send(new HttpRequestMessage(HttpMethod.Get, url), HttpCompletionOption.ResponseHeadersRead))
            {
                if ((int)resp.StatusCode is 401 or 403 or 410) cloudRes.Clear();   // enlace caducado: se piden otros
                resp.EnsureSuccessStatusCode();
                using var src = resp.Content.ReadAsStream();
                using var dst = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
                var buf = new byte[1 << 20];
                int n;
                while ((n = src.Read(buf, 0, buf.Length)) > 0)
                {
                    if (j.Cancel || stopping) throw new OperationCanceledException();
                    dst.Write(buf, 0, n);
                    j.DoneBytes += n;
                    SendProgress(false, name);
                    while (commands.TryDequeue(out var c)) c();
                }
            }
            var got = new FileInfo(part).Length;
            if (size > 0 && got != size) throw new IOException($"descarga incompleta ({got} de {size} bytes)");
            File.Move(part, target, false);
        }
        catch
        {
            j.DoneBytes = start;
            TryDelete(part);
            throw;
        }
    }

    static string EditedName(string orig, string ext)
    {
        var b = Path.GetFileNameWithoutExtension(orig);
        if (b.StartsWith("IMG_", StringComparison.OrdinalIgnoreCase) && !b.StartsWith("IMG_E", StringComparison.OrdinalIgnoreCase)) b = "IMG_E" + b[4..];
        return b + ext;
    }

    /// <summary>Guarda una foto que solo está en iCloud, igual que SaveItem con las del iPhone.</summary>
    void SaveCloudItem(MediaItem it, DownloadJob j)
    {
        var o = j.Opt;
        if (RegFor(it).TryGetValue(it.Id, out var prev) && File.Exists(prev))
        {
            j.Skipped++; j.DoneBytes += it.Size;
            post(new { type = "dlItem", id = it.Id });
            return;
        }
        var res = CloudFor(it, j) ?? throw new IOException("no está en iCloud (¿biblioteca compartida o borrada?)");
        bool edited = res.EditUrl != null;
        string mainName = edited ? res.EditName! : res.Name, mainUrl = edited ? res.EditUrl! : res.Url;
        long mainSize = edited ? res.EditSize : res.Size;

        var dir = DestDir(o, it.Date);
        Directory.CreateDirectory(dir);
        string baseName = o.Naming == "date" ? it.Date.ToString("yyyy-MM-dd HH.mm.ss") : Path.GetFileNameWithoutExtension(mainName);
        string Ext(string n) => o.Naming == "date" ? Path.GetExtension(n).ToLowerInvariant() : Path.GetExtension(n);
        var target = Path.Combine(dir, baseName + Ext(mainName));
        long before = j.DoneBytes;

        if (File.Exists(target) && new FileInfo(target).Length == mainSize) j.Skipped++;
        else
        {
            if (File.Exists(target)) target = Unique(target);
            CopyUrl(mainUrl, mainSize, target, j, it.Name);
            j.Saved++;
        }
        SetTimes(target, it.Date);
        string final = target;
        j.LastFile = target;

        if (o.Live && res.LiveUrl != null)
        {
            var movTarget = Path.Combine(dir, Path.GetFileNameWithoutExtension(target) + Ext(res.LiveName ?? ".MOV"));
            if (!(File.Exists(movTarget) && new FileInfo(movTarget).Length == res.LiveSize))
            {
                if (File.Exists(movTarget)) movTarget = Unique(movTarget);
                CopyUrl(res.LiveUrl, res.LiveSize, movTarget, j, it.Name);
            }
            SetTimes(movTarget, it.Date);
        }

        if (o.Originals && edited)
        {
            var ogTarget = Path.Combine(dir, (o.Naming == "date" ? baseName + " (original)" : Path.GetFileNameWithoutExtension(res.Name)) + Ext(res.Name));
            if (!(File.Exists(ogTarget) && new FileInfo(ogTarget).Length == res.Size))
            {
                if (File.Exists(ogTarget)) ogTarget = Unique(ogTarget);
                CopyUrl(res.Url, res.Size, ogTarget, j, it.Name);
            }
            SetTimes(ogTarget, it.Date);
        }

        if (Path.GetExtension(target).ToUpperInvariant() is ".HEIC" or ".HEIF" && o.Heic != "keep")
        {
            var jpg = Path.ChangeExtension(target, o.Naming == "date" ? ".jpg" : ".JPG");
            if (File.Exists(jpg)) jpg = Unique(jpg);
            try
            {
                Imaging.ToJpeg(target, jpg, 93, 0);
                SetTimes(jpg, it.Date);
                if (o.Heic == "jpg") { File.Delete(target); final = jpg; }
                j.LastFile = jpg;
            }
            catch (Exception ex)
            {
                Store.Log($"convertir {it.Name}: {ex.Message}");
                j.Errors.Add($"{it.Name}: se guardó en HEIC (no se pudo convertir a JPG)");
            }
        }

        j.DoneBytes = Math.Max(j.DoneBytes, before + it.Size);
        if (Store.TestDest == null)
        {
            RegFor(it)[it.Id] = final;
            RegFor(it)[NameKey(it.Name, it.Size)] = final;
            MarkRegDirty(it);
        }
        it.Dl = true;
        post(new { type = "dlItem", id = it.Id });
    }

    /// <summary>Visor: si hay sesión de iCloud, la foto a buen tamaño (no la miniatura de 360×480 del iPhone).</summary>
    string? CloudPreview(MediaItem it, string dest)
    {
        if (ResolveCloud == null || it.Kind != "p") return null;
        try
        {
            var res = CloudFor(it, null);
            var url = res?.MedUrl ?? (res != null && res.Size < 30_000_000 ? res.EditUrl ?? res.Url : null);
            if (url == null) return null;
            using var resp = cloudHttp.Send(new HttpRequestMessage(HttpMethod.Get, url), HttpCompletionOption.ResponseHeadersRead);
            resp.EnsureSuccessStatusCode();
            using (var s = resp.Content.ReadAsStream())
            using (var f = File.Create(dest + ".part")) s.CopyTo(f);
            File.Move(dest + ".part", dest, true);
            return dest;
        }
        catch (Exception ex) { Store.Log("vista de iCloud: " + ex.Message); TryDelete(dest + ".part"); return null; }
    }
}
