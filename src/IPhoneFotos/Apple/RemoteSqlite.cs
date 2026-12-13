using System.Buffers.Binary;
using System.Text;

namespace IPhoneFotos.Apple;

/// <summary>
/// Lector mínimo de SQLite (solo lectura, solo tablas) que pide al iPhone únicamente las páginas
/// que necesita, con lecturas parciales por AFC. Aplica el WAL (cambios aún no volcados), así que
/// ve lo último que hizo el usuario. Pensado para Photos.sqlite, que puede pasar de 1 GB.
/// </summary>
public sealed class RemoteSqlite
{
    readonly Func<long, int, byte[]> readDb;
    readonly Dictionary<uint, byte[]> cache = new();
    readonly Dictionary<uint, long> walFrames = new();   // página -> posición de su última versión en el WAL
    readonly byte[]? wal;
    public int PageSize { get; }
    readonly int usable;
    public int PagesRead { get; private set; }

    /// <summary>Lectores extra (otras conexiones) para traer páginas en paralelo: la latencia manda, no el ancho de banda.</summary>
    public Func<long, int, byte[]>[] ExtraReaders { get; set; } = [];
    /// <summary>Hueco máximo (en páginas) que se lee de más para juntar dos lecturas en una.</summary>
    public static int ScanGap = int.TryParse(Environment.GetEnvironmentVariable("SQL_GAP"), out var g) ? g : 16;

    public RemoteSqlite(Func<long, int, byte[]> readDb, byte[]? walBytes)
    {
        this.readDb = readDb;
        var h = readDb(0, 100);
        if (h.Length < 100 || Encoding.ASCII.GetString(h, 0, 15) != "SQLite format 3") throw new InvalidDataException("no es SQLite");
        int ps = BinaryPrimitives.ReadUInt16BigEndian(h.AsSpan(16));
        PageSize = ps == 1 ? 65536 : ps;
        usable = PageSize - h[20];
        if (walBytes != null && walBytes.Length > 32) { wal = walBytes; ParseWal(); }
    }

    void ParseWal()
    {
        var w = wal!;
        uint magic = BinaryPrimitives.ReadUInt32BigEndian(w);
        if (magic is not (0x377f0682 or 0x377f0683)) return;
        int ps = (int)BinaryPrimitives.ReadUInt32BigEndian(w.AsSpan(8));
        if (ps != PageSize) return;
        uint salt1 = BinaryPrimitives.ReadUInt32BigEndian(w.AsSpan(16)), salt2 = BinaryPrimitives.ReadUInt32BigEndian(w.AsSpan(20));
        var pending = new Dictionary<uint, long>();
        for (long off = 32; off + 24 + ps <= w.Length; off += 24 + ps)
        {
            var fh = w.AsSpan((int)off, 24);
            if (BinaryPrimitives.ReadUInt32BigEndian(fh[8..]) != salt1 || BinaryPrimitives.ReadUInt32BigEndian(fh[12..]) != salt2) break;
            uint page = BinaryPrimitives.ReadUInt32BigEndian(fh);
            pending[page] = off + 24;
            // Marco de «commit»: hasta aquí, la transacción está completa.
            if (BinaryPrimitives.ReadUInt32BigEndian(fh[4..]) != 0)
            {
                foreach (var (p, o) in pending) walFrames[p] = o;
                pending.Clear();
            }
        }
    }

    byte[] Page(uint n)
    {
        if (cache.TryGetValue(n, out var p)) return p;
        if (walFrames.TryGetValue(n, out var off)) p = wal.AsSpan((int)off, PageSize).ToArray();
        else { p = readDb((long)(n - 1) * PageSize, PageSize); PagesRead++; }
        if (p.Length < PageSize) throw new InvalidDataException($"página {n} incompleta");
        cache[n] = p;
        return p;
    }

    /// <summary>Trae de una vez las páginas pedidas que están seguidas en el archivo (menos idas y vueltas).</summary>
    void Prefetch(IEnumerable<uint> pages, int gap = 4)
    {
        var need = pages.Where(n => !cache.ContainsKey(n) && !walFrames.ContainsKey(n)).Distinct().OrderBy(n => n).ToList();
        // Junta páginas cercanas (huecos de hasta «gap» páginas) en lecturas de hasta 1 MB.
        var runs = new List<(int i, int j)>();
        for (int i = 0; i < need.Count;)
        {
            int j = i;
            while (j + 1 < need.Count && need[j + 1] - need[j] <= gap && (need[j + 1] - need[i] + 1) * PageSize <= (1 << 20)) j++;
            runs.Add((i, j));
            i = j + 1;
        }
        var readers = new[] { readDb }.Concat(ExtraReaders).ToArray();
        void Fetch(Func<long, int, byte[]> rd, (int i, int j) run)
        {
            uint first = need[run.i], last = need[run.j];
            var buf = rd((long)(first - 1) * PageSize, (int)(last - first + 1) * PageSize);
            lock (cache)
            {
                PagesRead += (int)(last - first + 1);
                for (int k = run.i; k <= run.j; k++)
                {
                    long o = (long)(need[k] - first) * PageSize;
                    if (o + PageSize <= buf.Length) cache[need[k]] = buf.AsSpan((int)o, PageSize).ToArray();
                }
            }
        }
        if (readers.Length == 1 || runs.Count < 8) { foreach (var r in runs) Fetch(readDb, r); return; }
        // Cada conexión se lleva un trozo de la lista y lo pide en orden.
        int next = -1;
        var tasks = readers.Select(rd => Task.Run(() =>
        {
            int k;
            while ((k = Interlocked.Increment(ref next)) < runs.Count) Fetch(rd, runs[k]);
        })).ToArray();
        Task.WaitAll(tasks);
    }

    /// <summary>(nombre, página raíz, sql) de las tablas.</summary>
    public List<(string name, uint root, string sql)> Tables()
    {
        var list = new List<(string, uint, string)>();
        foreach (var rec in Scan(1))
            if (rec.Length >= 5 && rec[0] as string == "table" && rec[1] is string name && rec[3] is long root)
                list.Add((name, (uint)root, rec[4] as string ?? ""));
        return list;
    }

    /// <summary>(nombre, tabla, página raíz, sql) de los índices.</summary>
    public List<(string name, string table, uint root, string sql)> Indexes()
    {
        var list = new List<(string, string, uint, string)>();
        foreach (var rec in Scan(1))
            if (rec.Length >= 5 && rec[0] as string == "index" && rec[1] is string name && rec[2] is string tbl && rec[3] is long root && rec[4] is string sql)
                list.Add((name, tbl, (uint)root, sql));
        return list;
    }

    /// <summary>Recorre todas las filas de una tabla (árbol B de tabla).</summary>
    public IEnumerable<object?[]> Scan(uint root)
    {
        // Por niveles: primero todas las páginas interiores de un nivel y luego todas las hojas, pedidas en
        // orden de archivo y juntando las cercanas (leer de más unas páginas sale más barato que otra petición).
        var level = new List<uint> { root };
        while (level.Count > 0)
        {
            Prefetch(level, ScanGap);
            var next = new List<uint>();
            foreach (uint pn in level)
            {
                var p = Page(pn);
                int hdr = pn == 1 ? 100 : 0;
                byte type = p[hdr];
                int cells = BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(hdr + 3));
                if (type == 0x05)   // interior de tabla
                {
                    for (int c = 0; c < cells; c++)
                    {
                        int ptr = BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(hdr + 12 + c * 2));
                        next.Add(BinaryPrimitives.ReadUInt32BigEndian(p.AsSpan(ptr)));
                    }
                    next.Add(BinaryPrimitives.ReadUInt32BigEndian(p.AsSpan(hdr + 8)));
                }
                else if (type == 0x0D)   // hoja de tabla
                {
                    for (int c = 0; c < cells; c++)
                    {
                        int ptr = BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(hdr + 8 + c * 2));
                        object?[]? rec;
                        try { rec = ReadCell(p, ptr); }
                        catch { rec = null; }
                        if (rec != null) yield return rec;
                    }
                    if (pn != 1) cache.Remove(pn);   // ya leída: no ocupar memoria
                }
                else throw new InvalidDataException($"página {pn}: tipo {type}");
            }
            level = next;
        }
    }

    object?[] ReadCell(byte[] p, int pos)
    {
        long payload = Varint(p, ref pos);
        long rowid = Varint(p, ref pos);
        var r = Record(Payload(p, pos, payload, usable - 35));
        if (r.Length > 0 && r[0] == null) r[0] = rowid;   // INTEGER PRIMARY KEY (Z_PK) se guarda como NULL
        return r;
    }

    /// <summary>Contenido de una celda: parte local y, si no cabe, la cadena de páginas de desbordamiento.</summary>
    byte[] Payload(byte[] p, int pos, long payload, int maxLocal)
    {
        int minLocal = (usable - 12) * 32 / 255 - 23;
        int local;
        if (payload <= maxLocal) local = (int)payload;
        else
        {
            local = minLocal + (int)((payload - minLocal) % (usable - 4));
            if (local > maxLocal) local = minLocal;
        }
        byte[] data;
        if (local == payload) data = p.AsSpan(pos, local).ToArray();
        else
        {
            data = new byte[payload];
            p.AsSpan(pos, local).CopyTo(data);
            uint next = BinaryPrimitives.ReadUInt32BigEndian(p.AsSpan(pos + local));
            int got = local;
            while (next != 0 && got < payload)
            {
                var op = Page(next);
                next = BinaryPrimitives.ReadUInt32BigEndian(op);
                int n = (int)Math.Min(usable - 4, payload - got);
                op.AsSpan(4, n).CopyTo(data.AsSpan(got));
                got += n;
            }
        }
        return data;
    }

    /// <summary>
    /// Recorre un índice devolviendo solo las entradas del rango: <paramref name="cmp"/> dice si una
    /// clave queda por debajo (-1), dentro (0) o por encima (1). Solo baja por las ramas que pueden tenerlas.
    /// </summary>
    public List<object?[]> IndexRange(uint root, Func<object?[], int> cmp)
    {
        var res = new List<object?[]>();
        Walk(root);
        return res;

        void Walk(uint pn)
        {
            var p = Page(pn);
            int hdr = pn == 1 ? 100 : 0;
            byte type = p[hdr];
            int cells = BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(hdr + 3));
            int maxLocal = (usable - 12) * 64 / 255 - 23;
            if (type == 0x0A)   // hoja de índice
            {
                for (int c = 0; c < cells; c++)
                {
                    int ptr = BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(hdr + 8 + c * 2));
                    long len = Varint(p, ref ptr);
                    var key = Record(Payload(p, ptr, len, maxLocal));
                    int k = cmp(key);
                    if (k == 0) res.Add(key); else if (k > 0) break;
                }
                return;
            }
            if (type != 0x02) throw new InvalidDataException($"índice: página {pn} tipo {type}");
            int prev = -1;   // cómo era la clave anterior
            for (int c = 0; c < cells; c++)
            {
                int ptr = BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(hdr + 12 + c * 2));
                uint child = BinaryPrimitives.ReadUInt32BigEndian(p.AsSpan(ptr));
                ptr += 4;
                long len = Varint(p, ref ptr);
                var key = Record(Payload(p, ptr, len, maxLocal));
                int k = cmp(key);
                // El hijo izquierdo guarda claves entre la anterior y esta.
                if (prev <= 0 && k >= 0) Walk(child);
                if (k == 0) res.Add(key);
                if (k > 0) return;
                prev = k;
            }
            Walk(BinaryPrimitives.ReadUInt32BigEndian(p.AsSpan(hdr + 8)));
        }
    }

    /// <summary>Una fila de una tabla por su rowid (búsqueda en el árbol B, unas pocas páginas).</summary>
    public object?[]? Row(uint root, long rowid)
    {
        uint pn = root;
        for (int depth = 0; depth < 20; depth++)
        {
            var p = Page(pn);
            int hdr = pn == 1 ? 100 : 0;
            byte type = p[hdr];
            int cells = BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(hdr + 3));
            if (type == 0x05)
            {
                uint next = BinaryPrimitives.ReadUInt32BigEndian(p.AsSpan(hdr + 8));
                // Búsqueda binaria: primer hijo cuya clave >= rowid.
                int lo = 0, hi = cells - 1;
                while (lo <= hi)
                {
                    int mid = (lo + hi) / 2;
                    int ptr = BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(hdr + 12 + mid * 2));
                    int kp = ptr + 4;
                    long key = Varint(p, ref kp);
                    if (key >= rowid) { next = BinaryPrimitives.ReadUInt32BigEndian(p.AsSpan(ptr)); hi = mid - 1; }
                    else lo = mid + 1;
                }
                pn = next;
                continue;
            }
            if (type != 0x0D) return null;
            for (int c = 0; c < cells; c++)
            {
                int ptr = BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(hdr + 8 + c * 2));
                int q = ptr;
                Varint(p, ref q);
                long id = Varint(p, ref q);
                if (id == rowid) return ReadCell(p, ptr);
            }
            return null;
        }
        return null;
    }

    static object?[] Record(byte[] d)
    {
        int pos = 0;
        long hlen = Varint(d, ref pos);
        var types = new List<long>();
        while (pos < hlen) types.Add(Varint(d, ref pos));
        var vals = new object?[types.Count];
        int o = (int)hlen;
        for (int i = 0; i < types.Count; i++)
        {
            long t = types[i];
            switch (t)
            {
                case 0: vals[i] = null; break;
                case 1: vals[i] = (long)(sbyte)d[o]; o += 1; break;
                case 2: vals[i] = (long)BinaryPrimitives.ReadInt16BigEndian(d.AsSpan(o)); o += 2; break;
                case 3: vals[i] = (long)((d[o] << 16 | d[o + 1] << 8 | d[o + 2]) << 8 >> 8); o += 3; break;
                case 4: vals[i] = (long)BinaryPrimitives.ReadInt32BigEndian(d.AsSpan(o)); o += 4; break;
                case 5: { long v = 0; for (int k = 0; k < 6; k++) v = v << 8 | d[o + k]; vals[i] = v << 16 >> 16; o += 6; break; }
                case 6: vals[i] = BinaryPrimitives.ReadInt64BigEndian(d.AsSpan(o)); o += 8; break;
                case 7: vals[i] = BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64BigEndian(d.AsSpan(o))); o += 8; break;
                case 8: vals[i] = 0L; break;
                case 9: vals[i] = 1L; break;
                default:
                    if (t >= 12)
                    {
                        int len = (int)((t - (t % 2 == 0 ? 12 : 13)) / 2);
                        if (o + len > d.Length) return vals;   // registro truncado: lo que se tenga
                        vals[i] = t % 2 == 0 ? d.AsSpan(o, len).ToArray() : Encoding.UTF8.GetString(d, o, len);
                        o += len;
                    }
                    break;
            }
        }
        return vals;
    }

    static long Varint(byte[] b, ref int pos)
    {
        long v = 0;
        for (int i = 0; i < 8; i++)
        {
            byte x = b[pos++];
            v = v << 7 | (long)(x & 0x7f);
            if ((x & 0x80) == 0) return v;
        }
        return v << 8 | b[pos++];
    }

    /// <summary>Nombres de columna en orden, a partir del CREATE TABLE.</summary>
    public static List<string> Columns(string sql)
    {
        int a = sql.IndexOf('('), b = sql.LastIndexOf(')');
        var cols = new List<string>();
        if (a < 0 || b <= a) return cols;
        int depth = 0, start = a + 1;
        for (int i = a + 1; i <= b; i++)
        {
            char ch = sql[i];
            if (ch == '(') depth++;
            else if (ch == ')' && depth > 0) depth--;
            else if ((ch == ',' && depth == 0) || i == b)
            {
                var part = sql[start..i].Trim();
                start = i + 1;
                var name = part.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim('"', '`', '[', ']') ?? "";
                if (name.Length == 0 || name.ToUpperInvariant() is "PRIMARY" or "UNIQUE" or "CHECK" or "FOREIGN" or "CONSTRAINT") continue;
                cols.Add(name);
            }
        }
        return cols;
    }
}
