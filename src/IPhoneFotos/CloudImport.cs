using System.IO.Compression;
using System.Text;
using ImageMagick;

namespace IPhoneFotos;

/// <summary>
/// Coloca lo descargado de iCloud.com en la carpeta de destino igual que lo del iPhone:
/// por fecha de captura (EXIF o metadatos del vídeo), sin duplicar y con la fecha en el archivo.
/// iCloud.com baja una foto suelta o, si son varias, un .zip.
/// </summary>
public static class CloudImport
{
    static readonly HashSet<string> Media = new(StringComparer.OrdinalIgnoreCase)
        { ".HEIC", ".HEIF", ".JPG", ".JPEG", ".PNG", ".DNG", ".GIF", ".TIF", ".TIFF", ".WEBP", ".MOV", ".MP4", ".M4V", ".3GP", ".AVI" };

    public sealed record Result(int Saved, int Skipped, string? Last, List<string> Errors);

    public static Result Process(string downloaded, DownloadOptions o)
    {
        int saved = 0, skipped = 0;
        string? last = null;
        var errors = new List<string>();
        var files = new List<string>();
        string? tmpDir = null;
        try
        {
            if (Path.GetExtension(downloaded).Equals(".zip", StringComparison.OrdinalIgnoreCase))
            {
                tmpDir = Path.Combine(Path.GetDirectoryName(downloaded)!, Path.GetFileNameWithoutExtension(downloaded) + "_" + Guid.NewGuid().ToString("N")[..6]);
                ZipFile.ExtractToDirectory(downloaded, tmpDir);
                files.AddRange(Directory.EnumerateFiles(tmpDir, "*", SearchOption.AllDirectories).Where(f => Media.Contains(Path.GetExtension(f))));
            }
            else files.Add(downloaded);

            foreach (var f in files)
            {
                try
                {
                    var (dest, isNew) = Place(f, o);
                    if (isNew) saved++; else skipped++;
                    last = dest;
                }
                catch (Exception ex)
                {
                    errors.Add($"{Path.GetFileName(f)}: {ex.Message}");
                    Store.Log($"iCloud colocar {f}: {ex}");
                }
            }
        }
        catch (Exception ex)
        {
            errors.Add(ex.Message);
            Store.Log($"iCloud descarga {downloaded}: {ex}");
        }
        finally
        {
            try { if (tmpDir != null) Directory.Delete(tmpDir, true); } catch { }
            try { if (File.Exists(downloaded)) File.Delete(downloaded); } catch { }
        }
        return new Result(saved, skipped, last, errors);
    }

    static (string dest, bool isNew) Place(string src, DownloadOptions o)
    {
        var date = CaptureDate(src) ?? File.GetLastWriteTime(src);
        var dir = DeviceService.DestDir(o, date);
        Directory.CreateDirectory(dir);
        var name = Path.GetFileName(src);
        string baseName = o.Naming == "date" ? date.ToString("yyyy-MM-dd HH.mm.ss") : Path.GetFileNameWithoutExtension(name);
        string ext = o.Naming == "date" ? Path.GetExtension(name).ToLowerInvariant() : Path.GetExtension(name);
        var target = Path.Combine(dir, baseName + ext);
        long size = new FileInfo(src).Length;
        bool isNew = true;
        if (File.Exists(target) && new FileInfo(target).Length == size) isNew = false;   // ya estaba
        else
        {
            if (File.Exists(target)) target = DeviceService.Unique(target);
            File.Move(src, target);
        }
        DeviceService.SetTimes(target, date);
        var final = target;

        bool heic = ext.Equals(".heic", StringComparison.OrdinalIgnoreCase) || ext.Equals(".heif", StringComparison.OrdinalIgnoreCase);
        if (isNew && heic && o.Heic != "keep")
        {
            var jpg = Path.ChangeExtension(target, o.Naming == "date" ? ".jpg" : ".JPG");
            if (File.Exists(jpg)) jpg = DeviceService.Unique(jpg);
            Imaging.ToJpeg(target, jpg, 93, 0);
            DeviceService.SetTimes(jpg, date);
            if (o.Heic == "jpg") { File.Delete(target); final = jpg; }
        }
        return (final, isNew);
    }

    /// <summary>Fecha de captura: EXIF en fotos, cabecera «mvhd» en vídeos MOV/MP4.</summary>
    public static DateTime? CaptureDate(string path)
    {
        var ext = Path.GetExtension(path).ToUpperInvariant();
        try
        {
            if (ext is ".MOV" or ".MP4" or ".M4V" or ".3GP") return VideoDate(path);
            using var img = new MagickImage();
            img.Ping(path);
            var exif = img.GetExifProfile();
            var v = exif?.GetValue(ExifTag.DateTimeOriginal)?.Value ?? exif?.GetValue(ExifTag.DateTime)?.Value;
            if (v != null && DateTime.TryParseExact(v.Trim('\0', ' '), "yyyy:MM:dd HH:mm:ss", null, System.Globalization.DateTimeStyles.AssumeLocal, out var d))
                return d;
        }
        catch (Exception ex) { Store.Log($"fecha {Path.GetFileName(path)}: {ex.Message}"); }
        return null;
    }

    static DateTime? VideoDate(string path)
    {
        using var fs = File.OpenRead(path);
        var h = new byte[16];
        long pos = 0;
        while (pos + 8 <= fs.Length)
        {
            fs.Position = pos;
            if (fs.Read(h, 0, 8) < 8) break;
            long size = (uint)(h[0] << 24 | h[1] << 16 | h[2] << 8 | h[3]);
            string type = Encoding.ASCII.GetString(h, 4, 4);
            int hdr = 8;
            if (size == 1) { fs.Read(h, 8, 8); size = (long)BigEndian(h, 8, 8); hdr = 16; }
            else if (size == 0) size = fs.Length - pos;
            if (size < hdr) break;
            if (type == "moov")
            {
                var moov = new byte[Math.Min(size - hdr, 8 << 20)];
                fs.Position = pos + hdr;
                fs.ReadExactly(moov);
                for (int i = 0; i + 24 < moov.Length; i++)
                {
                    if (moov[i] != 'm' || moov[i + 1] != 'v' || moov[i + 2] != 'h' || moov[i + 3] != 'd') continue;
                    int ver = moov[i + 4];
                    ulong secs = ver == 1 ? BigEndian(moov, i + 8, 8) : BigEndian(moov, i + 8, 4);
                    if (secs == 0) return null;
                    var utc = new DateTime(1904, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(secs);
                    return utc.Year > 2000 ? utc.ToLocalTime() : null;
                }
                return null;
            }
            pos += size;
        }
        return null;
    }

    static ulong BigEndian(byte[] b, int o, int n)
    {
        ulong v = 0;
        for (int i = 0; i < n; i++) v = v << 8 | b[o + i];
        return v;
    }
}
