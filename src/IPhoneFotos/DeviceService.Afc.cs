using System.Diagnostics;
using IPhoneFotos.Apple;

namespace IPhoneFotos;

/// <summary>
/// Canal directo con el iPhone (servicio de Apple + AFC). Frente a la vía «cámara» de Windows:
/// la lista completa sale en segundos (el iPhone no tiene que prepararla), las miniaturas vienen
/// hechas y giradas (/PhotoData/Thumbnails) y se puede leer solo un trozo de cada archivo.
/// </summary>
public sealed partial class DeviceService
{
    Afc? afc;
    Usbmux.Device? afcDev;
    readonly List<string> afcFolders = new();
    List<string>? afcFiles;
    int afcFileIdx;
    string lastAfcError = "";
    long afcRetryAt;
    bool afcServiceUp;      // el servicio de Apple contesta (aunque aún no vea el iPhone)
    long wpdWaitUntil;      // hasta cuándo se espera al canal directo antes de usar la vía de Windows
    long lastUpgradeTry;

    bool Connected => dev != null || afc != null;
    string IndexName => afc != null ? "index-afc.json" : "index.json";

    static readonly string[] RenderNames = { "FullSizeRender.jpg", "FullSizeRender.heic", "FullSizeRender.jpeg" };

    // ================= conexión =================

    bool TryConnectAfc()
    {
        if (Environment.TickCount64 < afcRetryAt) return false;
        try
        {
            var devs = Usbmux.ListDevices();
            afcServiceUp = true;
            if (devs.Count == 0) return false;
            foreach (var d in devs)
            {
                var (a, sn, name, bat) = OpenAfc(d);
                if (a == null) continue;
                afc = a;
                afcDev = d;
                devId = d.Udid;
                serial = string.IsNullOrWhiteSpace(sn) ? Store.Hash(d.Udid) : sn!;
                devName = string.IsNullOrWhiteSpace(name) ? "iPhone" : name!;
                devModel = "iPhone";
                battery = bat;
                lastAfcError = "";
                Store.Log($"conectado (canal directo): {devName} bat={battery}");
                ResetFavorites();
                afcThumbs = new AfcThumbs(d);
                afcThumbs.Finished += () => wake.Set();
                OnConnectedAfc();
                return true;
            }
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException && UsbState() > 0)
        {
            // iPhone enchufado pero el servicio de Apple no está en marcha: arrancarlo.
            StartAppleService();
            afcRetryAt = Environment.TickCount64 + 4000;
        }
        catch (Exception ex)
        {
            // Sin servicio de Apple, iPhone sin «Confiar» en este PC…: se usa la vía de Windows.
            if (ex.Message != lastAfcError) { lastAfcError = ex.Message; Store.Log("canal directo: " + ex.Message); }
            try { afc?.Dispose(); } catch { }
            afc = null;
            afcRetryAt = Environment.TickCount64 + 4000;
        }
        return false;
    }

    long appleStartTry;

    /// <summary>
    /// Conectado por la vía de Windows (solo el carrete) pero el canal directo ya está disponible: se cambia a él,
    /// que trae la fototeca completa (también lo que está solo en iCloud). Pasa al volver a enchufar, cuando el
    /// servicio de Apple tarda un momento más que Windows en ver el iPhone. Solo con la vía de Windows parada
    /// (sin lecturas a medias).
    /// </summary>
    void TryUpgradeToAfc()
    {
        if (dev == null || afc != null || scanning || job != null || Environment.TickCount64 - lastUpgradeTry < 3000) return;
        lastUpgradeTry = Environment.TickCount64;
        try { if (Usbmux.ListDevices().Count == 0) return; } catch { return; }
        Store.Log("canal directo disponible: se deja la vía de Windows");
        Disconnected();
        afcRetryAt = 0;
        TryConnectAfc();
    }

    /// <summary>
    /// El servicio de Apple (usbmuxd) de iTunes / Dispositivos Apple de la Microsoft Store vive en su
    /// paquete: a veces no está en marcha (p. ej. tras un fallo de USB). Se lanza como lo hace Apple.
    /// </summary>
    void StartAppleService()
    {
        if (!OperatingSystem.IsWindows() || Environment.TickCount64 - appleStartTry < 60000) return;
        appleStartTry = Environment.TickCount64;
        const string script =
            "foreach ($n in 'AppleInc.iTunes','AppleInc.AppleDevices') { $p = Get-AppxPackage $n -EA SilentlyContinue | Select -First 1; " +
            "if ($p) { $exe = Join-Path $p.InstallLocation 'iTunesMobileDeviceLauncher.exe'; if (!(Test-Path $exe)) { $exe = Get-ChildItem $p.InstallLocation -Recurse -Filter 'AppleMobileDeviceProcess.exe' -EA SilentlyContinue | Select -First 1 -Expand FullName }; " +
            "if ($exe) { $app = ((Get-AppxPackageManifest $p).Package.Applications.Application | Select -First 1).Id; " +
            "Invoke-CommandInDesktopPackage -PackageFamilyName $p.PackageFamilyName -AppId $app -Command $exe; 'ok ' + $n; break } } }";
        try
        {
            var psi = new ProcessStartInfo("powershell.exe", $"-NoProfile -NonInteractive -WindowStyle Hidden -Command \"{script}\"")
            { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true };
            using var p = Process.Start(psi);
            var outp = p?.StandardOutput.ReadToEnd().Trim();
            p?.WaitForExit(15000);
            Store.Log("arrancar servicio de Apple: " + (string.IsNullOrEmpty(outp) ? "no encontrado" : outp));
        }
        catch (Exception ex) { Store.Log("arrancar servicio de Apple: " + ex.Message); }
    }

    internal static (Afc? afc, string? serial, string? name, int battery) OpenAfc(Usbmux.Device d)
    {
        using var ld = Lockdown.Open(d);
        if (ld == null) return (null, null, null, -1);
        var sn = ld.GetString("SerialNumber");
        var name = ld.GetString("DeviceName");
        int bat = -1;
        try { if (ld.GetValue("com.apple.mobile.battery", "BatteryCurrentCapacity") is long b) bat = (int)b; } catch { }
        var a = new Afc(ld.StartService("com.apple.afc"));
        try { a.ReadDir("/DCIM"); }
        catch { a.Dispose(); throw; }
        return (a, sn, name, bat);
    }

    bool AfcAlive()
    {
        try { return Usbmux.ListDevices().Any(d => d.Udid == devId); }
        catch { return false; }
    }

    /// <summary>¿El error es del túnel (cable, iPhone apagado) y no de un archivo concreto?</summary>
    bool AfcBroken(Exception ex) => afc != null && ex is IOException && ex is not AfcException;

    void AfcReopen()
    {
        if (afcDev == null) return;
        try { afc?.Dispose(); } catch { }
        try
        {
            var (a, _, _, _) = OpenAfc(afcDev);
            afc = a;
            Store.Log("canal directo reabierto");
        }
        catch (Exception ex) { Store.Log("reabrir canal directo: " + ex.Message); }
    }

    void OnConnectedAfc()
    {
        var dir = Store.DeviceDir(serial);
        info = Store.ReadJson<DeviceInfo>(Path.Combine(dir, "info.json")) ?? new DeviceInfo { FirstSeen = Now() };
        info.Name = devName; info.Model = devModel;
        Store.WriteAtomic(Path.Combine(dir, "info.json"), System.Text.Json.JsonSerializer.Serialize(info, Store.Json));
        registry = LoadRegistry(dir);
        DeviceDest?.Invoke(info.Dest);

        foreach (var id in items.Values.Where(i => i.Src == null).Select(i => i.Id).ToList()) items.Remove(id);
        thumbFailed.Clear();
        var cached = Store.ReadJson<List<MediaItem>>(Path.Combine(dir, IndexName)) ?? new();
        foreach (var it in cached) items[it.Id] = it;
        ResetLibrary();
        LoadCachedLibrary(dir);
        prevCount = 0;           // la lista del canal directo es siempre completa
        partialScan = false;
        SetState("scanning");
        SendAllItems();
        AfcStartScan();
    }

    void AfcStartScan()
    {
        afcFolders.Clear();
        afcFolders.AddRange(AfcListFolders());
        afcFiles = null;
        SetState("scanning");
        BeginScan();
        foldersTotal = afcFolders.Count;
        SendScan();
    }

    List<string> AfcListFolders() => afc!.ReadDir("/DCIM")
        .Where(f => !f.StartsWith('.'))
        .OrderByDescending(f => f, StringComparer.OrdinalIgnoreCase).ToList();

    bool AfcAddNewFolders()
    {
        try
        {
            var fresh = AfcListFolders().Where(f => !scannedFolders.Contains(f) && !afcFolders.Contains(f)).ToList();
            if (fresh.Count == 0) return false;
            afcFolders.AddRange(fresh);
            foldersTotal += fresh.Count;
            return true;
        }
        catch (Exception ex) { Store.Log("carpetas nuevas: " + ex.Message); return false; }
    }

    // ================= lectura =================

    string AfcId(string folder, string name) => Store.Hash($"{serial}|afc|{folder}/{name}");

    void AfcScanStep()
    {
        if (afcFiles == null)
        {
            if (afcFolders.Count == 0) { FinishScan(); return; }
            int pick = 0;
            var need = job?.Ids.Skip(job.Index).Select(id => items.TryGetValue(id, out var x) ? x : null)
                .FirstOrDefault(x => x != null && !DevSrc(x))?.Folder;
            if (need != null) { var i = afcFolders.IndexOf(need); if (i > 0) pick = i; }
            curFolder = afcFolders[pick];
            afcFolders.RemoveAt(pick);
            scannedFolders.Add(curFolder);
            try
            {
                afcFiles = afc!.ReadDir("/DCIM/" + curFolder).Where(n => !n.StartsWith('.'))
                    .OrderByDescending(n => n, StringComparer.OrdinalIgnoreCase).ToList();
            }
            catch (AfcException ex)
            {
                // Carpeta que el iPhone no deja leer (vacía o en uso): se salta.
                Store.Log($"carpeta {curFolder}: {ex.Message}");
                foldersDone++;
                SendScan();
                return;
            }
            afcFileIdx = 0;
            folderPhotosByBase.Clear();
            folderMovs.Clear();
        }

        var batch = new List<MediaItem>();
        var sw = Stopwatch.StartNew();
        bool ended = false;
        while (sw.ElapsedMilliseconds < 150)
        {
            if (afcFileIdx >= afcFiles.Count) { ended = true; break; }
            var name = afcFiles[afcFileIdx++];
            var it = AfcItem(curFolder, name);
            if (it == null) continue;
            scanCount++;
            Add(it, batch);
        }
        if (ended)
        {
            afcFiles = null;
            AfcEdits(curFolder, batch);
            batch.AddRange(FinishFolder());
            foldersDone++;
        }
        if (batch.Count > 0) SendItems(batch);
        SendScan();
    }

    void Add(MediaItem it, List<MediaItem> batch)
    {
        unseen.Remove(it.Id);
        items[it.Id] = it;
        bgDirty = true;
        if (it.Kind == "v") folderMovs.Add(it);
        else folderPhotosByBase[Path.GetFileNameWithoutExtension(it.Name)] = it;
        if (!it.Companion) batch.Add(it);
    }

    MediaItem? AfcItem(string folder, string name)
    {
        string ext = Path.GetExtension(name);
        bool photo = PhotoExt.Contains(ext), video = VideoExt.Contains(ext);
        if (!photo && !video) return null;
        var path = $"/DCIM/{folder}/{name}";
        var id = AfcId(folder, name);
        // Ya conocida (índice guardado): sin preguntar nada más al iPhone.
        if (items.TryGetValue(id, out var old) && old.Src == null && old.Size > 0) { old.AfcPath = path; return old; }
        var inf = afc!.Info(path);
        long size = long.Parse(inf.GetValueOrDefault("st_size", "0"));
        long t = FileTime(inf);
        return new MediaItem
        {
            Id = id, Folder = folder, Name = name, Size = size, T = t,
            Kind = photo ? "p" : "v",
            Shot = ext.Equals(".PNG", StringComparison.OrdinalIgnoreCase),
            AfcPath = path,
        };
    }

    /// <summary>Fecha del archivo en el iPhone (creación; se conserva al restaurar copias).</summary>
    static long FileTime(Dictionary<string, string> inf)
    {
        long ns = long.TryParse(inf.GetValueOrDefault("st_birthtime"), out var b) && b > 0 ? b
            : long.TryParse(inf.GetValueOrDefault("st_mtime"), out var m) ? m : 0;
        return ns > 0 ? ns / 1_000_000 : Now();
    }

    /// <summary>
    /// Fotos editadas en el iPhone: la versión editada está en /PhotoData/Mutations/…/FullSizeRender.
    /// Se presenta como IMG_E1234 junto a la original (que se oculta), igual que por la vía de Windows.
    /// </summary>
    void AfcEdits(string folder, List<MediaItem> batch)
    {
        List<string> muts;
        try { muts = afc!.ReadDir("/PhotoData/Mutations/DCIM/" + folder); }
        catch (AfcException) { return; }
        foreach (var m in muts)
        {
            if (!m.StartsWith("IMG_", StringComparison.OrdinalIgnoreCase) || !folderPhotosByBase.TryGetValue(m, out var orig) || orig.Edited) continue;
            var adj = $"/PhotoData/Mutations/DCIM/{folder}/{m}/Adjustments/";
            string eBase = "IMG_E" + m[4..];
            MediaItem? ed = null;
            foreach (var rn in RenderNames)
            {
                var id = AfcId(folder, "E/" + m + Path.GetExtension(rn));
                if (items.TryGetValue(id, out var old) && old.Size > 0) { old.AfcPath = adj + rn; old.T = orig.T; ed = old; break; }
            }
            if (ed == null)
            {
                try
                {
                    var rn = afc!.ReadDir(adj).FirstOrDefault(f => RenderNames.Contains(f, StringComparer.OrdinalIgnoreCase));
                    if (rn == null) continue;
                    var inf = afc.Info(adj + rn);
                    var e = Path.GetExtension(rn).ToUpperInvariant();
                    ed = new MediaItem
                    {
                        Id = AfcId(folder, "E/" + m + Path.GetExtension(rn).ToLowerInvariant()), Folder = folder, Name = eBase + e,
                        Size = long.Parse(inf.GetValueOrDefault("st_size", "0")), T = orig.T, Kind = "p", Edited = true,
                        AfcPath = adj + rn,
                    };
                }
                catch (AfcException) { continue; }
            }
            Add(ed, batch);
        }
    }

    /// <summary>Con el iPhone conectado, cada pocos segundos: ¿fotos nuevas (o borradas) en las últimas carpetas?</summary>
    void AfcRefresh()
    {
        lastFolderCheck = Environment.TickCount64;
        try
        {
            var folders = AfcListFolders();
            var recheck = folders.Take(2).Concat(folders.Where(f => !scannedFolders.Contains(f))).Distinct().ToList();
            static bool IsMedia(string n) => PhotoExt.Contains(Path.GetExtension(n)) || VideoExt.Contains(Path.GetExtension(n));
            bool changed = false;
            foreach (var f in recheck)
            {
                HashSet<string> names;
                try { names = afc!.ReadDir("/DCIM/" + f).Where(n => !n.StartsWith('.') && IsMedia(n)).ToHashSet(StringComparer.OrdinalIgnoreCase); }
                catch (AfcException) { continue; }   // carpeta que el iPhone no deja leer
                var known = items.Values.Where(i => i.Src == null && i.Folder == f && !i.Edited).Select(i => i.Name);
                if (!names.SetEquals(known)) { changed = true; break; }
            }
            if (!changed) return;
            Store.Log("cambios en el iPhone: se vuelve a leer");
            // Relectura rápida: lo ya conocido sale del índice, solo se pregunta por lo nuevo.
            afcFolders.Clear();
            afcFolders.AddRange(recheck);
            afcFiles = null;
            unseen = items.Values.Where(i => i.Src == null && recheck.Contains(i.Folder)).Select(i => i.Id).ToHashSet();
            scanning = true;
            foldersTotal = afcFolders.Count; foldersDone = 0; scanCount = 0;
            scanClock.Restart();
            SetState("scanning");
            SendScan();
        }
        catch (Exception ex) when (ex is not IOException || ex is AfcException) { Store.Log("comprobar cambios: " + ex.Message); }
    }

    // ================= miniaturas =================

    AfcThumbs? afcThumbs;

    AfcThumbs.Job? ThumbJob(string id)
    {
        if (!items.TryGetValue(id, out var it) || it.Companion || thumbsOnDisk.Contains(id) || thumbFailed.Contains(id)) return null;
        if (it.Src == "ic") return it.ThumbPath == null ? null : new AfcThumbs.Job(id, "", it.Name, "", false, 0, it.Ext, it.ThumbPath);
        if (it.AfcPath == null) return null;
        string dcimName = it.Edited && it.OrigId != null && items.TryGetValue(it.OrigId, out var og) ? og.Name : it.Name;
        return new AfcThumbs.Job(id, it.Folder, dcimName, it.AfcPath, it.Kind == "p", it.Size, it.Ext);
    }

    /// <summary>Lo que pide la pantalla, tal cual llega (ya ordenado: centro primero, luego hacia donde se va).</summary>
    void AfcWant()
    {
        if (afcThumbs == null) return;
        afcThumbs.Want(wantVisible.Select(ThumbJob).OfType<AfcThumbs.Job>().ToList(),
            wantAhead.Select(ThumbJob).OfType<AfcThumbs.Job>().ToList());
    }

    /// <summary>Sin nada pendiente en pantalla: el resto, de lo más reciente a lo más antiguo.</summary>
    void AfcBackground()
    {
        if (afcThumbs == null || !bgDirty || scanning || !afcThumbs.Idle) return;
        bgDirty = false;
        var bg = items.Values.Where(i => i.AfcPath != null && !i.Companion && !thumbsOnDisk.Contains(i.Id) && !thumbFailed.Contains(i.Id))
            .OrderByDescending(i => i.T).Select(i => ThumbJob(i.Id)).OfType<AfcThumbs.Job>().ToList();
        if (bg.Count > 0) afcThumbs.Want(new(), new(), bg);
    }

    void CollectAfcThumbs()
    {
        if (afcThumbs == null) return;
        while (afcThumbs.Done.TryDequeue(out var r))
        {
            if (r.ok)
            {
                thumbsOnDisk.Add(r.id); thumbsReady.Add(r.id);
                thumbsHq.Add(r.id); hqReady.Add(r.id);
                // Ya sale derecha: sirve de pista para las vecinas que aún no tienen miniatura.
                if (items.TryGetValue(r.id, out var it) && it.O == 0) { it.O = 1; indexDirty = true; }
            }
            else { thumbFailed.Add(r.id); thumbsFail.Add(r.id); }
        }
    }
}

/// <summary>Lectura secuencial de un archivo del iPhone por AFC.</summary>
sealed class AfcReadStream : Stream
{
    readonly Afc afc;
    readonly ulong handle;
    bool closed;

    public AfcReadStream(Afc afc, string path) { this.afc = afc; handle = afc.Open(path); }

    public override int Read(byte[] buffer, int offset, int count) => count == 0 ? 0 : afc.Read(handle, buffer, offset, count);
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (!closed) { closed = true; try { afc.Close(handle); } catch { } }
        base.Dispose(disposing);
    }
}
