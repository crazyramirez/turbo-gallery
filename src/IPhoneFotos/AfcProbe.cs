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
