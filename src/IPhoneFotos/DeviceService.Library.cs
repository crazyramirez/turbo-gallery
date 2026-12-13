using IPhoneFotos.Apple;

namespace IPhoneFotos;

/// <summary>
/// La fototeca completa del iPhone (también lo que solo está en iCloud), leída de Photos.sqlite por el canal
/// directo. Lo que no está en /DCIM entra en la lista con Src = "ic": se ve (miniatura de 360×480 del propio
/// iPhone) pero no se puede descargar por cable. Se guarda en caché para que la próxima vez salga al instante.
/// </summary>
public sealed partial class DeviceService
{
    const string LibFile = "library-ic.json", LibStampFile = "library-ic.stamp";
    string libStamp = "";
    long lastLibCheck;
    int libBusy;
    bool libLoaded;
    List<PhoneLibrary.Asset>? libAssets;

    void ResetLibrary() { libStamp = ""; lastLibCheck = 0; libLoaded = false; libAssets = null; }

    /// <summary>Al conectar: lo que se vio la última vez, para que salga ya.</summary>
    void LoadCachedLibrary(string dir)
    {
        foreach (var id in items.Values.Where(i => i.Src == "ic").Select(i => i.Id).ToList()) items.Remove(id);
        var cached = Store.ReadJson<List<MediaItem>>(Path.Combine(dir, LibFile));
        if (cached == null) return;
        foreach (var it in cached) items[it.Id] = it;
        try { libStamp = File.ReadAllText(Path.Combine(dir, LibStampFile)); } catch { }
    }

    void LibTick()
    {
        if (afcDev == null || scanning || Volatile.Read(ref libBusy) == 1) return;
        // Una vez al conectar y luego cada 10 minutos (solo se relee si la base de datos cambió).
        if (libLoaded && Environment.TickCount64 - lastLibCheck < 600000) return;
        if (!libLoaded && lastLibCheck != 0 && Environment.TickCount64 - lastLibCheck < 30000) return;   // falló hace poco
        lastLibCheck = Environment.TickCount64;
        var dev = afcDev;
        var known = libStamp;
        // Caché de una versión anterior (sin el identificador de iCloud): se relee.
        bool cacheComplete = items.Values.Any(i => i.Src == "ic") && items.Values.All(i => i.Src != "ic" || i.CloudGuid != null);
        bool needNames = !libLoaded;
        libBusy = 1;
        Task.Run(() =>
        {
            try
            {
                var (a, _, _, _) = OpenAfc(dev);
                if (a == null) return;
                using (a)
                {
                    var stamp = PhoneLibrary.Stamp(a);
                    if (stamp == known && libAssets == null && cacheComplete)
                    {
                        Do(() => libLoaded = true);   // la caché sigue valiendo
                        return;
                    }
                    var assets = PhoneLibrary.Read(a, () => OpenAfc(dev).afc, 9, false, Store.Log);
                    Do(() => ApplyLibrary(assets, stamp));
                    if (!needNames) return;
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    var orig = PhoneLibrary.ReadOriginals(a, () => OpenAfc(dev).afc, 9);
                    Store.Log($"fototeca: nombres originales {orig.Count} en {sw.ElapsedMilliseconds} ms");
                    Do(() => ApplyOriginals(orig));
                }
            }
            catch (Exception ex) { Store.Log("fototeca: " + ex.Message); }
            finally { Volatile.Write(ref libBusy, 0); wake.Set(); }
        });
    }

    Dictionary<long, (string? name, long size)>? libOrig;

    void ApplyLibrary(List<PhoneLibrary.Asset> assets, string stamp)
    {
        if (afc == null) return;
        libAssets = assets; libStamp = stamp; libLoaded = true;
        LibReconcile();
    }

    void ApplyOriginals(Dictionary<long, (string? name, long size)> orig)
    {
        if (afc == null) return;
        libOrig = orig;
        LibReconcile();
    }

    /// <summary>Rehace la parte «solo en iCloud» de la lista: lo que el iPhone tiene en /DCIM no se repite.</summary>
    void LibReconcile()
    {
        if (libAssets == null || afc == null || serial == "") return;
        var local = new HashSet<string>(items.Values.Where(i => i.Src == null).Select(i => i.Folder + "/" + i.Name), StringComparer.OrdinalIgnoreCase);
        var now = new Dictionary<string, MediaItem>();
        var changed = new List<MediaItem>();
        foreach (var x in libAssets)
        {
            if (local.Contains(x.Key)) continue;
            string id = Store.Hash($"{serial}|ic|{x.Uuid}");
            (string? name, long size) o = default;
            libOrig?.TryGetValue(x.Pk, out o);
            items.TryGetValue(id, out var it);
            bool isNew = it == null;
            it ??= new MediaItem { Id = id, Src = "ic" };
            string name = o.name ?? it.Name;
            if (string.IsNullOrEmpty(name)) name = x.File;
            long size = o.size > 0 ? o.size : it.Size;
            bool diff = isNew || it.CloudGuid != x.CloudGuid || it.Name != name || it.Size != size || it.T != x.T || it.Fav != x.Fav || it.ThumbPath != x.ThumbPath;
            it.Folder = "iCloud"; it.Name = name; it.Size = size; it.T = x.T;
            it.Kind = x.Video ? "v" : "p"; it.Shot = x.Shot; it.Fav = x.Fav;
            it.ThumbPath = x.ThumbPath; it.CloudKey = x.Key; it.CloudGuid = x.CloudGuid;
            if (it.O == 0) it.O = 1;   // la miniatura del iPhone ya viene derecha
            items[id] = it;
            now[id] = it;
            if (diff) changed.Add(it);
        }
        var gone = items.Values.Where(i => i.Src == "ic" && !now.ContainsKey(i.Id)).Select(i => i.Id).ToList();
        foreach (var id in gone) items.Remove(id);
        if (gone.Count > 0) post(new { type = "remove", ids = gone });
        // A la interfaz en tandas, para no mandar un mensaje enorme.
        for (int k = 0; k < changed.Count; k += 5000) SendItems(changed.GetRange(k, Math.Min(5000, changed.Count - k)));
        Store.Log($"fototeca: {now.Count} solo en iCloud ({changed.Count} nuevas o cambiadas, {gone.Count} quitadas)");
        try
        {
            var dir = Store.DeviceDir(serial);
            Store.WriteAtomic(Path.Combine(dir, LibFile), System.Text.Json.JsonSerializer.Serialize(now.Values.OrderByDescending(i => i.T).ToList(), Store.Json));
            Store.WriteAtomic(Path.Combine(dir, LibStampFile), libStamp);
        }
        catch (Exception ex) { Store.Log("fototeca: no se pudo guardar la caché: " + ex.Message); }
    }
}
