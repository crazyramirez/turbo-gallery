using System.Collections.Concurrent;
using System.Reflection;

// En el Mac no hay WPD (la vía de Windows para leer el iPhone): todo va por el canal directo (usbmuxd).
// Estos tipos vacíos dejan compilar el mismo DeviceService; nunca aparece un dispositivo por aquí.
namespace MediaDevices
{
    public sealed class MediaDeviceManager
    {
        public static MediaDeviceManager Instance { get; } = new();
        public IEnumerable<MediaDevice> GetDevices() => [];
    }

    public sealed class MediaDevice : IDisposable
    {
        MediaDevice() { }
        public string Manufacturer => "";
        public string Description => "";
        public string FriendlyName => "";
        public string Model => "";
        public string SerialNumber => "";
        public string DeviceId => "";
        public uint PowerLevel => 0;
        public void Connect() { }
        public void Disconnect() { }
        public void Dispose() { }
        public MediaDirectoryInfo GetRootDirectory() => throw new NotSupportedException();
        public MediaDirectoryInfo GetDirectoryInfo(string path) => throw new NotSupportedException();
        public MediaFileInfo GetFileInfo(string path) => throw new NotSupportedException();
        public void DownloadFile(string source, Stream dest) => throw new NotSupportedException();
        public void DownloadThumbnail(string source, Stream dest) => throw new NotSupportedException();
    }

    public class MediaFileSystemInfo
    {
        public string Name => "";
        public string FullName => "";
        public ulong Length => 0;
        public DateTime? CreationTime => null;
        public DateTime? LastWriteTime => null;
        public DateTime? DateAuthored => null;
    }

    public sealed class MediaDirectoryInfo : MediaFileSystemInfo
    {
        public IEnumerable<MediaDirectoryInfo> EnumerateDirectories() => [];
        public IEnumerable<MediaFileInfo> EnumerateFiles() => [];
        public IEnumerable<MediaFileInfo> EnumerateFiles(string pattern) => [];
    }

    public sealed class MediaFileInfo : MediaFileSystemInfo
    {
        public Stream OpenRead() => throw new NotSupportedException();
        public Stream OpenThumbnail() => throw new NotSupportedException();
        public void CopyTo(Stream s) => throw new NotSupportedException();
    }
}

namespace IPhoneFotos
{
    /// <summary>Miniaturas del Explorador de Windows (carpeta de iCloud para Windows): en el Mac no se usan.</summary>
    public sealed class ShellThumbs : IDisposable
    {
        public readonly ConcurrentQueue<(string id, bool ok)> Done = new();
#pragma warning disable CS0067
        public event Action? Finished;
#pragma warning restore CS0067
        public ShellThumbs(int workers = 3) { }
        public static string PathFor(string id) => Path.Combine(Store.Thumbs, id + "_hq.jpg");
        public void Want(List<(string id, string path)> vis, List<(string id, string path)> next) { }
        public void Dispose() { }
    }

    /// <summary>Lo que en Windows da WinForms.</summary>
    public static class Application
    {
        public static string ProductVersion { get; } =
            Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
    }
}
