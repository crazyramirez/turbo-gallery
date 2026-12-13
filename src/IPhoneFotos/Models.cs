using System.Text.Json.Serialization;
using MediaDevices;

namespace IPhoneFotos;

/// <summary>Una foto o vídeo del carrete (nombres cortos: viaja a la interfaz y a la caché).</summary>
public sealed class MediaItem
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("f")] public string Folder { get; set; } = "";
    [JsonPropertyName("n")] public string Name { get; set; } = "";
    [JsonPropertyName("s")] public long Size { get; set; }
    /// <summary>Fecha de captura, milisegundos Unix.</summary>
    [JsonPropertyName("t")] public long T { get; set; }
    /// <summary>'p' foto, 'v' vídeo.</summary>
    [JsonPropertyName("k")] public string Kind { get; set; } = "p";
    [JsonPropertyName("sh")] public bool Shot { get; set; }
    [JsonPropertyName("ed")] public bool Edited { get; set; }
    [JsonPropertyName("lv")] public string? LiveId { get; set; }
    [JsonPropertyName("ls")] public long LiveSize { get; set; }
    /// <summary>Vídeo que acompaña a una Live Photo (no se muestra suelto).</summary>
    [JsonPropertyName("c")] public bool Companion { get; set; }
    /// <summary>Foto editada: id y tamaño de la original sin retoques (oculta en la lista).</summary>
    [JsonPropertyName("og")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? OrigId { get; set; }
    [JsonPropertyName("os")] public long OrigSize { get; set; }
    [JsonPropertyName("th")] public bool Th { get; set; }
    [JsonPropertyName("dl")] public bool Dl { get; set; }
    [JsonPropertyName("hq")] public bool Hq { get; set; }
    /// <summary>Orientación EXIF (1-8) de la foto; 0 = aún no se sabe. La miniatura del iPhone viene sin girar.</summary>
    [JsonPropertyName("o")] public int O { get; set; }
    /// <summary>Marcada con el corazón (Favoritas) en la app Fotos del iPhone.</summary>
    [JsonPropertyName("fv")] public bool Fav { get; set; }

    /// <summary>Solo en iCloud (fototeca del iPhone): miniatura de 360×480 que guarda el iPhone.</summary>
    [JsonPropertyName("tp")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ThumbPath { get; set; }
    /// <summary>Solo en iCloud: carpeta/archivo que tendría en /DCIM (para no repetirla si está en el iPhone).</summary>
    [JsonPropertyName("cg")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? CloudGuid { get; set; }
    [JsonPropertyName("ck")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? CloudKey { get; set; }

    /// <summary>Origen: null = iPhone, "c" = Fotos de iCloud (carpeta del PC), "ic" = solo en iCloud (fototeca del iPhone).</summary>
    [JsonPropertyName("src")][JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Src { get; set; }
    /// <summary>Ruta en disco (solo iCloud).</summary>
    [JsonIgnore] public string? LocalPath { get; set; }
    [JsonIgnore] public MediaFileInfo? File { get; set; }
    /// <summary>Ruta en el iPhone por el canal directo (AFC), p. ej. /DCIM/127APPLE/IMG_7877.HEIC.</summary>
    [JsonIgnore] public string? AfcPath { get; set; }
    [JsonIgnore] public DateTime Date => DateTimeOffset.FromUnixTimeMilliseconds(T).LocalDateTime;
    [JsonIgnore] public string Ext => Path.GetExtension(Name).ToUpperInvariant();
    [JsonIgnore] public bool IsHeic => Ext is ".HEIC" or ".HEIF";
}

public sealed class DeviceInfo
{
    public string Name { get; set; } = "";
    public string Model { get; set; } = "";
    public long? LastSync { get; set; }
    public long FirstSeen { get; set; }
    /// <summary>Última carpeta donde se guardaron las fotos de este iPhone.</summary>
    public string? Dest { get; set; }
}

public sealed class DownloadOptions
{
    /// <summary>Guardar también la original de las fotos editadas.</summary>
    public bool Originals;
    public string Dest { get; set; } = "";
    public string Layout { get; set; } = "ym";
    public string Naming { get; set; } = "orig";
    public bool Live { get; set; } = true;
    public string Heic { get; set; } = "keep";
}

public sealed class DownloadJob
{
    /// <summary>Hubo fotos del iPhone (para apuntar la fecha de última descarga).</summary>
    public bool HasDevice;
    public required List<string> Ids;
    public required DownloadOptions Opt;
    public int Index;
    public long Total, DoneBytes;
    public int Saved, Skipped;
    public List<string> FailedIds = new();
    public List<string> Errors = new();
    public string? LastFile;
    public readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();
    public volatile bool Cancel;
}
