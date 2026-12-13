using System.Diagnostics;
using System.Text;
using IPhoneFotos.Apple;

namespace IPhoneFotos;

/// <summary>Diagnóstico del canal directo: --afc-probe salida.txt (solo lectura).</summary>
static class AfcProbe
{
    public static void Run(string outFile)
    {
        var sb = new StringBuilder();
        void W(string s) { sb.AppendLine(s); File.WriteAllText(outFile, sb.ToString()); }
        try
        {
            var sw = Stopwatch.StartNew();
            var devs = Usbmux.ListDevices();
            W($"dispositivos: {devs.Count} ({sw.ElapsedMilliseconds} ms)");
            foreach (var d in devs)
            {
                sw.Restart();
                using var ld = Lockdown.Open(d);
                if (ld == null) { W("sin emparejamiento"); continue; }
                W($"lockdown ok {sw.ElapsedMilliseconds} ms: serial={ld.GetString("SerialNumber")} tipo={ld.GetString("ProductType")} ios={ld.GetString("ProductVersion")}");
                sw.Restart();
                using var afc = new Afc(ld.StartService("com.apple.afc"));
                W($"afc ok {sw.ElapsedMilliseconds} ms");
                sw.Restart();
                var folders = afc.ReadDir("/DCIM").OrderBy(x => x).ToList();
                int total = 0; string lastFolder = ""; List<string> lastFiles = new();
                foreach (var f in folders)
                {
                    try { var files = afc.ReadDir("/DCIM/" + f); total += files.Count; if (files.Count > 0) { lastFolder = f; lastFiles = files; } }
                    catch (Exception ex) { W($"  {f}: {ex.Message}"); }
                }
                W($"DCIM: {folders.Count} carpetas [{string.Join(", ", folders.Take(3))} … {string.Join(", ", folders.TakeLast(3))}], {total} archivos, {sw.ElapsedMilliseconds} ms");
                var sorted = lastFiles.OrderBy(x => x).ToList();
                W($"  última {lastFolder}: {string.Join(", ", sorted.TakeLast(6))}");
                foreach (var name in sorted.TakeLast(0))
                {
                    var p = $"/DCIM/{lastFolder}/{name}";
                    sw.Restart();
                    var info = afc.Info(p);
                    long size = long.Parse(info["st_size"]);
                    var bt = DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(info.GetValueOrDefault("st_birthtime", "0")) / 1_000_000).LocalDateTime;
                    var mt = DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(info["st_mtime"]) / 1_000_000).LocalDateTime;
                    long tInfo = sw.ElapsedMilliseconds; sw.Restart();
                    var head = afc.ReadRange(p, 0, 65536);
                    long tHead = sw.ElapsedMilliseconds; sw.Restart();
                    var all = afc.ReadRange(p, 0, (int)size);
                    long tAll = sw.ElapsedMilliseconds;
                    int o = Imaging.ReadOrientation(head, Path.GetExtension(name));
                    W($"  {name}: {size / 1024} KB birth={bt:yyyy-MM-dd HH:mm} mtime={mt:yyyy-MM-dd HH:mm} info={tInfo}ms 64KB={tHead}ms todo={tAll}ms ({(all.Length == size ? "completo" : "INCOMPLETO")}) giro(64KB)={o}");
                }
                if (Environment.GetEnvironmentVariable("PROBE_LIB") == "1")
                {
                    var lib = PhoneLibrary.Read(afc, () => DeviceService.OpenAfc(d).Item1, int.Parse(Environment.GetEnvironmentVariable("PROBE_N") ?? "9"), false, W);
            if (Environment.GetEnvironmentVariable("PROBE_GUIDS") is string gf)
                File.WriteAllLines(gf, lib.OrderByDescending(x => x.T).Where(x => x.CloudGuid != null).Skip(30).Take(4)
                    .Select(x => $"{x.CloudGuid}\t{x.File}\t{x.Video}\t{DateTimeOffset.FromUnixTimeMilliseconds(x.T):yyyy-MM-dd HH:mm}"));
            W($"  con guid de iCloud: {lib.Count(x => !string.IsNullOrEmpty(x.CloudGuid))} de {lib.Count}; ej.: {string.Join(", ", lib.Where(x => x.CloudGuid != null).Take(2).Select(x => x.CloudGuid!.Length + " car."))}");
                    var local = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var f in folders.Where(x => !x.StartsWith('.')))
                        try { foreach (var n in afc.ReadDir("/DCIM/" + f)) local.Add(f + "/" + n); } catch (AfcException) { }
                    int loc = lib.Count(x => local.Contains(x.Key));
                    W($"en el iPhone: {loc}, solo iCloud: {lib.Count - loc}, favoritas {lib.Count(x => x.Fav)}, vídeos {lib.Count(x => x.Video)}, capturas {lib.Count(x => x.Shot)}, con nombre original {lib.Count(x => x.OrigName != null)}");
                    foreach (var x in lib.OrderByDescending(x => x.T).Take(3)) W($"  {DateTimeOffset.FromUnixTimeMilliseconds(x.T).LocalDateTime:g} {x.Key} orig={x.OrigName} {x.OrigSize}");
                    var sw2 = Stopwatch.StartNew();
                    var tp = lib.OrderByDescending(x => x.T).Skip(100).First().ThumbPath;
                    W($"  5005 de iCloud: {afc.ReadRange(tp, 0, 1 << 20).Length} bytes en {sw2.ElapsedMilliseconds} ms");
                    return;
                }
                if (Environment.GetEnvironmentVariable("PROBE_THUMB") == "1")
                {
                    foreach (var e in afc.ReadDir("/PhotoData/Thumbnails").Where(x => !x.StartsWith('.')).OrderBy(x => x))
                    {
                        var inf = afc.Info("/PhotoData/Thumbnails/" + e);
                        W($"  T/{e}: {inf.GetValueOrDefault("st_ifmt")} {inf.GetValueOrDefault("st_size")}");
                    }
                    var cfg = afc.ReadRange("/PhotoData/Thumbnails/thumbnailConfiguration", 0, 4096);
                    W("config: " + Convert.ToHexString(cfg[..Math.Min(cfg.Length, 600)]));
                    return;
                    // Latencia: 40 miniaturas 5005.JPG, en serie y con varias conexiones.
                    var lf = folders.Where(x => x.EndsWith("APPLE")).OrderByDescending(x => x).First();
                    var names = afc.ReadDir("/DCIM/" + lf).Where(x => x.EndsWith(".JPG") || x.EndsWith(".HEIC") || x.EndsWith(".MOV") || x.EndsWith(".PNG")).Take(40).ToList();
                    W($"carpeta {lf}: {names.Count}");
                    var paths = names.Select(n => $"/PhotoData/Thumbnails/V2/DCIM/{lf}/{n}/5005.JPG").ToList();
                    try { W("  dir miniatura: " + string.Join(", ", afc.ReadDir($"/PhotoData/Thumbnails/V2/DCIM/{lf}/{names[0]}"))); } catch (Exception ex) { W("  " + ex.Message); }
                    long bytes = 0; int ok = 0;
                    var st = Stopwatch.StartNew();
                    long tOpen = 0, tRead = 0;
                    foreach (var pth in paths)
                    {
                        try
                        {
                            var t0 = st.ElapsedTicks;
                            ulong h = afc.Open(pth);
                            var t1 = st.ElapsedTicks;
                            var b = afc.ReadAt(h, 0, 1 << 20);
                            afc.Close(h);
                            tOpen += t1 - t0; tRead += st.ElapsedTicks - t1;
                            bytes += b.Length; ok++;
                        }
                        catch { }
                    }
                    W($"serie: {ok} en {st.ElapsedMilliseconds} ms ({bytes / 1024} KB), abrir {tOpen * 1000 / Stopwatch.Frequency} ms, leer+cerrar {tRead * 1000 / Stopwatch.Frequency} ms");
                    foreach (int n in new[] { 3, 6, 10 })
                    {
                        var conns = Enumerable.Range(0, n).Select(_ => DeviceService.OpenAfc(d).Item1!).ToList();
                        st.Restart();
                        int idx = -1;
                        Parallel.For(0, n, w => { int k; while ((k = Interlocked.Increment(ref idx)) < paths.Count) { try { conns[w].ReadRange(paths[k], 0, 1 << 20); } catch { } } });
                        W($"{n} conexiones: {st.ElapsedMilliseconds} ms");
                        foreach (var c in conns) c.Dispose();
                    }
                    return;
                }
                if (Environment.GetEnvironmentVariable("PROBE_SQL") == "1")
                {
                    var swq = Stopwatch.StartNew();
                    ulong hh = afc.Open("/PhotoData/Photos.sqlite");
                    var walLen = long.Parse(afc.Info("/PhotoData/Photos.sqlite-wal")["st_size"]);
                    var db = new RemoteSqlite((pos, len) => afc.ReadAt(hh, pos, len), afc.ReadRange("/PhotoData/Photos.sqlite-wal", 0, (int)walLen));
                    var master = db.Scan(1).ToList();
                    W($"master: {master.Count} filas, {swq.ElapsedMilliseconds} ms, {db.PagesRead} páginas");
                    foreach (var r in master)
                        if (r.Length >= 5 && r[4] is string sq && (sq.Contains("ZFAVORITE") || (r[0] as string == "table" && (r[1] as string)?.StartsWith("ZASSET") == true)))
                            W($"  {r[0]} {r[1]} root={r[3]}: {(sq.Length > 200 ? sq[..200] + "…" : sq)}");
                    afc.Close(hh);
                    return;
                }
                if (Environment.GetEnvironmentVariable("PROBE_FAV") == "1")
                {
                    void T2(string path, int depth)
                    {
                        List<string> l;
                        try { l = afc.ReadDir(path); } catch (Exception ex) { W($"{path}: {ex.Message}"); return; }
                        W($"{path}: {l.Count} → {string.Join(", ", l.OrderBy(x => x).Take(6))}");
                        if (depth > 0) foreach (var c in l.OrderBy(x => x).Take(2))
                            try { if (afc.Info(path + "/" + c).GetValueOrDefault("st_ifmt") == "S_IFDIR") T2(path + "/" + c, depth - 1); else W($"   {c}: {afc.Info(path + "/" + c)["st_size"]} B"); } catch { }
                    }
                    T2("/PhotoData/Metadata", 3);
                    T2("/PhotoData/AlbumsMetadata", 0);
                    var hdr = afc.ReadRange("/PhotoData/Photos.sqlite", 0, 100);
                    int ps = hdr[16] << 8 | hdr[17]; if (ps == 1) ps = 65536;
                    W($"sqlite: page={ps} pages={(hdr[28] << 24 | hdr[29] << 16 | hdr[30] << 8 | hdr[31])} size={afc.Info("/PhotoData/Photos.sqlite")["st_size"]} wal={afc.Info("/PhotoData/Photos.sqlite-wal")["st_size"]}");
                    return;
                }
                foreach (var pf in new[] { "/PhotoData/Photos.sqlite", "/PhotoData/Photos.sqlite-wal", "/PhotoData/Photos.sqlite-shm" })
                    try { var i2 = afc.Info(pf); W($"{pf}: {long.Parse(i2["st_size"]) / 1024} KB mtime={DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(i2["st_mtime"]) / 1_000_000).LocalDateTime:yyyy-MM-dd HH:mm}"); }
                    catch (Exception ex) { W($"{pf}: {ex.Message}"); }
                try { W("PhotoData: " + string.Join(", ", afc.ReadDir("/PhotoData").Take(30))); } catch (Exception ex) { W("PhotoData: " + ex.Message); }
                foreach (var old in new[] { "100APPLE", "110APPLE" })
                    try { var fs1 = afc.ReadDir("/DCIM/" + old).OrderBy(x => x).Take(2); foreach (var n1 in fs1) { var i3 = afc.Info($"/DCIM/{old}/{n1}"); W($"  {old}/{n1}: birth={DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(i3.GetValueOrDefault("st_birthtime", "0")) / 1_000_000).LocalDateTime:yyyy-MM-dd} mtime={DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(i3["st_mtime"]) / 1_000_000).LocalDateTime:yyyy-MM-dd}"); } }
                    catch (Exception ex) { W(old + ": " + ex.Message); }
                void Tree(string path, int depth)
                {
                    List<string> l;
                    try { l = afc.ReadDir(path); } catch (Exception ex) { W($"{path}: {ex.Message}"); return; }
                    W($"{path}: {l.Count} → {string.Join(", ", l.OrderBy(x => x).TakeLast(5))}");
                    if (depth > 0 && l.Count > 0)
                    {
                        var last = l.OrderBy(x => x).Last();
                        try { var inf = afc.Info(path + "/" + last); if (inf.GetValueOrDefault("st_ifmt") == "S_IFDIR") Tree(path + "/" + last, depth - 1); else W($"  {last}: {long.Parse(inf["st_size"]) / 1024} KB"); }
                        catch (Exception ex) { W(ex.Message); }
                    }
                }
                Tree("/PhotoData/Thumbnails", 1);
                Tree("/PhotoData/Thumbnails/V2/DCIM/127APPLE", 2);
                Tree("/PhotoData/Thumbnails/V2/DCIM/127APPLE/IMG_7870.HEIC", 1);
                Tree("/PhotoData/Thumbnails/V2/DCIM/100APPLE/IMG_0001.JPG", 1);
                return;
                sw.Restart();
                try
                {
                    var mut = afc.ReadDir("/PhotoData/Mutations/DCIM");
                    W($"Mutations: {mut.Count} carpetas ({sw.ElapsedMilliseconds} ms): {string.Join(", ", mut.Take(4))}");
                    if (mut.Count > 0)
                    {
                        var m0 = mut.OrderBy(x => x).Last();
                        var sub = afc.ReadDir("/PhotoData/Mutations/DCIM/" + m0);
                        W($"  {m0}: {sub.Count} → {string.Join(", ", sub.Take(3))}");
                        if (sub.Count > 0)
                        {
                            var adj = $"/PhotoData/Mutations/DCIM/{m0}/{sub[0]}/Adjustments";
                            try { W($"  {adj}: {string.Join(", ", afc.ReadDir(adj))}"); } catch (Exception ex) { W($"  {adj}: {ex.Message}"); }
                        }
                    }
                }
                catch (Exception ex) { W($"Mutations: {ex.Message}"); }
            }
        }
        catch (Exception ex) { W("ERROR: " + ex); }
    }
}
