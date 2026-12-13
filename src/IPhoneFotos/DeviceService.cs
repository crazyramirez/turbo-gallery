using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using MediaDevices;

namespace IPhoneFotos;

/// <summary>
/// Todo el acceso al iPhone (WPD) ocurre en un único hilo MTA propio: el dispositivo atiende
/// una operación a la vez, así que el hilo reparte el turno por prioridad:
/// vista previa &gt; descarga &gt; miniaturas visibles &gt; lectura del carrete &gt; miniaturas en segundo plano.
/// </summary>
public sealed partial class DeviceService : IDisposable
{
    static readonly HashSet<string> PhotoExt = new(StringComparer.OrdinalIgnoreCase)
        { ".HEIC", ".HEIF", ".JPG", ".JPEG", ".PNG", ".DNG", ".GIF", ".TIF", ".TIFF", ".WEBP" };
    static readonly HashSet<string> VideoExt = new(StringComparer.OrdinalIgnoreCase)
        { ".MOV", ".MP4", ".M4V", ".3GP", ".AVI" };
    static readonly string[] Months =
        { "Enero", "Febrero", "Marzo", "Abril", "Mayo", "Junio", "Julio", "Agosto", "Septiembre", "Octubre", "Noviembre", "Diciembre" };

    readonly Action<object> post;
    readonly Thread thread;
    readonly AutoResetEvent wake = new(false);
    readonly ConcurrentQueue<Action> commands = new();
    volatile bool stopping;

    /// <summary>Se dispara (en el hilo del dispositivo) cuando se conecta un iPhone que no estaba.</summary>
    public event Action<string>? DeviceArrived;

    /// <summary>Al conectar un iPhone: su última carpeta de guardado (null si aún no tiene).</summary>
    public event Action<string?>? DeviceDest;

    /// <summary>Recordar la carpeta de guardado para el iPhone conectado.</summary>
    public void RememberDest(string dest) => Do(() =>
    {
        if (!Connected || serial == "" || info.Dest == dest) return;
        info.Dest = dest;
        SaveInfo();
    });

    void SaveInfo() => Store.WriteAtomic(Path.Combine(Store.DeviceDir(serial), "info.json"), System.Text.Json.JsonSerializer.Serialize(info, Store.Json));

    /// <summary>
    /// Registro de lo ya descargado de este iPhone. Además del id, se apunta «nombre|tamaño»:
    /// así se reconocen también las fotos bajadas con otra vía de lectura (otro id) o movidas de carpeta.
    /// </summary>
    static Dictionary<string, string> LoadRegistry(string dir)
    {
        var reg = Store.ReadJson<Dictionary<string, string>>(Path.Combine(dir, "downloaded.json")) ?? new();
        foreach (var (k, p) in reg.ToList())
        {
            if (k.StartsWith("n:")) continue;
            try
            {
                var fi = new FileInfo(p);
                if (fi.Exists) reg.TryAdd(NameKey(fi.Name, fi.Length), p);
            }
            catch { }
        }
        return reg;
    }

    static string NameKey(string name, long size) => $"n:{name.ToUpperInvariant()}|{size}";

    bool IsDownloaded(MediaItem it)
    {
        var reg = RegFor(it);
        return reg.ContainsKey(it.Id) || reg.ContainsKey(NameKey(it.Name, it.Size));
    }

    // ---- estado del hilo del dispositivo ----
    MediaDevice? dev;
    string devId = "", serial = "", devName = "", devModel = "";
    int battery = -1;
    string state = "";
    DeviceInfo info = new();
    readonly Dictionary<string, MediaItem> items = new();
    Dictionary<string, string> registry = new();          // id -> ruta descargada
    readonly HashSet<string> thumbsOnDisk;
    readonly HashSet<string> thumbFailed = new();

    // lectura del carrete
    List<MediaDirectoryInfo> folderQueue = new();
    readonly HashSet<string> scannedFolders = new(StringComparer.OrdinalIgnoreCase);
    long lastFolderCheck;
    IEnumerator<MediaFileInfo>? curEnum;
    string curFolder = "";
    readonly Dictionary<string, MediaItem> folderPhotosByBase = new(StringComparer.OrdinalIgnoreCase);
    readonly List<MediaItem> folderMovs = new();
    HashSet<string> unseen = new();
    bool scanning;
    int foldersTotal, foldersDone, scanCount;
    readonly Stopwatch scanClock = new();

    // miniaturas
    List<string> wantVisible = new(), wantAhead = new(), wantHq = new(), wantHqAhead = new();
    readonly ConcurrentQueue<string> hqDecoded = new();
    readonly Dictionary<string, int> orientReady = new();
    bool indexDirty;
    long lastIndexSave;
    readonly SemaphoreSlim decodeSlots = new(Math.Max(2, Environment.ProcessorCount - 2));
    int decoding;
    readonly HashSet<string> thumbsHq, hqFailed = new();
    readonly List<string> hqReady = new();
    Queue<string> bgQueue = new();
    bool bgDirty = true;
    readonly List<string> thumbsReady = new(), thumbsFail = new();
    long lastThumbFlush;

    // descarga y vista previa
    DownloadJob? job;
    long lastProgress;
    readonly Queue<(long t, long bytes)> speedSamples = new();
    string? previewReq;
    int previewSeq, previewSeqDone;
    bool registryDirty;
    long lastAliveCheck, lastConnectTry;

    public DeviceService(Action<object> post)
    {
        this.post = post;
        var names = Directory.EnumerateFiles(Store.Thumbs, "*.jpg").Select(Path.GetFileNameWithoutExtension).ToList();
        thumbsOnDisk = new HashSet<string>(names.Where(n => !n!.EndsWith("_hq"))!);
        thumbsHq = new HashSet<string>(names.Where(n => n!.EndsWith("_hq")).Select(n => n![..^3]));
        thread = new Thread(Run) { IsBackground = true, Name = "iPhone" };
        thread.SetApartmentState(ApartmentState.MTA);
    }

    public void Start() => thread.Start();

    // ================= API pública (cualquier hilo) =================

    public void Do(Action a) { commands.Enqueue(a); wake.Set(); }

    public void Hello() => Do(() =>
    {
        SendStatus();
        if ((Connected && state is "scanning" or "ready") || items.Count > 0) SendAllItems();
        SendCloud();
    });

    public void SetWanted(List<string> visible, List<string> ahead, List<string> hq, List<string> hqAhead) =>
        Do(() =>
        {
            wantVisible = visible; wantAhead = ahead; wantHq = hq; wantHqAhead = hqAhead;
            AfcWant();
            WantCloudThumbs(visible.Concat(hq).Distinct().ToList(), ahead.Concat(hqAhead).Distinct().ToList());
        });

    public void Rescan() => Do(() =>
    {
        if (Connected && state is "ready" or "scanning") StartScan();
        if (cloudDir != null) StartCloudScan(); else ApplyCloud();
    });

    public void StartDownload(List<string> ids, DownloadOptions opt) => Do(() =>
    {
        if (job != null) return;
        // Lo que solo está en iCloud baja si la ventana sabe pedirlo a iCloud (sesión abierta en la app).
        var list = ids.Where(id => items.TryGetValue(id, out var x) && (x.Src != "ic" || ResolveCloud != null)).ToList();
        long total = 0;
        foreach (var id in list)
        {
            var it = items[id];
            total += it.Size;
            if (opt.Live && it.LiveId != null) total += it.LiveSize;
            if (opt.Originals && it.OrigId != null) total += it.OrigSize;
        }
        try
        {
            Directory.CreateDirectory(opt.Dest);
            var free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(opt.Dest))!).AvailableFreeSpace;
            if (free < total + 50_000_000)
            {
                post(new { type = "dl", phase = "error", msg = $"No hay espacio suficiente en el disco de destino: necesitas {Fmt(total)} y quedan {Fmt(free)}." });
                return;
            }
        }
        catch (Exception ex)
        {
            post(new { type = "dl", phase = "error", msg = "No se puede usar la carpeta de destino: " + ex.Message });
            return;
        }
        job = new DownloadJob { Ids = list, Opt = opt, Total = total };
        if (Connected && serial != "" && info.Dest != opt.Dest && Store.TestDest == null) { info.Dest = opt.Dest; SaveInfo(); }
        speedSamples.Clear();
        Store.Log($"descarga: {list.Count} elementos, {Fmt(total)} -> {opt.Dest}");
        SendProgress(true);
    });

    /// <summary>¿Hay una descarga en marcha? (no se actualiza la app en mitad de una).</summary>
    public bool Busy => job != null;

    public void CancelDownload() { var j = job; if (j != null) j.Cancel = true; wake.Set(); }

    public void RequestPreview(string? id) => Do(() => { previewReq = id; previewSeq++; });

    public void Dispose()
    {
        stopping = true;
        CancelDownload();
        wake.Set();
        thread.Join(3000);
        shellThumbs?.Dispose();
        cloudWatch?.Dispose();
        afcThumbs?.Dispose();
    }

    // ================= bucle =================

    void Run()
    {
        while (!stopping)
        {
            try
            {
                while (commands.TryDequeue(out var cmd)) cmd();
                // Sin iPhone se sigue trabajando con Fotos de iCloud; se busca el iPhone cada 1,5 s.
                if (!Connected && Environment.TickCount64 - lastConnectTry > 1500)
                {
                    lastConnectTry = Environment.TickCount64;
                    TryConnect();
                }
                CloudTick();
                if (Step()) { FlushThumbs(false); continue; }
                FlushThumbs(true);
                SaveRegistryIfDirty();
                wake.WaitOne(Connected ? 800 : 400);
                if (Connected && Environment.TickCount64 - lastAliveCheck > 2000) { lastAliveCheck = Environment.TickCount64; if (!Alive()) Disconnected(); }
                if (Connected) TryUpgradeToAfc();
                if (Connected && !scanning && job == null && Environment.TickCount64 - lastFolderCheck > (afc != null ? 10000 : 20000)) CheckNewFolders();
            }
            catch (Exception ex)
            {
                Store.Log("bucle: " + ex);
                if (Connected && (!Alive() || AfcBroken(ex))) Disconnected();
                else Thread.Sleep(300);
            }
        }
        try { if (indexDirty && serial != "") SaveIndex(); SaveRegistryIfDirty(); dev?.Dispose(); afc?.Dispose(); } catch { }
    }

    bool Step()
    {
        if (PreviewStep()) return true;
        if (afc != null)
        {
            // Canal directo: las miniaturas van en paralelo en sus propios hilos (AfcThumbs).
            if (job != null) { DownloadStep(); return true; }
            if (scanning) { ScanStep(); return true; }
            AfcBackground();
            FavTick();
            LibTick();
            return false;
        }
        if (job != null) { DownloadStep(); ThumbStep(wantVisible, 2); return true; }
        if (ThumbStep(wantVisible, 8)) return true;
        if (scanning) { ScanStep(); return true; }
        if (HqStep(wantHq)) return true;
        if (ThumbStep(wantAhead, 8)) return true;
        if (HqStep(wantHqAhead)) return true;
        return BackgroundThumbStep();
    }

    // ================= conexión =================

    static bool IsApple(MediaDevice d)
    {
        string s = $"{d.Manufacturer} {d.Description} {d.FriendlyName}";
        return s.Contains("Apple", StringComparison.OrdinalIgnoreCase)
            || s.Contains("iPhone", StringComparison.OrdinalIgnoreCase)
            || s.Contains("iPad", StringComparison.OrdinalIgnoreCase);
    }

    bool TryConnect()
    {
        // Primero el canal directo de Apple: lista completa al momento. Si no hay, la vía de Windows (WPD).
        if (TryConnectAfc()) { wpdWaitUntil = 0; return true; }
        // El servicio de Apple funciona pero aún no ve el iPhone (recién enchufado): se le dan unos segundos antes
        // de usar la vía de Windows, que solo ve el carrete.
        if (afcServiceUp && UsbState() > 0)
        {
            if (wpdWaitUntil == 0) wpdWaitUntil = Environment.TickCount64 + 8000;
            if (Environment.TickCount64 < wpdWaitUntil) return false;
        }
        MediaDevice? d = null;
        try
        {
            d = MediaDeviceManager.Instance.GetDevices().FirstOrDefault(IsApple);
            if (d == null)
            {
                // Enchufado por USB pero sin dar acceso a las fotos: bloqueado o falta «Permitir/Confiar».
                var usb = UsbState();
                SetState(usb == 2 ? "driver" : usb == 1 ? "locked" : "none");
                return false;
            }
            d.Connect();
            var dcim = FindDcim(d);
            devName = Try(() => d.FriendlyName) ?? "iPhone";
            if (dcim == null)
            {
                // Bloqueado o sin «Confiar»: el iPhone aparece pero sin carrete.
                devModel = Try(() => d.Model) ?? "";
                SetState("locked");
                d.Disconnect(); d.Dispose();
                return false;
            }
            dev = d;
            devId = d.DeviceId;
            devModel = Try(() => d.Model) ?? "iPhone";
            serial = Try(() => d.SerialNumber) ?? "";
            if (string.IsNullOrWhiteSpace(serial)) serial = Store.Hash(devId);
            battery = Try(() => d.PowerLevel) is uint p ? (int)p : -1;
            Store.Log($"conectado: {devName} ({devModel}) bat={battery}");
            OnConnected(dcim);
            return true;
        }
        catch (Exception ex)
        {
            if (ex.Message != lastConnectError) { lastConnectError = ex.Message; Store.Log("conectar: " + ex.Message); }
            try { d?.Dispose(); } catch { }
            dev = null;
            SetState("none");
            return false;
        }
    }

    string lastConnectError = "";
    long lastUsbCheck;
    bool lastUsbProblem;
    int lastUsbState;

    /// <summary>
    /// ¿Hay un iPhone enchufado (USB de Apple) cuyo driver Windows no consigue arrancar?
    /// Pasa a veces al conectarlo bloqueado: código 10 en «Apple Mobile Device USB Composite Device».
    /// </summary>
    /// <returns>0 = no hay iPhone por USB, 1 = enchufado y sano, 2 = enchufado con el driver en error.</returns>
    int UsbState()
    {
        if (Environment.TickCount64 - lastUsbCheck < 3000) return lastUsbState;
        lastUsbCheck = Environment.TickCount64;
#if MAC
        // En el Mac no hay WPD: si usbmuxd ve el iPhone pero no deja abrirlo, está bloqueado o sin «Confiar».
        try { return lastUsbState = IPhoneFotos.Apple.Usbmux.ListDevices().Count > 0 ? 1 : 0; } catch { return lastUsbState = 0; }
#else
        bool problem = false, present = false;
        try
        {
            using var q = new System.Management.ManagementObjectSearcher(
                "SELECT DeviceID, ConfigManagerErrorCode FROM Win32_PnPEntity WHERE DeviceID LIKE 'USB\\\\VID_05AC%'");
            foreach (var o in q.Get())
            {
                present = true;
                var code = Convert.ToInt32(o["ConfigManagerErrorCode"] ?? 0);
                if (code != 0) { problem = true; if (!lastUsbProblem) Store.Log($"USB Apple con problema {code}: {o["DeviceID"]}"); }
            }
        }
        catch (Exception ex) { Store.Log("wmi: " + ex.Message); }
        lastUsbProblem = problem;
        return lastUsbState = problem ? 2 : present ? 1 : 0;
#endif
    }

    static MediaDirectoryInfo? FindDcim(MediaDevice d)
    {
        // Según la versión de iOS/Windows, las carpetas del carrete (100APPLE, 202604_a…) cuelgan de
        // «Internal Storage\DCIM» o directamente de «Internal Storage». Bloqueado: sale vacío.
        MediaDirectoryInfo? flat = null;
        foreach (var storage in d.GetRootDirectory().EnumerateDirectories())
        {
            if (storage.Name.Equals("DCIM", StringComparison.OrdinalIgnoreCase)) return storage;
            var subs = storage.EnumerateDirectories().ToList();
            var dc = subs.FirstOrDefault(x => x.Name.Equals("DCIM", StringComparison.OrdinalIgnoreCase));
            if (dc != null) return dc;
            if (flat == null && subs.Count > 0) flat = storage;
        }
        return flat;
    }

    bool Alive()
    {
        if (afc != null) return AfcAlive();
        if (dev == null) return false;
        try { return MediaDeviceManager.Instance.GetDevices().Any(d => d.DeviceId == devId); }
        catch { return false; }
    }

    void Disconnected()
    {
        Store.Log("desconectado");
        wpdWaitUntil = 0;
        if (job != null && job.Ids.Skip(job.Index).Any(id => items.TryGetValue(id, out var x) && x.Src == null))
        {
            var j = job; job = null;
            post(new { type = "dl", phase = "error", msg = "Se ha desconectado el iPhone. Vuelve a conectarlo y pulsa Descargar: seguirá donde lo dejó.", saved = j.Saved, failed = j.FailedIds.Count });
        }
        try { dev?.Dispose(); } catch { }
        dev = null;
        try { afc?.Dispose(); } catch { }
        afc = null;
        afcThumbs?.Dispose();
        afcThumbs = null;
        ResetFavorites();
        ResetLibrary();
        if (indexDirty && serial != "" && items.Count > 0) { indexDirty = false; try { SaveIndex(); } catch { } }
        scanning = false; curEnum = null; folderQueue.Clear();
        foreach (var it in items.Values) { it.File = null; it.AfcPath = null; }
        foreach (var id in items.Values.Where(i => i.Src is null or "ic").Select(i => i.Id).ToList()) items.Remove(id);
        SaveRegistryIfDirty();
        SetState("none");
    }

    void OnConnected(MediaDirectoryInfo dcim)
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
        prevCount = cached.Count(i => !i.Companion);
        partialScan = false;

        folderQueue = dcim.EnumerateDirectories().OrderByDescending(f => f.Name, StringComparer.OrdinalIgnoreCase).ToList();
        SetState("scanning");
        SendAllItems();
        BeginScan();
    }

    void StartScan()
    {
        if (afc != null) { AfcStartScan(); return; }
        if (dev == null) return;
        var dcim = FindDcim(dev);
        if (dcim == null) return;
        folderQueue = dcim.EnumerateDirectories().OrderByDescending(f => f.Name, StringComparer.OrdinalIgnoreCase).ToList();
        curEnum = null;
        SetState("scanning");
        BeginScan();
    }

    void BeginScan()
    {
        scannedFolders.Clear();
        lastFolderCheck = Environment.TickCount64;
        unseen = items.Values.Where(i => i.Src == null).Select(i => i.Id).ToHashSet();
        scanning = true;
        foldersTotal = folderQueue.Count; foldersDone = 0; scanCount = 0;
        scanClock.Restart();
        SendScan();
    }

    // ================= lectura del carrete =================

    void ScanStep()
    {
        if (afc != null) { AfcScanStep(); return; }
        if (curEnum == null)
        {
            if (folderQueue.Count == 0 && !AddNewFolders()) { FinishScan(); return; }
            // Si una descarga espera elementos de otra carpeta, esa va primero.
            int pick = 0;
            var need = job?.Ids.Skip(job.Index).Select(id => items.TryGetValue(id, out var x) ? x : null)
                .FirstOrDefault(x => x != null && !DevSrc(x))?.Folder;
            if (need != null) { var i = folderQueue.FindIndex(f => f.Name == need); if (i > 0) pick = i; }
            var folder = folderQueue[pick];
            folderQueue.RemoveAt(pick);
            scannedFolders.Add(folder.Name);
            curFolder = folder.Name;
            curEnum = folder.EnumerateFiles().GetEnumerator();
            folderPhotosByBase.Clear();
            folderMovs.Clear();
        }

        var batch = new List<MediaItem>();
        var sw = Stopwatch.StartNew();
        bool ended = false;
        while (sw.ElapsedMilliseconds < 150)
        {
            if (!curEnum.MoveNext()) { ended = true; break; }
            var it = MakeItem(curEnum.Current, curFolder);
            if (it == null) continue;
            scanCount++;
            unseen.Remove(it.Id);
            if (items.TryGetValue(it.Id, out var old)) { it.LiveId = old.LiveId; it.LiveSize = old.LiveSize; it.Companion = old.Companion; it.O = old.O; it.OrigId = old.OrigId; it.OrigSize = old.OrigSize; }
            items[it.Id] = it;
            bgDirty = true;
            if (it.Kind == "v")
            {
                folderMovs.Add(it);
                // Ya sabemos (por la caché) que es parte de una Live Photo: no se muestra.
                if (!it.Companion) batch.Add(it);
            }
            else
            {
                folderPhotosByBase[Path.GetFileNameWithoutExtension(it.Name)] = it;
                if (!it.Companion) batch.Add(it);   // original de una foto editada: oculto
            }
        }
        if (ended) { curEnum.Dispose(); curEnum = null; batch.AddRange(FinishFolder()); foldersDone++; }
        if (batch.Count > 0) SendItems(batch);
        SendScan();
    }

    /// <summary>Empareja Live Photos (IMG_1234.HEIC + IMG_1234.MOV) y quita lo que ya no está.</summary>
    List<MediaItem> FinishFolder()
    {
        var changed = new List<MediaItem>();
        var hide = new List<string>();
        foreach (var mov in folderMovs)
        {
            if (folderPhotosByBase.TryGetValue(Path.GetFileNameWithoutExtension(mov.Name), out var photo))
            {
                bool was = mov.Companion;
                mov.Companion = true;
                if (photo.LiveId != mov.Id || photo.LiveSize != mov.Size)
                {
                    photo.LiveId = mov.Id; photo.LiveSize = mov.Size;
                    changed.Add(photo);
                }
                if (!was) hide.Add(mov.Id);
            }
            else if (mov.Companion)
            {
                mov.Companion = false;
                changed.Add(mov);
            }
        }
        // Fotos editadas en el iPhone: IMG_E1234 (editada) + IMG_1234 (original). Se muestra solo la editada.
        foreach (var (b, photo) in folderPhotosByBase)
        {
            if (photo.Edited) continue;
            bool hasEdit = b.Length > 4 && b.StartsWith("IMG_", StringComparison.OrdinalIgnoreCase)
                && folderPhotosByBase.ContainsKey("IMG_E" + b[4..]);
            if (hasEdit == photo.Companion) continue;
            photo.Companion = hasEdit;
            if (hasEdit) hide.Add(photo.Id); else changed.Add(photo);
        }
        foreach (var (b, ed) in folderPhotosByBase)
        {
            if (!ed.Edited || b.Length < 6) continue;
            string? origId = null; long origSize = 0;
            if (folderPhotosByBase.TryGetValue("IMG_" + b[5..], out var orig))
            {
                origId = orig.Id; origSize = orig.Size;
                // La editada usa el vídeo de la Live Photo original si no tiene uno propio.
                if (ed.LiveId == null && orig.LiveId != null) { ed.LiveId = orig.LiveId; ed.LiveSize = orig.LiveSize; }
            }
            if (ed.OrigId != origId || ed.OrigSize != origSize) { ed.OrigId = origId; ed.OrigSize = origSize; changed.Add(ed); }
        }
        var gone = items.Values.Where(i => i.Folder == curFolder && unseen.Contains(i.Id)).Select(i => i.Id).ToList();
        foreach (var id in gone) { items.Remove(id); unseen.Remove(id); }
        gone.AddRange(hide);
        if (gone.Count > 0) post(new { type = "remove", ids = gone });
        return changed;
    }

    int prevCount;

    /// <summary>
    /// Con fototecas grandes el iPhone va preparando sus fotos y enseña carpetas nuevas
    /// un rato después de conectar: se añaden a la lectura sin volver a empezar.
    /// </summary>
    bool AddNewFolders()
    {
        lastFolderCheck = Environment.TickCount64;
        if (afc != null) return AfcAddNewFolders();
        if (dev == null) return false;
        try
        {
            var dcim = FindDcim(dev);
            if (dcim == null) return false;
            var fresh = dcim.EnumerateDirectories()
                .Where(f => !scannedFolders.Contains(f.Name) && !folderQueue.Any(q => q.Name.Equals(f.Name, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(f => f.Name, StringComparer.OrdinalIgnoreCase).ToList();
            if (fresh.Count == 0) return false;
            Store.Log($"carpetas nuevas en el iPhone: {fresh.Count} ({fresh[0].Name}…)");
            folderQueue.AddRange(fresh);
            foldersTotal += fresh.Count;
            return true;
        }
        catch (Exception ex) { Store.Log("carpetas nuevas: " + ex.Message); return false; }
    }

    void CheckNewFolders()
    {
        if (afc != null) { AfcRefresh(); return; }
        if (!AddNewFolders()) return;
        // Lectura solo de lo nuevo: no se quita nada de lo ya leído.
        unseen.Clear();
        scanning = true;
        curEnum = null;
        SetState("scanning");
        SendScan();
    }

    void FinishScan()
    {
        scanning = false;
        // Justo tras reiniciar o desbloquear, el iPhone a veces enseña solo unas pocas fotos.
        // No es real: no se borra el índice guardado (miniaturas, giros) y se avisa.
        int seen = items.Values.Count(i => i.Src == null && !i.Companion && !unseen.Contains(i.Id));
        bool partial = partialScan = prevCount >= 20 && seen < prevCount / 2;
        if (unseen.Count > 0)
        {
            foreach (var id in unseen) items.Remove(id);
            post(new { type = "remove", ids = unseen.ToList() });
            unseen.Clear();
        }
        Store.Log($"carrete leído: {items.Count} elementos en {scanClock.Elapsed.TotalSeconds:0.0}s");
        if (afc != null) { ApplyFavorites(favSet, favStamp); LibReconcile(); }   // fotos nuevas que ya eran favoritas
        SetState("ready");
        SendScan();
        if (partial)
        {
            Store.Log($"carrete incompleto: {seen} de {prevCount} de la última vez");
            post(new { type = "partial", now = seen, prev = prevCount });
        }
        else SaveIndex();
    }

    MediaItem? MakeItem(MediaFileInfo f, string folder)
    {
        string name = f.Name;
        string ext = Path.GetExtension(name);
        bool photo = PhotoExt.Contains(ext), video = VideoExt.Contains(ext);
        if (!photo && !video) return null;
        DateTime date = f.CreationTime ?? f.DateAuthored ?? f.LastWriteTime ?? DateTime.Now;
        if (date.Year < 2000) date = f.LastWriteTime ?? date;
        var local = date.Kind == DateTimeKind.Utc ? date.ToLocalTime() : DateTime.SpecifyKind(date, DateTimeKind.Local);
        long t = new DateTimeOffset(local).ToUnixTimeMilliseconds();
        var id = Store.Hash($"{serial}|{folder}/{name}|{t / 60000}");
        return new MediaItem
        {
            Id = id, Folder = folder, Name = name, Size = (long)f.Length, T = t,
            Kind = photo ? "p" : "v",
            Shot = ext.Equals(".PNG", StringComparison.OrdinalIgnoreCase),
            Edited = name.StartsWith("IMG_E", StringComparison.OrdinalIgnoreCase),
            File = f,
        };
    }

    // ================= miniaturas =================

    bool ThumbStep(List<string> list, int max)
    {
        int done = 0;
        while (done < max && list.Count > 0)
        {
            var id = list[0];
            list.RemoveAt(0);
            if (!items.TryGetValue(id, out var it) || !DevSrc(it) || thumbsOnDisk.Contains(id) || thumbFailed.Contains(id)) continue;
            FetchThumb(it);
            done++;
        }
        return done > 0;
    }

    bool BackgroundThumbStep()
    {
        if (bgQueue.Count == 0 && bgDirty)
        {
            bgDirty = false;
            bgQueue = new Queue<string>(items.Values
                .Where(i => DevSrc(i) && !i.Companion && !thumbsOnDisk.Contains(i.Id) && !thumbFailed.Contains(i.Id))
                .OrderByDescending(i => i.T).Select(i => i.Id));
        }
        int done = 0;
        while (done < 4 && bgQueue.Count > 0 && commands.IsEmpty && wantVisible.Count == 0)
        {
            var id = bgQueue.Dequeue();
            if (!items.TryGetValue(id, out var it) || !DevSrc(it) || thumbsOnDisk.Contains(id) || thumbFailed.Contains(id)) continue;
            FetchThumb(it);
            done++;
        }
        return done > 0;
    }

    void FetchThumb(MediaItem it, bool retried = false)
    {
        var path = Path.Combine(Store.Thumbs, it.Id + ".jpg");
        var tmp = path + ".tmp";
        try
        {
            using (var s = it.File!.OpenThumbnail())
            using (var fs = File.Create(tmp))
                s.CopyTo(fs);
            if (new FileInfo(tmp).Length < 64) throw new InvalidDataException("miniatura vacía");
            File.Move(tmp, path, true);
            thumbsOnDisk.Add(it.Id);
            thumbsReady.Add(it.Id);
        }
        catch (Exception ex) when (!IsGone(ex) && IsStuck(ex) && !retried)
        {
            TryDelete(tmp);
            Recover();
            FetchThumb(it, true);
        }
        catch (Exception ex) when (!IsGone(ex))
        {
            TryDelete(tmp);
            // Sin miniatura del iPhone: para fotos pequeñas la generamos nosotros.
            if (it.Kind == "p" && it.Size < 30_000_000 && MakeThumbFromFile(it, path)) return;
            thumbFailed.Add(it.Id);
            thumbsFail.Add(it.Id);
        }
    }

    bool MakeThumbFromFile(MediaItem it, string path)
    {
        var tmp = Path.Combine(Store.Preview, it.Id + "_t" + it.Ext);
        try
        {
            using (var s = it.File!.OpenRead())
            using (var fs = File.Create(tmp))
                s.CopyTo(fs);
            Imaging.Thumbnail(tmp, path, 400);
            thumbsOnDisk.Add(it.Id);
            thumbsReady.Add(it.Id);
            // Ya sale derecha (girada al generarla): vale también como versión nítida.
            try { File.Copy(path, Path.Combine(Store.Thumbs, it.Id + "_hq.jpg"), true); thumbsHq.Add(it.Id); hqReady.Add(it.Id); } catch { }
            return true;
        }
        catch (Exception ex) { Store.Log($"miniatura {it.Name}: {ex.Message}"); return false; }
        finally { TryDelete(tmp); }
    }

    /// <summary>
    /// Las miniaturas del iPhone son de 160×120: para las fotos que se ven en pantalla
    /// se genera otra nítida (480 px) a partir del original (~0,1 s por foto a 30 MB/s).
    /// </summary>
    bool HqStep(List<string> list)
    {
        int done = 0;
        var sw = Stopwatch.StartNew();
        while (list.Count > 0 && sw.ElapsedMilliseconds < 250)
        {
            // Si los núcleos van saturados, no seguir leyendo del iPhone.
            if (Volatile.Read(ref decoding) >= decodeSlots.CurrentCount + 6) break;
            var id = list[0];
            list.RemoveAt(0);
            if (!items.TryGetValue(id, out var it) || it.File == null || it.Kind != "p" || it.Size > 40_000_000
                || thumbsHq.Contains(id) || hqFailed.Contains(id)) continue;
            byte[] data;
            try
            {
                using var src = it.File.OpenRead();
                var ms = new MemoryStream((int)Math.Max(1024, it.Size));
                src.CopyTo(ms, 1 << 20);
                if (it.Size > 0 && ms.Length != it.Size) throw new IOException($"lectura incompleta ({ms.Length} de {it.Size} bytes)");
                data = ms.ToArray();
            }
            catch (Exception ex) when (!IsGone(ex))
            {
                if (IsStuck(ex)) Recover(); else hqFailed.Add(id);
                Store.Log($"miniatura HQ {it.Name}: {ex.Message}");
                continue;
            }
            thumbsHq.Add(id);   // reservado: no volver a pedirlo
            // El giro se sabe ya con los bytes: se manda antes de terminar la miniatura nítida.
            var o = Imaging.ReadOrientation(data, it.Ext);
            if (o != 0 && o != it.O) { it.O = o; orientReady[id] = o; indexDirty = true; }
            Interlocked.Increment(ref decoding);
            var ext = it.Ext; var name = it.Name;
            _ = Task.Run(async () =>
            {
                await decodeSlots.WaitAsync();
                var tmp = Path.Combine(Store.Preview, id + "_q" + ext);
                try
                {
                    File.WriteAllBytes(tmp, data);
                    Imaging.Thumbnail(tmp, Path.Combine(Store.Thumbs, id + "_hq.jpg"), 480);
                    hqDecoded.Enqueue(id);
                }
                catch (Exception ex) { Store.Log($"miniatura HQ {name}: {ex.Message}"); }
                finally { TryDelete(tmp); decodeSlots.Release(); Interlocked.Decrement(ref decoding); wake.Set(); }
            });
            done++;
            if (!commands.IsEmpty) break;   // el usuario se ha movido: atender primero
        }
        return done > 0;
    }

    void FlushThumbs(bool force)
    {
        CollectCloudThumbs();
        CollectAfcThumbs();
        while (hqDecoded.TryDequeue(out var hid)) hqReady.Add(hid);
        if (indexDirty && !scanning && Environment.TickCount64 - lastIndexSave > 5000)
        {
            indexDirty = false; lastIndexSave = Environment.TickCount64;
            try { SaveIndex(); } catch (Exception ex) { Store.Log("guardar índice: " + ex.Message); }
        }
        if (thumbsReady.Count == 0 && thumbsFail.Count == 0 && hqReady.Count == 0 && orientReady.Count == 0) return;
        if (!force && orientReady.Count == 0 && Environment.TickCount64 - lastThumbFlush < 120) return;
        lastThumbFlush = Environment.TickCount64;
        post(new { type = "thumbs", ok = thumbsReady.ToList(), fail = thumbsFail.ToList(), hq = hqReady.ToList(), or = new Dictionary<string, int>(orientReady) });
        thumbsReady.Clear(); thumbsFail.Clear(); hqReady.Clear(); orientReady.Clear();
    }

    // ================= descarga =================

    void DownloadStep()
    {
        var j = job!;
        if (j.Cancel) { FinishJob("cancelled"); return; }
        if (j.Index >= j.Ids.Count) { FinishJob("done"); return; }
        var id = j.Ids[j.Index];
        if (!items.TryGetValue(id, out var it)) { j.Index++; j.FailedIds.Add(id); j.Errors.Add("Ya no está en el iPhone"); return; }
        if (!HasSource(it))
        {
            if (scanning && it.Src == null) { ScanStep(); return; }     // aún leyendo su carpeta
            j.Index++; j.FailedIds.Add(id); j.Errors.Add($"{it.Name}: ya no está en el iPhone");
            return;
        }
        for (int attempt = 1; ; attempt++)
        {
            try { if (it.Src == "ic") SaveCloudItem(it, j); else SaveItem(it, j); break; }
            catch (OperationCanceledException) { FinishJob("cancelled"); return; }
            catch (CloudSessionException ex)
            {
                j.FailedIds.Add(id);
                j.Errors.Add($"{it.Name}: {ex.Message}");
                break;
            }
            catch (Exception ex) when (!IsGone(ex) && attempt < 3)
            {
                Store.Log($"reintento {attempt} {it.Name}: {ex.Message}");
                Thread.Sleep(400 * attempt);
                if (it.Src == null) Recover();
            }
            catch (Exception ex) when (!IsGone(ex))
            {
                Store.Log($"fallo {it.Name}: {ex}");
                j.FailedIds.Add(id);
                j.Errors.Add($"{it.Name}: {ex.Message}");
                break;
            }
        }
        j.Index++;
        SendProgress(true);
    }

    void SaveItem(MediaItem it, DownloadJob j)
    {
        var o = j.Opt;
        long itemBytes = it.Size + (o.Live && it.LiveId != null ? it.LiveSize : 0) + (o.Originals && it.OrigId != null ? it.OrigSize : 0);
        // ¿Ya descargada antes con esta app?
        if (RegFor(it).TryGetValue(it.Id, out var prev) && File.Exists(prev))
        {
            j.Skipped++; j.DoneBytes += itemBytes;
            post(new { type = "dlItem", id = it.Id });
            return;
        }
        var dir = DestDir(o, it.Date);
        Directory.CreateDirectory(dir);
        string baseName = o.Naming == "date" ? it.Date.ToString("yyyy-MM-dd HH.mm.ss") : Path.GetFileNameWithoutExtension(it.Name);
        string ext = o.Naming == "date" ? Path.GetExtension(it.Name).ToLowerInvariant() : Path.GetExtension(it.Name);
        var target = Path.Combine(dir, baseName + ext);
        long before = j.DoneBytes;

        if (File.Exists(target) && new FileInfo(target).Length == it.Size)
        {
            j.Skipped++;   // mismo nombre y tamaño en el destino: es la misma foto
        }
        else
        {
            if (File.Exists(target)) target = Unique(target);
            Copy(it, target, j);
            j.Saved++;
        }
        SetTimes(target, it.Date);
        string final = target;
        j.LastFile = target;

        if (o.Live && it.LiveId != null && items.TryGetValue(it.LiveId, out var mov) && HasSource(mov))
        {
            var movTarget = Path.Combine(dir, Path.GetFileNameWithoutExtension(target) +
                (o.Naming == "date" ? Path.GetExtension(mov.Name).ToLowerInvariant() : Path.GetExtension(mov.Name)));
            if (!(File.Exists(movTarget) && new FileInfo(movTarget).Length == mov.Size))
            {
                if (File.Exists(movTarget)) movTarget = Unique(movTarget);
                Copy(mov, movTarget, j);
            }
            SetTimes(movTarget, it.Date);
        }

        // Foto editada: si se pide, también la original sin retoques (con su nombre de siempre).
        if (o.Originals && it.OrigId != null && items.TryGetValue(it.OrigId, out var og) && HasSource(og))
        {
            var ogTarget = Path.Combine(dir, (o.Naming == "date" ? baseName + " (original)" : Path.GetFileNameWithoutExtension(og.Name)) +
                (o.Naming == "date" ? Path.GetExtension(og.Name).ToLowerInvariant() : Path.GetExtension(og.Name)));
            if (!(File.Exists(ogTarget) && new FileInfo(ogTarget).Length == og.Size))
            {
                if (File.Exists(ogTarget)) ogTarget = Unique(ogTarget);
                Copy(og, ogTarget, j);
            }
            SetTimes(ogTarget, it.Date);
        }

        if (it.IsHeic && o.Heic != "keep")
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

        j.DoneBytes = before + itemBytes;
        if (Store.TestDest == null)
        {
            RegFor(it)[it.Id] = final;
            RegFor(it)[NameKey(it.Name, it.Size)] = final;
            MarkRegDirty(it);
        }
        if (it.Src == null && Store.TestDest == null) j.HasDevice = true;
        it.Dl = true;
        post(new { type = "dlItem", id = it.Id });
    }

    void Copy(MediaItem it, string target, DownloadJob j)
    {
        var part = target + ".part";
        long start = j.DoneBytes;
        try
        {
            using (var src = OpenSource(it))
            using (var dst = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
            {
                var buf = new byte[1 << 20];
                int n;
                while ((n = src.Read(buf, 0, buf.Length)) > 0)
                {
                    if (j.Cancel || stopping) throw new OperationCanceledException();
                    dst.Write(buf, 0, n);
                    j.DoneBytes += n;
                    SendProgress(false, it.Name);
                    // Un vídeo grande tarda segundos: mientras, atender a la pantalla (miniaturas de donde se mira).
                    if (afc != null) while (commands.TryDequeue(out var c)) c();
                }
            }
            // El iPhone a veces corta la lectura sin dar error: nunca guardar un archivo incompleto.
            var got = new FileInfo(part).Length;
            if (it.Size > 0 && got != it.Size) throw new IOException($"lectura incompleta ({got} de {it.Size} bytes)");
            File.Move(part, target, false);
        }
        catch
        {
            j.DoneBytes = start;
            TryDelete(part);
            if ((j.Cancel || stopping) && it.Src == null && it.AfcPath == null) Recover();   // se cortó a medias (solo la vía de Windows se atasca)
            throw;
        }
    }

    internal static string DestDir(DownloadOptions o, DateTime d) => o.Layout switch
    {
        "none" => o.Dest,
        "y" => Path.Combine(o.Dest, d.ToString("yyyy")),
        "ymd" => Path.Combine(o.Dest, d.ToString("yyyy"), $"{d:MM} - {Months[d.Month - 1]}", d.ToString("yyyy-MM-dd")),
        _ => Path.Combine(o.Dest, d.ToString("yyyy"), $"{d:MM} - {Months[d.Month - 1]}"),
    };

    internal static string Unique(string path)
    {
        var dir = Path.GetDirectoryName(path)!;
        var b = Path.GetFileNameWithoutExtension(path);
        var e = Path.GetExtension(path);
        for (int i = 1; ; i++)
        {
            var p = Path.Combine(dir, $"{b} ({i}){e}");
            if (!File.Exists(p)) return p;
        }
    }

    internal static void SetTimes(string path, DateTime d)
    {
        try { File.SetCreationTime(path, d); File.SetLastWriteTime(path, d); } catch { }
    }

    void FinishJob(string phase)
    {
        var j = job!;
        job = null;
        SaveRegistryIfDirty();
        if (phase == "done" && j.Saved + j.Skipped > 0 && j.HasDevice && serial != "")
        {
            info.LastSync = Now();
            Store.WriteAtomic(Path.Combine(Store.DeviceDir(serial), "info.json"), System.Text.Json.JsonSerializer.Serialize(info, Store.Json));
        }
        Store.Log($"descarga {phase}: guardadas {j.Saved}, ya estaban {j.Skipped}, fallos {j.FailedIds.Count}, {j.Clock.Elapsed.TotalSeconds:0}s");
        post(new
        {
            type = "dl", phase, n = j.Ids.Count, saved = j.Saved, skipped = j.Skipped,
            failed = j.FailedIds, errors = j.Errors.Take(20).ToList(),
            bytes = j.DoneBytes, elapsed = j.Clock.ElapsedMilliseconds, dest = j.Opt.Dest, last = j.LastFile,
            lastSync = info.LastSync,
        });
    }

    void SendProgress(bool force, string? name = null)
    {
        var j = job;
        if (j == null) return;
        long now = Environment.TickCount64;
        if (!force && now - lastProgress < 200) return;
        lastProgress = now;
        speedSamples.Enqueue((now, j.DoneBytes));
        while (speedSamples.Count > 2 && now - speedSamples.Peek().t > 4000) speedSamples.Dequeue();
        var first = speedSamples.Peek();
        double speed = now - first.t > 300 ? (j.DoneBytes - first.bytes) * 1000.0 / (now - first.t) : 0;
        if (speed <= 0 && j.Clock.ElapsedMilliseconds > 500) speed = j.DoneBytes * 1000.0 / j.Clock.ElapsedMilliseconds;
        double eta = speed > 0 ? (j.Total - j.DoneBytes) / speed : -1;
        string? cur = name ?? (j.Index < j.Ids.Count && items.TryGetValue(j.Ids[j.Index], out var it) ? it.Name : null);
        post(new
        {
            type = "dl", phase = "run", i = Math.Min(j.Index + 1, j.Ids.Count), n = j.Ids.Count, name = cur,
            bytes = j.DoneBytes, total = j.Total, speed, eta, saved = j.Saved, skipped = j.Skipped, failed = j.FailedIds.Count,
        });
    }

    void SaveRegistryIfDirty()
    {
        SaveCloudRegIfDirty();
        if (!registryDirty || serial == "") return;
        registryDirty = false;
        Store.WriteAtomic(Path.Combine(Store.DeviceDir(serial), "downloaded.json"),
            System.Text.Json.JsonSerializer.Serialize(registry, Store.Json));
    }

    bool partialScan;

    void SaveIndex()
    {
        if (partialScan) return;   // no pisar el índice bueno con una lectura incompleta
        if (serial == "") return;
        var list = items.Values.Where(i => i.Src == null).OrderByDescending(i => i.T).ToList();
        Store.WriteAtomic(Path.Combine(Store.DeviceDir(serial), IndexName),
            System.Text.Json.JsonSerializer.Serialize(list, Store.Json));
    }

    // ================= vista previa =================

    bool PreviewStep()
    {
        if (previewSeqDone == previewSeq) return false;
        int seq = previewSeq;
        previewSeqDone = seq;
        var id = previewReq;
        if (id == null || !items.TryGetValue(id, out var it)) return true;
        try
        {
            bool video = it.Kind == "v";
            bool convert = !video && it.Ext is not (".JPG" or ".JPEG" or ".PNG" or ".GIF" or ".WEBP");
            string servedName = it.Id + (video ? ".mp4" : convert ? ".jpg" : it.Ext.ToLowerInvariant());
            string served = Path.Combine(Store.Preview, servedName);
            if (!File.Exists(served))
            {
                string src;
                if (RegFor(it).TryGetValue(it.Id, out var local) && File.Exists(local) &&
                    Path.GetExtension(local).Equals(it.Ext, StringComparison.OrdinalIgnoreCase))
                {
                    src = local;
                }
                else if (it.Src == "c")
                {
                    src = it.LocalPath!;   // iCloud lo baja al leerlo si está solo en la nube
                }
                else if (it.Src == "ic")
                {
                    // Solo en iCloud: a buen tamaño si hay sesión de iCloud; si no, la de 360×480 que guarda el iPhone.
                    servedName = it.Id + "_ic.jpg";
                    served = Path.Combine(Store.Preview, servedName);
                    if (CloudPreview(it, served) == null)
                    {
                        if (it.ThumbPath == null || afc == null) { post(new { type = "preview", id, error = "Está solo en iCloud." }); return true; }
                        File.WriteAllBytes(served, afc.ReadRange(it.ThumbPath, 0, 4 << 20));
                    }
                    post(new { type = "preview", id, url = "preview/" + servedName, path = served, kind = "p", cloud = true });
                    return true;
                }
                else
                {
                    if (!DevSrc(it)) { post(new { type = "preview", id, error = "Todavía leyendo el iPhone, prueba en un momento." }); return true; }
                    src = Path.Combine(Store.Preview, it.Id + "_src" + it.Ext);
                    if (!File.Exists(src) && !CopyForPreview(it, src, seq)) return true;
                }
                if (convert) Imaging.ToJpeg(src, served, 90, 2560);
                else File.Copy(src, served, true);
                if (src.StartsWith(Store.Preview, StringComparison.OrdinalIgnoreCase) && src != served) TryDelete(src);
            }
            post(new { type = "preview", id, url = "preview/" + servedName, path = served, kind = it.Kind });
            TrimPreviewDir();
        }
        catch (Exception ex) when (!IsGone(ex))
        {
            Store.Log($"vista previa {it.Name}: {ex.Message}");
            post(new { type = "preview", id, error = "No se pudo abrir: " + ex.Message });
        }
        return true;
    }

    bool CopyForPreview(MediaItem it, string dest, int seq)
    {
        var part = dest + ".part";
        try
        {
            using (var src = OpenSource(it))
            using (var dst = File.Create(part))
            {
                var buf = new byte[1 << 20];
                long done = 0, last = 0;
                int n;
                while ((n = src.Read(buf, 0, buf.Length)) > 0)
                {
                    dst.Write(buf, 0, n);
                    done += n;
                    // ¿El usuario pasó a otra foto o cerró?
                    while (commands.TryDequeue(out var c)) c();
                    if (previewSeq != seq || stopping) { dst.Close(); TryDelete(part); if (it.AfcPath == null) Recover(); return false; }
                    if (Environment.TickCount64 - last > 150)
                    {
                        last = Environment.TickCount64;
                        post(new { type = "previewProgress", id = it.Id, pct = it.Size > 0 ? Math.Min(1.0, done / (double)it.Size) : 0 });
                    }
                }
            }
            var got = new FileInfo(part).Length;
            if (it.Size > 0 && got != it.Size) throw new IOException($"lectura incompleta ({got} de {it.Size} bytes)");
            File.Move(part, dest, true);
            return true;
        }
        catch { TryDelete(part); throw; }
    }

    static void TrimPreviewDir()
    {
        try
        {
            var files = new DirectoryInfo(Store.Preview).GetFiles().OrderByDescending(f => f.LastWriteTimeUtc).ToList();
            long sum = 0;
            foreach (var f in files) { sum += f.Length; if (sum > 3_000_000_000L) f.Delete(); }
        }
        catch { }
    }

    // ================= mensajes a la interfaz =================

    void SetState(string s)
    {
        if (state == s) return;
        var old = state;
        state = s;
        SendStatus();
        // Recién enchufado (antes no había iPhone): avisar para abrir la ventana.
        if (old == "none" && s is "locked" or "scanning" or "driver") DeviceArrived?.Invoke(devName);
    }

    void SendStatus() => post(new
    {
        type = "status", state, name = devName, model = devModel, battery, serial,
        lastSync = info.LastSync, firstSeen = info.FirstSeen,
    });

    void SendScan() => post(new
    {
        type = "scan", active = scanning, count = scanCount, total = items.Count(i => !i.Value.Companion),
        folder = foldersDone, folders = foldersTotal,
    });

    void SendAllItems()
    {
        var list = items.Values.Where(i => !i.Companion && !Gone(i)).ToList();
        foreach (var it in list) Mark(it);
        post(new { type = "items", reset = true, items = list });
    }

    void SendItems(List<MediaItem> list)
    {
        foreach (var it in list) Mark(it);
        post(new { type = "items", reset = false, items = list.Where(i => !i.Companion && !Gone(i)).ToList() });
    }

    void Mark(MediaItem it)
    {
        it.Th = thumbsOnDisk.Contains(it.Id);
        it.Hq = thumbsHq.Contains(it.Id);
        it.Dl = IsDownloaded(it);
    }

    // ================= utilidades =================

    static bool IsGone(Exception ex)
    {
        // 0x8007048F dispositivo no conectado, 0x80070015 no preparado, 0x8007001F no funciona, 0x800700AA en uso
        int h = ex.HResult;
        return h is unchecked((int)0x8007048F) or unchecked((int)0x80070015) or unchecked((int)0x8007001F)
            || ex is COMException { HResult: unchecked((int)0x80042009) };
    }

    /// <summary>Lectura que dejó al iPhone «atascado» (pasa si se corta una transferencia a medias).</summary>
    static bool IsStuck(Exception ex)
    {
        var m = ex.ToString();
        return m.Contains("0x8007001E", StringComparison.OrdinalIgnoreCase) || m.Contains("0x80042010", StringComparison.OrdinalIgnoreCase)
            || ex.HResult is unchecked((int)0x8007001E) or unchecked((int)0x80042010);
    }

    /// <summary>Reabre la sesión con el iPhone: tras cortar una lectura es lo único que lo deja listo otra vez.</summary>
    void Recover()
    {
        if (afc != null) { AfcReopen(); return; }
        if (dev == null) return;
        try { dev.Disconnect(); } catch { }
        try { dev.Connect(); Store.Log("sesión con el iPhone reabierta"); }
        catch (Exception ex) { Store.Log("reabrir sesión: " + ex.Message); }
    }

    static T? Try<T>(Func<T> f) { try { return f(); } catch { return default; } }
    static void TryDelete(string p) { try { if (File.Exists(p)) File.Delete(p); } catch { } }
    static long Now() => DateTimeOffset.Now.ToUnixTimeMilliseconds();

    public static string Fmt(long b) => b switch
    {
        >= 1L << 30 => $"{b / (double)(1L << 30):0.0} GB",
        >= 1L << 20 => $"{b / (double)(1L << 20):0} MB",
        _ => $"{b / 1024.0:0} KB",
    };
}
