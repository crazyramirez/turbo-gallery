using IPhoneFotos.Apple;

namespace IPhoneFotos;

/// <summary>
/// La fototeca completa del iPhone (también lo que solo está en iCloud), leída de Photos.sqlite por el canal
/// directo. Lo que no está en /DCIM entra en la lista con Src = "ic": se ve (miniatura de 360×480 del propio
/// iPhone) pero no se puede descargar por cable. Se guarda en caché para que la próxima vez salga al instante.
/// </summary>
public sealed partial class DeviceService
{
    const string LibFile = "library-ic.json", LibStampFile = "library-ic.stamp", LocalFile = "library-local.json", DeletedFile = "deleted.json";

    /// <summary>Lo que se sabe de las fotos de /DCIM por la fototeca: su id de iCloud y si están en la papelera.</summary>
    sealed class LocalInfo
    {
        public Dictionary<string, string> Guids { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Trashed { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }
    LocalInfo localInfo = new();
    /// <summary>Borradas desde la app (id de iCloud → hora): no se enseñan aunque el iPhone aún no se haya enterado.</summary>
    Dictionary<string, long> deletedGuids = new();

    string Key(MediaItem it) => it.Folder + "/" + it.Name;

    /// <summary>Id de iCloud de una foto de la lista (la del iPhone se busca por su archivo de /DCIM).</summary>
    string? GuidFor(MediaItem it)
    {
        if (it.CloudGuid != null) return it.CloudGuid;
        if (it.Src != null) return null;
        if (localInfo.Guids.TryGetValue(Key(it), out var g)) return g;
        if (it.OrigId != null && items.TryGetValue(it.OrigId, out var o) && localInfo.Guids.TryGetValue(Key(o), out g)) return g;
        return null;
    }

    /// <summary>No se enseña: está en «Eliminado recientemente» o se borró desde la app.</summary>
    bool Gone(MediaItem it)
    {
        if (it.Src == null && (localInfo.Trashed.Contains(Key(it))
            || (it.OrigId != null && items.TryGetValue(it.OrigId, out var o) && localInfo.Trashed.Contains(Key(o))))) return true;
        return deletedGuids.Count > 0 && GuidFor(it) is string g && deletedGuids.ContainsKey(g);
    }

    void SaveDeleted()
    {
        if (serial == "") return;
        try { Store.WriteAtomic(Path.Combine(Store.DeviceDir(serial), DeletedFile), System.Text.Json.JsonSerializer.Serialize(deletedGuids, Store.Json)); } catch { }
    }

    /// <summary>Para gestionar fotos en iCloud: id de la lista → id de iCloud (las que no tienen no salen).</summary>
    public Task<Dictionary<string, string>> CloudIdsAsync(List<string> ids)
    {
        var tcs = new TaskCompletionSource<Dictionary<string, string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        Do(() =>
        {
            var map = new Dictionary<string, string>();
            foreach (var id in ids) if (items.TryGetValue(id, out var it) && GuidFor(it) is string g) map[id] = g;
            tcs.TrySetResult(map);
        });
        return tcs.Task;
    }

    /// <summary>Borradas en iCloud: fuera de la lista ya (el iPhone tardará un poco en enterarse).</summary>
    public void MarkDeleted(IEnumerable<string> guids) => Do(() =>
    {
        var set = guids.ToHashSet();
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var g in set) deletedGuids[g] = now;
        var ids = items.Values.Where(i => GuidFor(i) is string g && set.Contains(g)).Select(i => i.Id).ToList();
        if (ids.Count > 0) post(new { type = "remove", ids });
        SaveDeleted();
    });

    /// <summary>Deshacer un borrado: vuelven a la lista.</summary>
    public void Undelete(IEnumerable<string> guids) => Do(() =>
    {
        var set = guids.ToHashSet();
        foreach (var g in set) deletedGuids.Remove(g);
        // Si el iPhone ya las había mandado a la papelera, se enseñan otra vez (la próxima lectura lo confirmará).
        foreach (var kv in localInfo.Guids.Where(kv => set.Contains(kv.Value)).ToList()) localInfo.Trashed.Remove(kv.Key);
        var back = items.Values.Where(i => !i.Companion && GuidFor(i) is string g && set.Contains(g) && !Gone(i)).ToList();
        if (back.Count > 0) SendItems(back);
        SaveDeleted();
        RefreshLibrary();
    });

    /// <summary>Favorita cambiada en iCloud: se refleja ya en la lista.</summary>
    public void SetFav(IEnumerable<string> guids, bool fav) => Do(() =>
    {
        var set = guids.ToHashSet();
        var list = items.Values.Where(i => !i.Companion && GuidFor(i) is string g && set.Contains(g)).ToList();
        foreach (var it in list) it.Fav = fav;
        if (list.Count > 0) SendItems(list);
    });
    string libStamp = "";
    long lastLibCheck;
    int libBusy;
    bool libLoaded;
    List<PhoneLibrary.Asset>? libAssets;

    /// <summary>Tras usar iCloud (borrar o cambiar fotos): vuelve a mirar la fototeca del iPhone en unos segundos.</summary>
    public void RefreshLibrary() => Do(() => { if (libLoaded) lastLibCheck = Environment.TickCount64 - 600000 + 20000; });

    void ResetLibrary() { libStamp = ""; lastLibCheck = 0; libLoaded = false; libAssets = null; localInfo = new(); deletedGuids = new(); }

    /// <summary>Al conectar: lo que se vio la última vez, para que salga ya.</summary>
    void LoadCachedLibrary(string dir)
    {
        foreach (var id in items.Values.Where(i => i.Src == "ic").Select(i => i.Id).ToList()) items.Remove(id);
        localInfo = Store.ReadJson<LocalInfo>(Path.Combine(dir, LocalFile)) ?? new();
        deletedGuids = Store.ReadJson<Dictionary<string, long>>(Path.Combine(dir, DeletedFile)) ?? new();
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
        bool cacheComplete = items.Values.Any(i => i.Src == "ic") && items.Values.All(i => i.Src != "ic" || i.CloudGuid != null)
            && File.Exists(Path.Combine(Store.DeviceDir(serial), LocalFile));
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
        // Fotos de /DCIM: su id de iCloud (para borrar o marcar favorita) y si están en la papelera.
        var info = new LocalInfo();
        var present = new HashSet<string>();
        foreach (var x in libAssets)
        {
            if (x.CloudGuid != null && !x.Trashed) present.Add(x.CloudGuid);
            if (x.Trashed) { info.Trashed.Add(x.Key); continue; }
            if (x.CloudGuid != null) info.Guids[x.Key] = x.CloudGuid;
        }
        var wasGone = items.Values.Where(i => i.Src == null && !i.Companion && Gone(i)).Select(i => i.Id).ToHashSet();
        localInfo = info;
        // Las borradas desde la app que el iPhone ya mandó a la papelera (o quitó) ya no hace falta recordarlas.
        foreach (var g in deletedGuids.Keys.Where(g => !present.Contains(g)).ToList()) deletedGuids.Remove(g);
        SaveDeleted();
        var nowGone = items.Values.Where(i => i.Src == null && !i.Companion && Gone(i)).Select(i => i.Id).ToList();
        if (nowGone.Count > 0) post(new { type = "remove", ids = nowGone });
        var back = items.Values.Where(i => i.Src == null && !i.Companion && wasGone.Contains(i.Id) && !Gone(i)).ToList();
        if (back.Count > 0) SendItems(back);
        foreach (var x in libAssets)
        {
            if (x.Trashed || local.Contains(x.Key)) continue;
            if (x.CloudGuid != null && deletedGuids.ContainsKey(x.CloudGuid)) continue;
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
            Store.WriteAtomic(Path.Combine(dir, LocalFile), System.Text.Json.JsonSerializer.Serialize(localInfo, Store.Json));
            Store.WriteAtomic(Path.Combine(dir, LibStampFile), libStamp);
        }
        catch (Exception ex) { Store.Log("fototeca: no se pudo guardar la caché: " + ex.Message); }
    }
}
