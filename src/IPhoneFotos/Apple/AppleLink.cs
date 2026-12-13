using System.Buffers.Binary;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace IPhoneFotos.Apple;

/// <summary>
/// Canal directo con el iPhone a través del servicio de Apple (usbmuxd, puerto 27015)
/// que instala iTunes / Dispositivos Apple. Usa el emparejamiento que crea «Confiar».
/// </summary>
public static class Usbmux
{
    public sealed record Device(int Id, string Udid);

    static Socket Open()
    {
        if (!OperatingSystem.IsWindows())
        {
            // macOS (y Linux): usbmuxd escucha en un socket local.
            var u = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            u.Connect(new UnixDomainSocketEndPoint("/var/run/usbmuxd"));
            return u;
        }
        var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        s.Connect("127.0.0.1", 27015);
        return s;
    }

    static Dictionary<string, object> Exchange(NetworkStream ns, Dictionary<string, object> msg, int tag = 1)
    {
        var body = Plist.Write(msg);
        var hdr = new byte[16];
        BinaryPrimitives.WriteInt32LittleEndian(hdr, 16 + body.Length);
        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(4), 1);   // versión plist
        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(8), 8);   // mensaje plist
        BinaryPrimitives.WriteInt32LittleEndian(hdr.AsSpan(12), tag);
        ns.Write(hdr);
        ns.Write(body);
        ns.ReadExactly(hdr);
        int len = BinaryPrimitives.ReadInt32LittleEndian(hdr) - 16;
        var resp = new byte[len];
        ns.ReadExactly(resp);
        return Plist.Read(resp);
    }

    static Dictionary<string, object> Msg(string type, params (string, object)[] extra)
    {
        var d = new Dictionary<string, object> { ["MessageType"] = type, ["ClientVersionString"] = "iPhoneFotos", ["ProgName"] = "iPhoneFotos" };
        foreach (var (k, v) in extra) d[k] = v;
        return d;
    }

    public static bool Available()
    {
        try { using var s = Open(); return true; } catch { return false; }
    }

    public static List<Device> ListDevices()
    {
        using var s = Open();
        using var ns = new NetworkStream(s, true);
        ns.ReadTimeout = 5000;
        var r = Exchange(ns, Msg("ListDevices"));
        var list = new List<Device>();
        if (r.TryGetValue("DeviceList", out var dl) && dl is List<object> arr)
            foreach (var x in arr.OfType<Dictionary<string, object>>())
                if (x.TryGetValue("Properties", out var p) && p is Dictionary<string, object> props
                    && (props.GetValueOrDefault("ConnectionType") as string) == "USB")
                    list.Add(new Device(Convert.ToInt32(props["DeviceID"]), props.GetValueOrDefault("SerialNumber") as string ?? ""));
        return list;
    }

    /// <summary>Túnel TCP a un puerto del iPhone.</summary>
    public static NetworkStream Connect(int deviceId, int port)
    {
        var s = Open();
        var ns = new NetworkStream(s, true);
        ns.ReadTimeout = 10000;
        var r = Exchange(ns, Msg("Connect", ("DeviceID", deviceId), ("PortNumber", (int)BinaryPrimitives.ReverseEndianness((ushort)port))));
        long code = r.TryGetValue("Number", out var n) ? Convert.ToInt64(n) : -1;
        if (code != 0) { ns.Dispose(); throw new IOException($"usbmux connect {port}: {code}"); }
        ns.ReadTimeout = 20000;
        ns.WriteTimeout = 20000;
        return ns;
    }

    public static Dictionary<string, object>? ReadPairRecord(string udid)
    {
        var file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Apple", "Lockdown", udid + ".plist");
        try { if (File.Exists(file)) return Plist.Read(File.ReadAllBytes(file)); } catch { }
        try
        {
            using var s = Open();
            using var ns = new NetworkStream(s, true);
            ns.ReadTimeout = 5000;
            var r = Exchange(ns, Msg("ReadPairRecord", ("PairRecordID", udid)));
            if (r.TryGetValue("PairRecordData", out var d) && d is byte[] b) return Plist.Read(b);
        }
        catch { }
        return null;
    }
}

/// <summary>lockdownd (puerto 62078): datos del iPhone y arranque de servicios.</summary>
public sealed class Lockdown : IDisposable
{
    readonly int deviceId;
    Stream stream;
    readonly Dictionary<string, object> pair;

    Lockdown(int deviceId, Stream stream, Dictionary<string, object> pair) { this.deviceId = deviceId; this.stream = stream; this.pair = pair; }

    /// <summary>Abre sesión con el emparejamiento guardado. Null si no hay «Confiar» en este PC.</summary>
    public static Lockdown? Open(Usbmux.Device dev)
    {
        var pair = Usbmux.ReadPairRecord(dev.Udid);
        if (pair == null) return null;
        var ns = Usbmux.Connect(dev.Id, 62078);
        var ld = new Lockdown(dev.Id, ns, pair);
        try
        {
            var q = ld.Request(new() { ["Request"] = "QueryType" });
            if ((q.GetValueOrDefault("Type") as string) != "com.apple.mobile.lockdown") throw new IOException("lockdown: tipo inesperado");
            var r = ld.Request(new()
            {
                ["Request"] = "StartSession",
                ["HostID"] = pair["HostID"],
                ["SystemBUID"] = pair.GetValueOrDefault("SystemBUID") ?? "",
            });
            if (r.TryGetValue("Error", out var err)) throw new IOException("lockdown: " + err);
            if (r.GetValueOrDefault("EnableSessionSSL") is true) ld.stream = Tls(ns, pair);
            return ld;
        }
        catch { ld.Dispose(); throw; }
    }

    static SslStream Tls(Stream inner, Dictionary<string, object> pair)
    {
        var cert = Encoding.ASCII.GetString((byte[])pair["HostCertificate"]);
        var key = Encoding.ASCII.GetString((byte[])pair["HostPrivateKey"]);
        using var pem = X509Certificate2.CreateFromPem(cert, key);
        // SChannel necesita la clave en un contenedor: se reimporta como PKCS#12.
        var client = X509CertificateLoader.LoadPkcs12(pem.Export(X509ContentType.Pkcs12), null);
        var ssl = new SslStream(inner, false, (_, _, _, _) => true, (_, _, _, _, _) => client);
        ssl.AuthenticateAsClient(new SslClientAuthenticationOptions
        {
            TargetHost = "iPhone",
            ClientCertificates = new X509CertificateCollection { client },
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
        });
        return ssl;
    }

    public Dictionary<string, object> Request(Dictionary<string, object> msg)
    {
        msg["Label"] = "iPhoneFotos";
        var body = Plist.Write(msg);
        var len = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, body.Length);
        stream.Write(len);
        stream.Write(body);
        stream.Flush();
        stream.ReadExactly(len);
        var resp = new byte[BinaryPrimitives.ReadInt32BigEndian(len)];
        stream.ReadExactly(resp);
        return Plist.Read(resp);
    }

    public object? GetValue(string? domain, string key)
    {
        var req = new Dictionary<string, object> { ["Request"] = "GetValue", ["Key"] = key };
        if (domain != null) req["Domain"] = domain;
        return Request(req).GetValueOrDefault("Value");
    }

    public string? GetString(string key)
    {
        var r = Request(new() { ["Request"] = "GetValue", ["Key"] = key });
        return r.GetValueOrDefault("Value") as string;
    }

    /// <summary>Arranca un servicio y devuelve el túnel ya abierto (con TLS si el servicio lo pide).</summary>
    public Stream StartService(string name)
    {
        var r = Request(new() { ["Request"] = "StartService", ["Service"] = name });
        if (r.TryGetValue("Error", out var err)) throw new IOException($"{name}: {err}");
        int port = Convert.ToInt32(r["Port"]);
        var ns = Usbmux.Connect(deviceId, port);
        return r.GetValueOrDefault("EnableServiceSSL") is true ? Tls(ns, pair) : ns;
    }

    public void Dispose()
    {
        try { stream.Dispose(); } catch { }
    }
}

/// <summary>Apple File Conduit: la carpeta Media del iPhone (DCIM, PhotoData…), con lecturas parciales.</summary>
public sealed class Afc : IDisposable
{
    const ulong OpStatus = 1, OpData = 2, OpReadDir = 3, OpGetFileInfo = 0x0A, OpFileOpen = 0x0D, OpFileOpenRes = 0x0E,
        OpFileRead = 0x0F, OpFileSeek = 0x11, OpFileClose = 0x14;
    static readonly byte[] Magic = "CFA6LPAA"u8.ToArray();

    readonly Stream s;
    ulong packet;
    readonly byte[] hdr = new byte[40];
    public const int MaxChunk = 1 << 20;

    public Afc(Stream s) { this.s = s; }

    (ulong op, byte[] payload) Call(ulong op, byte[] header, byte[]? data = null)
    {
        int dlen = data?.Length ?? 0;
        Magic.CopyTo(hdr, 0);
        BinaryPrimitives.WriteUInt64LittleEndian(hdr.AsSpan(8), (ulong)(40 + header.Length + dlen));
        BinaryPrimitives.WriteUInt64LittleEndian(hdr.AsSpan(16), (ulong)(40 + header.Length));
        BinaryPrimitives.WriteUInt64LittleEndian(hdr.AsSpan(24), packet++);
        BinaryPrimitives.WriteUInt64LittleEndian(hdr.AsSpan(32), op);
        s.Write(hdr);
        if (header.Length > 0) s.Write(header);
        if (dlen > 0) s.Write(data!);
        s.Flush();

        s.ReadExactly(hdr);
        if (!hdr.AsSpan(0, 8).SequenceEqual(Magic)) throw new IOException("AFC: respuesta no válida");
        long total = (long)BinaryPrimitives.ReadUInt64LittleEndian(hdr.AsSpan(8));
        ulong rop = BinaryPrimitives.ReadUInt64LittleEndian(hdr.AsSpan(32));
        var payload = new byte[total - 40];
        s.ReadExactly(payload);
        if (rop == OpStatus)
        {
            ulong code = payload.Length >= 8 ? BinaryPrimitives.ReadUInt64LittleEndian(payload) : 0;
            if (code != 0) throw new AfcException(code);
        }
        return (rop, payload);
    }

    static byte[] PathBytes(string path) { var b = Encoding.UTF8.GetBytes(path); Array.Resize(ref b, b.Length + 1); return b; }

    static List<string> Strings(byte[] p)
    {
        var list = new List<string>();
        int start = 0;
        for (int i = 0; i < p.Length; i++)
            if (p[i] == 0) { if (i > start) list.Add(Encoding.UTF8.GetString(p, start, i - start)); start = i + 1; }
        return list;
    }

    public List<string> ReadDir(string path) => Strings(Call(OpReadDir, PathBytes(path)).payload).Where(n => n != "." && n != "..").ToList();

    public Dictionary<string, string> Info(string path)
    {
        var l = Strings(Call(OpGetFileInfo, PathBytes(path)).payload);
        var d = new Dictionary<string, string>();
        for (int i = 0; i + 1 < l.Count; i += 2) d[l[i]] = l[i + 1];
        return d;
    }

    public ulong Open(string path)
    {
        var p = PathBytes(path);
        var h = new byte[8 + p.Length];
        BinaryPrimitives.WriteUInt64LittleEndian(h, 1);   // solo lectura
        p.CopyTo(h, 8);
        var (op, payload) = Call(OpFileOpen, h);
        if (op != OpFileOpenRes || payload.Length < 8) throw new IOException("AFC: no se pudo abrir " + path);
        return BinaryPrimitives.ReadUInt64LittleEndian(payload);
    }

    /// <summary>Lee hasta <paramref name="count"/> bytes (máx. 1 MB por petición).</summary>
    public int Read(ulong handle, byte[] buf, int offset, int count)
    {
        var h = new byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(h, handle);
        BinaryPrimitives.WriteUInt64LittleEndian(h.AsSpan(8), (ulong)Math.Min(count, MaxChunk));
        var (_, payload) = Call(OpFileRead, h);
        payload.CopyTo(buf, offset);
        return payload.Length;
    }

    public void Seek(ulong handle, long pos)
    {
        var h = new byte[24];
        BinaryPrimitives.WriteUInt64LittleEndian(h, handle);
        BinaryPrimitives.WriteUInt64LittleEndian(h.AsSpan(8), 0);   // SEEK_SET
        BinaryPrimitives.WriteInt64LittleEndian(h.AsSpan(16), pos);
        Call(OpFileSeek, h);
    }

    public void Close(ulong handle)
    {
        var h = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(h, handle);
        try { Call(OpFileClose, h); } catch (AfcException) { }
    }

    /// <summary>Lee de un archivo ya abierto: <paramref name="len"/> bytes desde <paramref name="pos"/>.</summary>
    public byte[] ReadAt(ulong handle, long pos, int len)
    {
        Seek(handle, pos);
        var buf = new byte[len];
        int got = 0;
        while (got < len) { int n = Read(handle, buf, got, len - got); if (n <= 0) break; got += n; }
        if (got < len) Array.Resize(ref buf, got);
        return buf;
    }

    /// <summary>Lee <paramref name="len"/> bytes desde <paramref name="pos"/> (o hasta el final).</summary>
    public byte[] ReadRange(string path, long pos, int len)
    {
        ulong h = Open(path);
        try
        {
            if (pos > 0) Seek(h, pos);
            var buf = new byte[len];
            int got = 0;
            while (got < len) { int n = Read(h, buf, got, len - got); if (n <= 0) break; got += n; }
            if (got < len) Array.Resize(ref buf, got);
            return buf;
        }
        finally { Close(h); }
    }

    public void Dispose() { try { s.Dispose(); } catch { } }
}

public sealed class AfcException(ulong code) : IOException($"AFC error {code}")
{
    public ulong Code { get; } = code;
    public bool NotFound => Code == 8;
}
