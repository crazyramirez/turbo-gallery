using System.Collections.Concurrent;

namespace IPhoneFotos;

/// <summary>
/// Segunda fuente: la carpeta «Fotos de iCloud» que crea iCloud para Windows.
/// Sus fotos entran en la misma lista que las del iPhone (id con prefijo «i», Src = "c").
/// Se leen como archivos normales: si están solo en la nube, Windows las baja al abrirlas.
/// </summary>
public sealed partial class DeviceService
{
    bool cloudOn = true;
    string cloudSetting = "";          // carpeta elegida a mano ("" = buscarla sola)
    string? cloudDir;                  // carpeta en uso
    string cloudState = "off";         // off | missing | scanning | ready
    FileSystemWatcher? cloudWatch;
    long cloudRescanAt;                // TickCount64 en que toca volver a leer (0 = no)
    int cloudScanSeq;
    Dictionary<string, string> cloudReg = new();
    bool cloudRegDirty;
    ShellThumbs? shellThumbs;

    static string CloudRegPath => Path.Combine(Store.DeviceDir("icloud"), "downloaded.json");

    /// <summary>Dónde suele dejar iCloud para Windows las fotos.</summary>
    public static string? FindCloudDir()
    {
        var pics = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] candidates =
        {
            Path.Combine(pics, "iCloud Photos", "Photos"),
            Path.Combine(pics, "iCloud Photos", "Downloads"),
            Path.Combine(pics, "iCloud Photos"),
            Path.Combine(pics, "Fotos de iCloud"),
            Path.Combine(home, "iCloud Photos", "Photos"),
            Path.Combine(home, "iCloudPhotos", "Photos"),
            Path.Combine(home, "iCloud Photos"),
            Path.Combine(home, "iCloudPhotos"),
        };
        return candidates.FirstOrDefault(Directory.Exists);
    }

    /// <summary>Activa o cambia la fuente iCloud (desde los ajustes).</summary>
    public void SetCloud(bool on, string? dir) => Do(() =>
    {
        cloudOn = on;
        cloudSetting = dir ?? "";
        ApplyCloud();
    });

    void ApplyCloud()
    {
        string? want = !cloudOn ? null
            : cloudSetting != "" ? (Directory.Exists(cloudSetting) ? cloudSetting : null)
            : FindCloudDir();
        if (want != cloudDir)
        {
            cloudWatch?.Dispose(); cloudWatch = null;
            RemoveCloudItems();
            cloudDir = want;
            if (cloudDir != null)
            {
                if (cloudReg.Count == 0) cloudReg = Store.ReadJson<Dictionary<string, string>>(CloudRegPath) ?? new();
                shellThumbs ??= NewShellThumbs();
                try
                {
                    cloudWatch = new FileSystemWatcher(cloudDir) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size };
                    FileSystemEventHandler h = (_, _) => Do(() => cloudRescanAt = Environment.TickCount64 + 3000);
                    cloudWatch.Created += h; cloudWatch.Deleted += h; cloudWatch.Changed += h;
                    cloudWatch.Renamed += (_, _) => Do(() => cloudRescanAt = Environment.TickCount64 + 3000);
                    cloudWatch.EnableRaisingEvents = true;
                }
                catch (Exception ex) { Store.Log("vigilar iCloud: " + ex.Message); }
                StartCloudScan();
            }
        }
        if (cloudDir == null) cloudState = cloudOn ? "missing" : "off";
        SendCloud();
    }

    ShellThumbs NewShellThumbs()
    {
        var s = new ShellThumbs();
        s.Finished += () => wake.Set();
        return s;
    }

    void RemoveCloudItems()
    {
        var ids = items.Values.Where(i => i.Src == "c").Select(i => i.Id).ToList();
        foreach (var id in ids) items.Remove(id);
        if (ids.Count > 0) post(new { type = "remove", ids });
    }

    void StartCloudScan()
    {
        var dir = cloudDir;
        if (dir == null) return;
        int seq = ++cloudScanSeq;
        cloudState = "scanning";
        SendCloud();
        Task.Run(() =>
        {
            var found = new List<MediaItem>();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System };
                foreach (var fi in new DirectoryInfo(dir).EnumerateFiles("*", opts))
                {
                    var it = MakeCloudItem(fi, dir);
                    if (it != null) found.Add(it);
                }
            }
            catch (Exception ex) { Store.Log("leer iCloud: " + ex.Message); }
            Store.Log($"iCloud leído: {found.Count} elementos en {sw.Elapsed.TotalSeconds:0.0}s ({dir})");
            Do(() => { if (seq == cloudScanSeq && cloudDir == dir) MergeCloud(found); });
        });
    }

    static MediaItem? MakeCloudItem(FileInfo f, string root)
    {
        string ext = f.Extension;
        bool photo = PhotoExt.Contains(ext), video = VideoExt.Contains(ext);
        if (!photo && !video) return null;
        // iCloud deja la fecha de la foto en el archivo; la más antigua de las dos es la de captura.
        var d = f.CreationTime < f.LastWriteTime ? f.CreationTime : f.LastWriteTime;
        if (d.Year < 2000) d = f.LastWriteTime;
        var rel = Path.GetRelativePath(root, f.FullName);
        return new MediaItem
        {
            Id = "i" + Store.Hash("icloud|" + rel.ToLowerInvariant()),
            Folder = "icloud", Name = f.Name, Size = f.Length,
            T = new DateTimeOffset(d).ToUnixTimeMilliseconds(),
            Kind = photo ? "p" : "v",
            Shot = ext.Equals(".PNG", StringComparison.OrdinalIgnoreCase),
            Edited = f.Name.StartsWith("IMG_E", StringComparison.OrdinalIgnoreCase),
            Src = "c", LocalPath = f.FullName,
        };
    }

    void MergeCloud(List<MediaItem> found)
    {
        // Live Photos: foto y vídeo con el mismo nombre en la misma carpeta.
        var photos = found.Where(i => i.Kind == "p")
            .GroupBy(i => Path.Combine(Path.GetDirectoryName(i.LocalPath!)!, Path.GetFileNameWithoutExtension(i.Name)), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        foreach (var mov in found.Where(i => i.Kind == "v"))
        {
            var key = Path.Combine(Path.GetDirectoryName(mov.LocalPath!)!, Path.GetFileNameWithoutExtension(mov.Name));
            if (photos.TryGetValue(key, out var p)) { mov.Companion = true; p.LiveId = mov.Id; p.LiveSize = mov.Size; }
        }
        var now = found.Select(i => i.Id).ToHashSet();
        var gone = items.Values.Where(i => i.Src == "c" && !now.Contains(i.Id)).Select(i => i.Id).ToList();
        foreach (var id in gone) items.Remove(id);
        foreach (var it in found) items[it.Id] = it;
        if (gone.Count > 0) post(new { type = "remove", ids = gone });
        SendItems(found);
        cloudState = "ready";
        SendCloud();
    }

    void CloudTick()
    {
        if (cloudRescanAt != 0 && Environment.TickCount64 >= cloudRescanAt) { cloudRescanAt = 0; StartCloudScan(); }
    }

    void SendCloud() => post(new
    {
        type = "cloud", state = cloudState, dir = cloudDir ?? (cloudSetting != "" ? cloudSetting : null),
        n = items.Values.Count(i => i.Src == "c" && !i.Companion),
    });

    /// <summary>Miniaturas de iCloud que pide la interfaz (van a sus propios hilos, no al del iPhone).</summary>
    void WantCloudThumbs(List<string> visible, List<string> ahead)
    {
        if (shellThumbs == null) return;
        List<(string, string)> Map(List<string> ids) => ids
            .Where(id => id.Length > 0 && id[0] == 'i' && !thumbsHq.Contains(id))
            .Select(id => items.TryGetValue(id, out var it) && it.LocalPath != null ? (id, it.LocalPath) : default)
            .Where(x => x.Item1 != null).Select(x => (x.Item1!, x.Item2!)).ToList();
        shellThumbs.Want(Map(visible), Map(ahead));
    }

    void CollectCloudThumbs()
    {
        if (shellThumbs == null) return;
        while (shellThumbs.Done.TryDequeue(out var r))
        {
            if (r.ok) { thumbsHq.Add(r.id); hqReady.Add(r.id); }
            else { thumbFailed.Add(r.id); thumbsFail.Add(r.id); }
        }
    }

    Dictionary<string, string> RegFor(MediaItem it) => it.Src == "c" ? cloudReg : registry;
    void MarkRegDirty(MediaItem it) { if (it.Src == "c") cloudRegDirty = true; else registryDirty = true; }

    void SaveCloudRegIfDirty()
    {
        if (!cloudRegDirty) return;
        cloudRegDirty = false;
        Store.WriteAtomic(CloudRegPath, System.Text.Json.JsonSerializer.Serialize(cloudReg, Store.Json));
    }

    bool HasSource(MediaItem it) => it.Src == "c" ? it.LocalPath != null : it.Src == "ic" ? it.CloudGuid != null && ResolveCloud != null : DevSrc(it);

    /// <summary>¿Se puede leer ahora del iPhone (por WPD o por el canal directo)?</summary>
    static bool DevSrc(MediaItem it) => it.File != null || it.AfcPath != null;

    /// <summary>Abre el original: del iPhone (WPD) o del disco (iCloud lo baja si hace falta).</summary>
    Stream OpenSource(MediaItem it) => it.Src == "c"
        ? new FileStream(it.LocalPath!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20)
        : it.AfcPath != null ? new AfcReadStream(afc ?? throw new IOException("iPhone desconectado"), it.AfcPath)
        : it.File!.OpenRead();
}
