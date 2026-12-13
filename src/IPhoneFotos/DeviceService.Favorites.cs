using System.Diagnostics;
using IPhoneFotos.Apple;

namespace IPhoneFotos;

/// <summary>
/// Favoritas (el corazón de la app Fotos del iPhone): se leen de Photos.sqlite por el canal directo,
/// en un hilo aparte con su propia conexión, pidiendo solo las páginas de la tabla de fotos.
/// Se vuelve a mirar cada minuto, y solo se relee si la base de datos ha cambiado.
/// </summary>
public sealed partial class DeviceService
{
    const string PhotosDb = "/PhotoData/Photos.sqlite";
    HashSet<string>? favSet;
    string favStamp = "";
    long lastFavCheck;
    int favBusy;

    void ResetFavorites() { favSet = null; favStamp = ""; lastFavCheck = 0; }

    void FavTick()
    {
        if (afcDev == null || Volatile.Read(ref favBusy) == 1) return;
        if (favSet != null && Environment.TickCount64 - lastFavCheck < 60000) return;
        if (favSet == null && Environment.TickCount64 - lastFavCheck < 20000 && lastFavCheck != 0) return;   // falló hace poco
        lastFavCheck = Environment.TickCount64;
        var dev = afcDev;
        var known = favStamp;
        favBusy = 1;
        Task.Run(() =>
        {
            try
            {
                var (a, _, _, _) = OpenAfc(dev);
                if (a == null) return;
                using (a)
                {
                    var i1 = a.Info(PhotosDb);
                    Dictionary<string, string>? i2 = null;
                    try { i2 = a.Info(PhotosDb + "-wal"); } catch (AfcException) { }
                    long walSize = i2 != null ? long.Parse(i2.GetValueOrDefault("st_size", "0")) : 0;
                    var stamp = $"{i1.GetValueOrDefault("st_size")}|{i1.GetValueOrDefault("st_mtime")}|{walSize}|{i2?.GetValueOrDefault("st_mtime")}";
                    if (stamp == known) return;
                    var sw = Stopwatch.StartNew();
                    // El WAL tiene los cambios recientes (p. ej. un corazón recién puesto). Si es enorme, se prescinde.
                    var wal = walSize > 0 && walSize < 96L << 20 ? a.ReadRange(PhotosDb + "-wal", 0, (int)walSize) : null;
                    ulong h = a.Open(PhotosDb);
                    try
                    {
                        var db = new RemoteSqlite((pos, len) => a.ReadAt(h, pos, len), wal);
                        var t = db.Tables().FirstOrDefault(x => x.name is "ZASSET" or "ZGENERICASSET");
                        if (t.root == 0) { Store.Log("favoritas: sin tabla de fotos"); return; }
                        var cols = RemoteSqlite.Columns(t.sql);
                        int fav = cols.IndexOf("ZFAVORITE"), dir = cols.IndexOf("ZDIRECTORY"), file = cols.IndexOf("ZFILENAME");
                        if (fav < 0 || dir < 0 || file < 0) { Store.Log("favoritas: columnas no encontradas"); return; }
                        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        int rows = 0;
                        void AddRow(object?[] r)
                        {
                            rows++;
                            if (fav < r.Length && r[fav] is long f && f != 0 && dir < r.Length && r[dir] is string d && file < r.Length && r[file] is string n)
                                set.Add(d.Split('/').Last() + "/" + n);
                        }
                        // Lo rápido: el índice que usa la propia app Fotos para su álbum Favoritas
                        // (ZFAVORITE primero; el rowid va al final de cada entrada). Si no está, se recorre la tabla.
                        var ix = db.Indexes().FirstOrDefault(x => x.table == t.name && RemoteSqlite.Columns(x.sql).FirstOrDefault() == "ZFAVORITE");
                        if (ix.root != 0)
                        {
                            var keys = db.IndexRange(ix.root, k => k.Length == 0 || k[0] is not long fv ? -1 : fv < 1 ? -1 : fv > 1 ? 1 : 0);
                            foreach (var k in keys)
                                if (k[^1] is long rowid && db.Row(t.root, rowid) is { } r) AddRow(r);
                        }
                        else foreach (var r in db.Scan(t.root)) AddRow(r);
                        Store.Log($"favoritas: {set.Count} ({(ix.root != 0 ? "índice" : "tabla entera")}, {rows} filas, {db.PagesRead} páginas de {db.PageSize / 1024} KB, {sw.ElapsedMilliseconds} ms)");
                        Do(() => ApplyFavorites(set, stamp));
                    }
                    finally { a.Close(h); }
                }
            }
            catch (Exception ex) { Store.Log("favoritas: " + ex.Message); }
            finally { Volatile.Write(ref favBusy, 0); wake.Set(); }
        });
    }

    void ApplyFavorites(HashSet<string>? set, string stamp)
    {
        if (set == null || afc == null) return;
        favSet = set; favStamp = stamp;
        var changed = new List<MediaItem>();
        foreach (var it in items.Values)
        {
            if (it.Src != null || it.Companion) continue;
            string name = it.Edited && it.OrigId != null && items.TryGetValue(it.OrigId, out var og) ? og.Name : it.Name;
            bool f = set.Contains(it.Folder + "/" + name);
            if (it.Fav != f) { it.Fav = f; changed.Add(it); }
        }
        if (changed.Count == 0) return;
        indexDirty = true;
        SendItems(changed);
    }
}
