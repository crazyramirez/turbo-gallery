using System.Collections.Concurrent;
using IPhoneFotos.Apple;

namespace IPhoneFotos;

/// <summary>
/// Miniaturas por el canal directo, con varias conexiones AFC en paralelo (cada lectura es
/// sobre todo espera): primero lo que está en pantalla (del centro hacia fuera), luego lo que
/// viene en la dirección en que se mueve el usuario y, sin nada pendiente, el resto.
/// </summary>
public sealed class AfcThumbs : IDisposable
{
    public sealed record Job(string Id, string Folder, string DcimName, string SrcPath, bool Photo, long Size, string Ext, string? ThumbPath = null);

    readonly Usbmux.Device device;
    readonly object gate = new();
    List<Job> visible = new(), ahead = new(), background = new();
    readonly HashSet<string> busy = new();
    readonly List<Thread> threads = new();
    readonly SemaphoreSlim signal = new(0, int.MaxValue);
    volatile bool stopping;

    public readonly ConcurrentQueue<(string id, bool ok)> Done = new();
    public event Action? Finished;

    public AfcThumbs(Usbmux.Device device, int workers = 3)
    {
        this.device = device;
        for (int i = 0; i < workers; i++)
        {
            var t = new Thread(Work) { IsBackground = true, Name = "miniaturas iPhone " + i };
            threads.Add(t);
            t.Start();
        }
    }

    public void Want(List<Job> vis, List<Job> next, List<Job>? bg = null)
    {
        lock (gate) { visible = vis; ahead = next; if (bg != null) background = bg; }
        signal.Release(threads.Count);
    }

    public bool Idle { get { lock (gate) return visible.Count == 0 && ahead.Count == 0 && background.Count == 0 && busy.Count == 0; } }

    Job? Next()
    {
        lock (gate)
        {
            foreach (var list in new[] { visible, ahead, background })
                while (list.Count > 0)
                {
                    var x = list[0];
                    list.RemoveAt(0);
                    if (busy.Contains(x.Id) || File.Exists(HqPath(x.Id))) continue;
                    busy.Add(x.Id);
                    return x;
                }
            return null;
        }
    }

    static string HqPath(string id) => Path.Combine(Store.Thumbs, id + "_hq.jpg");

    void Work()
    {
        Afc? afc = null;
        while (!stopping)
        {
            var job = Next();
            if (job == null) { signal.Wait(1000); continue; }
            bool ok = false;
            for (int attempt = 0; attempt < 2 && !stopping; attempt++)
            {
                try
                {
                    afc ??= Open();
                    ok = Make(afc, job);
                    break;
                }
                catch (Exception ex) when (ex is IOException && ex is not AfcException)
                {
                    // Túnel roto (o iPhone desenchufado): se reabre una vez.
                    try { afc?.Dispose(); } catch { }
                    afc = null;
                    if (attempt == 1) Store.Log($"miniatura {job.DcimName}: {ex.Message}");
                }
                catch (Exception ex)
                {
                    Store.Log($"miniatura {job.DcimName}: {ex.Message}");
                    break;
                }
            }
            lock (gate) busy.Remove(job.Id);
            Done.Enqueue((job.Id, ok));
            Finished?.Invoke();
        }
        try { afc?.Dispose(); } catch { }
    }

    Afc Open()
    {
        var (a, _, _, _) = DeviceService.OpenAfc(device);
        return a ?? throw new IOException("sin emparejamiento");
    }

    /// <summary>
    /// La miniatura que guarda el propio iPhone (/PhotoData/Thumbnails/V2/…/5005.JPG): ya girada y con
    /// las ediciones. Si no existe, se genera a partir del original.
    /// </summary>
    static bool Make(Afc afc, Job j)
    {
        var path = Path.Combine(Store.Thumbs, j.Id + ".jpg");
        byte[]? data = null;
        try { data = afc.ReadRange(j.ThumbPath ?? $"/PhotoData/Thumbnails/V2/DCIM/{j.Folder}/{j.DcimName}/5005.JPG", 0, 4 << 20); }
        catch (AfcException) { }
        if (data != null && data.Length > 200 && data[0] == 0xFF && data[1] == 0xD8)
        {
            File.WriteAllBytes(path + ".tmp", data);
            File.Move(path + ".tmp", path, true);
        }
        else if (j.Photo && j.Size < 40_000_000)
        {
            var tmp = Path.Combine(Store.Preview, j.Id + "_t" + j.Ext);
            try
            {
                File.WriteAllBytes(tmp, afc.ReadRange(j.SrcPath, 0, (int)j.Size));
                Imaging.Thumbnail(tmp, path, 480);
            }
            finally { try { File.Delete(tmp); } catch { } }
        }
        else return false;
        File.Copy(path, HqPath(j.Id), true);
        return true;
    }

    public void Dispose()
    {
        stopping = true;
        signal.Release(threads.Count);
    }
}
