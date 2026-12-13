using System.Diagnostics;

namespace IPhoneFotos.Apple;

/// <summary>
/// La fototeca completa del iPhone según la app Fotos (Photos.sqlite), también lo que solo está en iCloud.
/// Se lee por AFC con lecturas parciales: la tabla de fotos y la de atributos (nombre y tamaño originales).
/// </summary>
public static class PhoneLibrary
{
    public const string Db = "/PhotoData/Photos.sqlite";

    public sealed record Asset(
        long Pk, string Uuid, string Dir, string File, long T, bool Video, bool Shot, bool Live, bool Fav,
        int W, int H, string? OrigName, long OrigSize)
    {
        /// <summary>Identificador de la foto en Fotos de iCloud (ZCLOUDASSETGUID), para pedir el original.</summary>
        public string? CloudGuid { get; init; }
        /// <summary>En «Eliminado recientemente» (su archivo sigue en /DCIM hasta que se borre del todo).</summary>
        public bool Trashed { get; init; }
        /// <summary>Carpeta y archivo tal como aparecen en /DCIM (p. ej. 198APPLE/IMG_8851.JPG).</summary>
        public string Key => Dir[(Dir.LastIndexOf('/') + 1)..] + "/" + File;
        /// <summary>Miniatura de 360×480 que guarda el propio iPhone, ya girada y con las ediciones.</summary>
        public string ThumbPath => $"/PhotoData/Thumbnails/V2/{Dir}/{File}/5005.JPG";
    }

    /// <summary>Marca de la base de datos (tamaño y fecha de ella y de su WAL): si no cambia, no hace falta releer.</summary>
    public static string Stamp(Afc a)
    {
        var i1 = a.Info(Db);
        Dictionary<string, string>? i2 = null;
        try { i2 = a.Info(Db + "-wal"); } catch (AfcException) { }
        return $"{i1.GetValueOrDefault("st_size")}|{i1.GetValueOrDefault("st_mtime")}|{i2?.GetValueOrDefault("st_size")}|{i2?.GetValueOrDefault("st_mtime")}";
    }

    public static RemoteSqlite Open(Afc a, out ulong handle)
    {
        long walSize = 0;
        try { walSize = long.Parse(a.Info(Db + "-wal").GetValueOrDefault("st_size", "0")); } catch (AfcException) { }
        var wal = walSize > 0 && walSize < 96L << 20 ? a.ReadRange(Db + "-wal", 0, (int)walSize) : null;
        ulong h = a.Open(Db);
        handle = h;
        return new RemoteSqlite((pos, len) => a.ReadAt(h, pos, len), wal);
    }

    /// <summary>Todas las fotos y vídeos visibles (sin papelera ni ocultos).</summary>
    public static List<Asset> Read(Afc a, Func<Afc?>? more = null, int extra = 9, bool withOriginals = false, Action<string>? log = null)
    {
        var sw = Stopwatch.StartNew();
        var db = Open(a, out var h);
        var conns = new List<(Afc afc, ulong h)>();
        try
        {
            for (int k = 0; more != null && k < extra; k++)
            {
                var x = more();
                if (x == null) break;
                try { conns.Add((x, x.Open(Db))); } catch { x.Dispose(); }
            }
            db.ExtraReaders = conns.Select(cn => (Func<long, int, byte[]>)((pos, len) => cn.afc.ReadAt(cn.h, pos, len))).ToArray();
            var tables = db.Tables();
            var t = tables.FirstOrDefault(x => x.name is "ZASSET" or "ZGENERICASSET");
            if (t.root == 0) throw new InvalidDataException("sin tabla de fotos");
            var c = RemoteSqlite.Columns(t.sql);
            int iUuid = c.IndexOf("ZUUID"), iDir = c.IndexOf("ZDIRECTORY"), iFile = c.IndexOf("ZFILENAME"),
                iDate = c.IndexOf("ZDATECREATED"), iKind = c.IndexOf("ZKIND"), iSub = c.IndexOf("ZKINDSUBTYPE"),
                iW = c.IndexOf("ZWIDTH"), iH = c.IndexOf("ZHEIGHT"), iFav = c.IndexOf("ZFAVORITE"),
                iCloudGuid = c.IndexOf("ZCLOUDASSETGUID"), iTrash = c.IndexOf("ZTRASHEDSTATE"), iHidden = c.IndexOf("ZHIDDEN"), iVis = c.IndexOf("ZVISIBILITYSTATE");
            if (iDir < 0 || iFile < 0 || iDate < 0) throw new InvalidDataException("columnas no encontradas");

            static long L(object?[] r, int i) => Lv(r, i);
            static double D(object?[] r, int i) => i >= 0 && i < r.Length ? r[i] switch { double d => d, long v => v, _ => 0 } : 0;

            var rows = new List<(long pk, object?[] r)>();
            foreach (var r in db.Scan(t.root))
            {
                if (L(r, iHidden) != 0 || L(r, iVis) != 0) continue;
                if (S(r, iDir) is null || S(r, iFile) is null) continue;
                rows.Add((L(r, 0), r));
            }
            long tAssets = sw.ElapsedMilliseconds;
            var orig = withOriginals ? Originals(db, tables) : new();

            var list = new List<Asset>(rows.Count);
            foreach (var (pk, r) in rows)
            {
                orig.TryGetValue(pk, out var o);
                long sub = L(r, iSub);
                list.Add(new Asset(pk, S(r, iUuid) ?? pk.ToString(), S(r, iDir)!, S(r, iFile)!,
                    (long)((978307200 + D(r, iDate)) * 1000), L(r, iKind) == 1, sub == 10, sub == 2, L(r, iFav) != 0,
                    (int)L(r, iW), (int)L(r, iH), o.name, o.size) { CloudGuid = S(r, iCloudGuid), Trashed = L(r, iTrash) != 0 });
            }
            log?.Invoke($"fototeca: {list.Count} (fotos {tAssets} ms, total {sw.ElapsedMilliseconds} ms, {db.PagesRead} páginas)");
            return list;
        }
        finally
        {
            try { a.Close(h); } catch { }
            foreach (var cn in conns) { try { cn.afc.Close(cn.h); } catch { } cn.afc.Dispose(); }
        }
    }

    static long Lv(object?[] r, int i) => i >= 0 && i < r.Length ? r[i] switch { long v => v, double d => (long)d, _ => 0 } : 0;
    static string? S(object?[] r, int i) => i >= 0 && i < r.Length ? r[i] as string : null;

    /// <summary>Segunda pasada, más lenta: nombre y tamaño originales de cada foto (por Z_PK).</summary>
    public static Dictionary<long, (string? name, long size)> ReadOriginals(Afc a, Func<Afc?>? more = null, int extra = 9)
    {
        var db = Open(a, out var h);
        var conns = new List<(Afc afc, ulong h)>();
        try
        {
            for (int k = 0; more != null && k < extra; k++)
            {
                var x = more();
                if (x == null) break;
                try { conns.Add((x, x.Open(Db))); } catch { x.Dispose(); }
            }
            db.ExtraReaders = conns.Select(cn => (Func<long, int, byte[]>)((pos, len) => cn.afc.ReadAt(cn.h, pos, len))).ToArray();
            return Originals(db, db.Tables());
        }
        finally
        {
            try { a.Close(h); } catch { }
            foreach (var cn in conns) { try { cn.afc.Close(cn.h); } catch { } cn.afc.Dispose(); }
        }
    }

    /// <summary>Nombre y tamaño originales por Z_PK de la foto (las que solo están en iCloud tienen nombres internos).</summary>
    static Dictionary<long, (string? name, long size)> Originals(RemoteSqlite db, List<(string name, uint root, string sql)> tables)
    {
        var orig = new Dictionary<long, (string? name, long size)>();
        var at = tables.FirstOrDefault(x => x.name == "ZADDITIONALASSETATTRIBUTES");
        if (at.root == 0) return orig;
        var ac = RemoteSqlite.Columns(at.sql);
        int jAsset = ac.IndexOf("ZASSET"), jName = ac.IndexOf("ZORIGINALFILENAME"), jSize = ac.IndexOf("ZORIGINALFILESIZE");
        if (jAsset < 0) return orig;
        foreach (var r in db.Scan(at.root)) orig[Lv(r, jAsset)] = (S(r, jName), Lv(r, jSize));
        return orig;
    }
}
