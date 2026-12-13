namespace IPhoneFotos;

/// <summary>
/// Gestionar fotos desde la app (Windows y Mac): borrar (a «Eliminado recientemente» de iCloud, con deshacer)
/// y marcar o quitar favorita. Con Fotos de iCloud, el iPhone y iCloud son la misma fototeca: el cambio se hace
/// en iCloud y llega al iPhone y a los demás dispositivos. Nunca se escribe en el iPhone por el cable.
/// </summary>
public sealed class PhotoManager(DeviceService device, ICloudSession icloud, Func<string, Task<string>> login, Action<object> post)
{
    List<string> lastDeleted = new();
    int busy;
    public bool Busy => Volatile.Read(ref busy) == 1;

    /// <summary>Avance para la interfaz: phase find | login | run, con done/total en run.</summary>
    void Prog(string action, string phase, int done = 0, int total = 0) =>
        post(new { type = "manageProg", action, phase, done, total });

    /// <summary>action: delete | undelete | fav | unfav.</summary>
    public async Task Run(string action, List<string> ids)
    {
        if (Interlocked.Exchange(ref busy, 1) == 1) { post(new { type = "managed", action, error = "Espera a que termine lo anterior." }); return; }
        try
        {
            List<string> guids;
            var missing = 0;
            if (action == "undelete") guids = lastDeleted;
            else
            {
                Prog(action, "find", 0, ids.Count);
                var map = await device.CloudIdsAsync(ids);
                guids = map.Values.Distinct().ToList();
                missing = ids.Count - map.Count;
            }
            if (guids.Count == 0)
            {
                post(new { type = "managed", action, ok = 0, missing, error = missing > 0 ? "Estas fotos aún no están en iCloud (o no tienen Fotos de iCloud): no se pueden gestionar desde aquí." : null });
                return;
            }
            string what = action switch { "delete" => "borrar", "undelete" => "recuperar", _ => "cambiar la favorita de" };
            Prog(action, "login", 0, guids.Count);
            var st = await login($"Inicia sesión en iCloud para {what} {(guids.Count == 1 ? "la foto" : $"{guids.Count:N0} fotos")}. Se hará solo al entrar.");
            if (st != "ok")
            {
                post(new { type = "managed", action, ok = 0, missing, error = st == "noweb"
                    ? "Tu cuenta de iCloud no deja gestionar las fotos por web (Protección avanzada de datos)."
                    : "Hace falta iniciar sesión en iCloud." });
                return;
            }
            var (field, value) = action switch
            {
                "delete" => ("isDeleted", 1), "undelete" => ("isDeleted", 0), "fav" => ("isFavorite", 1), _ => ("isFavorite", 0),
            };
            Prog(action, "run", 0, guids.Count);
            var r = await icloud.ModifyAsync(guids, field, value, n => Prog(action, "run", n, guids.Count));
            var done = r.Where(kv => kv.Value == "ok").Select(kv => kv.Key).ToList();
            var errors = r.Where(kv => kv.Value != "ok").Select(kv => kv.Value).Distinct().Take(2).ToList();
            Store.Log($"gestionar {action}: {done.Count} bien, {r.Count - done.Count} con error{(errors.Count > 0 ? " (" + string.Join("; ", errors) + ")" : "")}, {missing} sin iCloud");
            switch (action)
            {
                case "delete": device.MarkDeleted(done); lastDeleted = done; break;
                case "undelete": device.Undelete(done); lastDeleted = new(); break;
                case "fav": device.SetFav(done, true); break;
                case "unfav": device.SetFav(done, false); break;
            }
            post(new { type = "managed", action, ok = done.Count, failed = r.Count - done.Count, missing,
                error = errors.Count > 0 ? "iCloud: " + string.Join("; ", errors) : null });
        }
        catch (Exception ex)
        {
            Store.Log($"gestionar {action}: {ex.Message}");
            post(new { type = "managed", action, ok = 0, error = "No se pudo: " + ex.Message });
        }
        finally { Volatile.Write(ref busy, 0); }
    }
}
