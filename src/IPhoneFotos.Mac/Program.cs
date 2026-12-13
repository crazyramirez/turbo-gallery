namespace IPhoneFotos;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        if (args.Length == 4 && args[0] == "--selftest")
        {
            // Prueba de empaquetado (Actions): convierte una imagen y deja el resultado en un fichero.
            try { Imaging.ToJpeg(args[1], args[2], 90, 800); File.WriteAllText(args[3], "ok"); }
            catch (Exception ex) { File.WriteAllText(args[3], "error: " + ex); }
            return;
        }
        if (args.Length == 2 && args[0] == "--afc-probe") { AfcProbe.Run(args[1]); return; }
        args = Updater.AfterUpdate(args);
        using var mutex = new Mutex(true, "iPhoneFotos.SingleInstance.v1", out bool first);
        if (!first) return;   // macOS ya trae al frente la que está abierta
        Store.Init();
        if (Store.LoadUpdateSetting() && Updater.Install(args)) { mutex.ReleaseMutex(); return; }
        Store.Log($"inicio (Mac) v{Application.ProductVersion}");
        new MacHost(args.Any(a => a.Equals("--tray", StringComparison.OrdinalIgnoreCase))).Run();
    }
}
