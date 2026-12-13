using ImageMagick;

namespace IPhoneFotos;

/// <summary>HEIC → JPG y miniaturas de respaldo (Magick.NET trae libheif: no depende de los códecs de Windows).</summary>
public static class Imaging
{
    static bool IsHeif(string path) =>
        Path.GetExtension(path).ToUpperInvariant() is ".HEIC" or ".HEIF";

    static void Orient(MagickImage img, string src)
    {
        if (IsHeif(src))
        {
            // libheif ya entrega la imagen girada: solo hay que dejar la etiqueta EXIF a «normal».
            img.Orientation = ImageMagick.Orientation.TopLeft;
            var exif = img.GetExifProfile();
            if (exif != null) { exif.SetValue(ExifTag.Orientation, (ushort)1); img.SetProfile(exif); }
        }
        else img.AutoOrient();
    }

    /// <summary>
    /// Orientación (valores EXIF 1-8) leída de la cabecera: EXIF en JPEG, caja «irot» en HEIC.
    /// 0 si no se encuentra.
    /// </summary>
    public static int ReadOrientation(byte[] b, string ext)
    {
        int n = Math.Min(b.Length, 256 * 1024);
        if (ext is ".HEIC" or ".HEIF")
        {
            // irot: [tamaño 4][«irot» 4][ángulo 1] en sentido antihorario ×90°.
            for (int i = 4; i + 5 <= n; i++)
                if (b[i] == 'i' && b[i + 1] == 'r' && b[i + 2] == 'o' && b[i + 3] == 't' && b[i - 1] == 9)
                    return (b[i + 4] & 3) switch { 1 => 8, 2 => 3, 3 => 6, _ => 1 };
            return 1;
        }
        if (ext is ".JPG" or ".JPEG")
        {
            for (int i = 2; i + 14 < n; i++)
            {
                if (b[i] != 'E' || b[i + 1] != 'x' || b[i + 2] != 'i' || b[i + 3] != 'f' || b[i + 4] != 0 || b[i + 5] != 0) continue;
                int t = i + 6; bool le = b[t] == 'I';
                int U16(int p) => p + 2 > n ? -1 : le ? b[p] | b[p + 1] << 8 : b[p] << 8 | b[p + 1];
                long U32(int p) => p + 4 > n ? -1 : le ? (uint)(b[p] | b[p + 1] << 8 | b[p + 2] << 16 | b[p + 3] << 24) : (uint)(b[p] << 24 | b[p + 1] << 16 | b[p + 2] << 8 | b[p + 3]);
                long off = U32(t + 4);
                if (off < 8 || t + off + 2 > n) return 0;
                int ifd = (int)(t + off), cnt = U16(ifd);
                for (int k = 0; k < cnt; k++)
                {
                    int e = ifd + 2 + k * 12;
                    if (e + 12 > n) break;
                    if (U16(e) == 0x0112) { int o = U16(e + 8); return o is >= 1 and <= 8 ? o : 1; }
                }
                return 1;
            }
            return 1;
        }
        return 1;
    }

    public static void ToJpeg(string src, string dst, int quality, int maxSide)
    {
        using var img = new MagickImage(src);
        Orient(img, src);
        if (maxSide > 0 && (img.Width > maxSide || img.Height > maxSide))
            img.Resize(new MagickGeometry((uint)maxSide, (uint)maxSide));
        img.Quality = (uint)quality;
        img.Format = MagickFormat.Jpeg;
        var tmp = dst + ".tmp";
        img.Write(tmp, MagickFormat.Jpeg);
        File.Move(tmp, dst, true);
    }

    public static void Thumbnail(string src, string dst, int size)
    {
        var rs = new MagickReadSettings();
        // JPEG: decodificar ya reducido (mucho más rápido que abrir los 12 MP).
        rs.SetDefine(MagickFormat.Jpeg, "size", $"{size * 2}x{size * 2}");
        using var img = new MagickImage(src, rs);
        Orient(img, src);
        img.Thumbnail(new MagickGeometry((uint)size, (uint)size));
        img.Strip();
        img.Quality = 82;
        var tmp = dst + ".tmp";
        img.Write(tmp, MagickFormat.Jpeg);
        File.Move(tmp, dst, true);
    }
}
