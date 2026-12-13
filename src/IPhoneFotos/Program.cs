namespace IPhoneFotos;

static class Program
{
    public const string ShowEventName = "iPhoneFotos.Show.v1";

    [STAThread]
    static void Main(string[] args)
    {
        if (args.Length == 4 && args[0] == "--selftest")
        {
            // Prueba de empaquetado: convierte una imagen y deja el resultado en un fichero.
            try { Imaging.ToJpeg(args[1], args[2], 90, 800); File.WriteAllText(args[3], "ok"); }
            catch (Exception ex) { File.WriteAllText(args[3], "error: " + ex); }
            return;
        }
        if (args.Length == 2 && args[0] == "--afc-probe") { AfcProbe.Run(args[1]); return; }
        args = Updater.AfterUpdate(args);
        bool tray = args.Any(a => a.Equals("--tray", StringComparison.OrdinalIgnoreCase));
        using var mutex = new Mutex(true, "iPhoneFotos.SingleInstance.v1", out bool first);
        if (!first)
        {
            // Ya está abierta (quizá en la bandeja): que se muestre ella.
            if (!tray)
                try { EventWaitHandle.OpenExisting(ShowEventName).Set(); } catch { }
            return;
        }
        Store.Init();
        // Una versión nueva ya bajada y comprobada: se pone antes de abrir nada.
        if (Store.LoadUpdateSetting() && Updater.Install(args)) { mutex.ReleaseMutex(); return; }
        Store.Log($"inicio {(tray ? "(bandeja)" : "")} v{Application.ProductVersion}");
        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm(startHidden: tray));
    }
}
