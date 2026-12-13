using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace IPhoneFotos;

/// <summary>
/// Miniaturas de archivos del PC (Fotos de iCloud) con el mismo motor que el Explorador.
/// Para los archivos que siguen en la nube, iCloud da la miniatura sin bajar la foto entera.
/// Varios hilos STA; primero lo que está en pantalla, luego lo que viene justo después.
/// </summary>
public sealed class ShellThumbs : IDisposable
{
    readonly object gate = new();
    List<(string id, string path)> visible = new(), ahead = new();
    readonly HashSet<string> busy = new(), failed = new();
    readonly List<Thread> threads = new();
    readonly AutoResetEvent wake = new(false);
    volatile bool stopping;

    /// <summary>Miniaturas terminadas (id, ok): las recoge el hilo principal del servicio.</summary>
    public readonly ConcurrentQueue<(string id, bool ok)> Done = new();
    public event Action? Finished;

    public ShellThumbs(int workers = 3)
    {
        for (int i = 0; i < workers; i++)
        {
            var t = new Thread(Work) { IsBackground = true, Name = "miniaturas iCloud " + i };
            t.SetApartmentState(ApartmentState.STA);
            threads.Add(t);
            t.Start();
        }
    }

    public static string PathFor(string id) => Path.Combine(Store.Thumbs, id + "_hq.jpg");

    public void Want(List<(string id, string path)> vis, List<(string id, string path)> next)
    {
        lock (gate) { visible = vis; ahead = next; }
        wake.Set();
    }

    (string id, string path)? Next()
    {
        lock (gate)
        {
            foreach (var list in new[] { visible, ahead })
                for (int i = 0; i < list.Count; i++)
                {
                    var x = list[i];
                    if (busy.Contains(x.id) || failed.Contains(x.id) || File.Exists(PathFor(x.id))) { list.RemoveAt(i--); continue; }
                    list.RemoveAt(i);
                    busy.Add(x.id);
                    return x;
                }
            return null;
        }
    }

    void Work()
    {
        while (!stopping)
        {
            var job = Next();
            if (job == null) { wake.WaitOne(1000); continue; }
            var (id, path) = job.Value;
            bool ok = false;
            try { ok = Make(path, PathFor(id), 400); }
            catch (Exception ex) { Store.Log($"miniatura iCloud {Path.GetFileName(path)}: {ex.Message}"); }
            lock (gate) { busy.Remove(id); if (!ok) failed.Add(id); }
            Done.Enqueue((id, ok));
            Finished?.Invoke();
            wake.Set();   // por si otro hilo espera trabajo
        }
    }

    static bool Make(string src, string dst, int size)
    {
        SHCreateItemFromParsingName(src, IntPtr.Zero, typeof(IShellItemImageFactory).GUID, out var factory);
        try
        {
            // Solo miniatura (nunca el icono genérico del tipo de archivo).
            int hr = factory.GetImage(new SIZE { cx = size, cy = size }, SIIGBF_THUMBNAILONLY | SIIGBF_BIGGERSIZEOK, out var hbm);
            if (hr != 0 || hbm == IntPtr.Zero) return false;
            try
            {
                using var bmp = Image.FromHbitmap(hbm);
                var tmp = dst + ".tmp";
                var enc = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
                using (var p = new EncoderParameters(1))
                {
                    p.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 86L);
                    bmp.Save(tmp, enc, p);
                }
                File.Move(tmp, dst, true);
                return true;
            }
            finally { DeleteObject(hbm); }
        }
        finally { Marshal.ReleaseComObject(factory); }
    }

    public void Dispose() { stopping = true; wake.Set(); }

    const int SIIGBF_BIGGERSIZEOK = 0x1, SIIGBF_THUMBNAILONLY = 0x8;

    [StructLayout(LayoutKind.Sequential)] struct SIZE { public int cx, cy; }

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(SIZE size, int flags, out IntPtr phbm);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    static extern void SHCreateItemFromParsingName(string path, IntPtr pbc, [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory ppv);

    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr h);
}
