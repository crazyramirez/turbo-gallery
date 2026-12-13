<p align="center"><img src="docs/header.jpg" alt="Turbo Gallery (for iOS)" width="100%"></p>

<p align="center">
  <b><a href="#español">Español</a></b> · <b><a href="#english">English</a></b>
</p>

<p align="center"><img src="docs/screenshots/dark.jpg" alt="Turbo Gallery: biblioteca en modo oscuro / library in dark mode" width="100%"></p>

<table>
  <tr>
    <td width="50%"><img src="docs/screenshots/light.jpg" alt="Modo claro / Light mode"><br><sub>Modo claro · Light mode</sub></td>
    <td width="50%"><img src="docs/screenshots/favorites.jpg" alt="Favoritas / Favorites"><br><sub>Favoritas del iPhone · iPhone favorites</sub></td>
  </tr>
  <tr>
    <td><img src="docs/screenshots/download.jpg" alt="Descarga / Download"><br><sub>Descarga con progreso · Download progress</sub></td>
    <td><img src="docs/screenshots/settings.jpg" alt="Ajustes / Settings"><br><sub>Ajustes y apariencia · Settings and appearance</sub></td>
  </tr>
  <tr>
    <td><img src="docs/screenshots/viewer.jpg" alt="Visor / Viewer"><br><sub>Visor a pantalla completa · Full-screen viewer</sub></td>
    <td><img src="docs/screenshots/connect.jpg" alt="Conecta tu iPhone / Connect your iPhone"><br><sub>Primer uso · First run</sub></td>
  </tr>
  <tr>
    <td><img src="docs/screenshots/ask.jpg" alt="Borrar fotos / Delete photos"><br><sub>Borrar con confirmación · Delete with confirmation</sub></td>
    <td><img src="docs/screenshots/manage.jpg" alt="Borrando con progreso / Deleting with progress"><br><sub>Borrado en directo · Live delete progress</sub></td>
  </tr>
</table>

<p align="center"><sub>Fotos de ejemplo generadas por IA · Sample photos are AI-generated</sub></p>

---

## Español

**Turbo Gallery (for iOS)** es una app de Windows y Mac para sacar las fotos y vídeos del iPhone (y de iCloud) por cable USB y gestionarlas: rápida, sencilla y sin instalar nada más. Antes se llamaba *iPhone Fotos*: si tienes una versión anterior a la 1.8, descarga la nueva a mano; conserva ajustes, sesión de iCloud y lo descargado.

### Descargar y usar

1. Descarga `TurboGallery.exe` desde [Releases](../../releases/latest). Es un único archivo: no hay que instalar nada más. En Mac: `TurboGallery-mac-arm64.zip` (Apple Silicon) o `TurboGallery-mac-x64.zip` (Intel), descomprímelo, arrastra **Turbo Gallery** a Aplicaciones y la primera vez ábrelo con clic derecho › Abrir (no está firmada por Apple).
2. Conecta el iPhone, desbloquéalo y pulsa **Confiar** si te lo pregunta.
3. Elige el rango (24 h, 48 h, 1 semana… o **Desde la última descarga**), marca fotos (o ninguna para llevártelas todas) y pulsa **Descargar**.

La app se queda junto al reloj y **se abre sola al conectar el iPhone** (se puede desactivar en Ajustes o con clic derecho en el icono; para cerrarla del todo: clic derecho › Salir).

**Requisitos:** Windows 10/11 y el driver de Apple, que viene con **Dispositivos Apple** o **iTunes** (Microsoft Store). En Mac, macOS 12 o posterior (no necesita nada más).

### Qué hace

- **Lectura directa del iPhone.** Con el servicio de Apple instalado y el iPhone en «Confiar», la app lee la carpeta de fotos directamente: la lista completa sale en segundos (unas 22.000 fotos en 50 s la primera vez y 0,3 s las siguientes). Si no, usa la vía de Windows.
- **Miniaturas al instante.** Vienen hechas y giradas por el propio iPhone, varias a la vez, empezando por el centro de la pantalla y siguiendo hacia donde te mueves. Se guardan en caché.
- **Rangos con contador:** 24 h, 48 h, 1 y 2 semanas, 1, 3, 6 y 12 meses, todo, fechas a medida y «Desde la última descarga». Filtros por fotos, vídeos y capturas, y **Solo las no descargadas**.
- **Toda tu fototeca, también lo que está solo en iCloud.** Con el canal directo la app lee la base de datos de Fotos del iPhone y muestra todas tus fotos y vídeos (unas 49.000 en unos 8 s la primera vez, al instante las siguientes). Si al enchufar el iPhone Windows lo ve antes que el servicio de Apple, la app espera unos segundos y, si aun así entra por la vía de Windows (solo el carrete), se pasa sola al canal directo en cuanto está disponible. Lo que ya no está en el teléfono lleva una nube y **se descarga igual que lo demás**: con el mismo botón, a la misma carpeta y con el original completo (y la versión editada, si la retocaste), que la app pide a Fotos de iCloud. La primera vez te pide iniciar sesión en iCloud dentro de la app (página de Apple) y la descarga empieza sola en cuanto entras. En el visor se ven a 2048 px. En **Ajustes › Cuenta de iCloud** ves con qué cuenta estás y puedes iniciar o cerrar la sesión. **La sesión se queda guardada** en tu ordenador (hasta 30 días o hasta que Apple la corte): no hay que volver a entrar al cerrar, reiniciar o actualizar la app. Mientras la app está abierta (también escondida en la bandeja) mantiene viva la sesión hablando con Apple cada pocos minutos, como iCloud.com en un navegador, y al arrancar la recupera sola. Para eso no abre la web de Fotos de iCloud (que, sin «Mantener la sesión iniciada», cerraba la sesión guardada al cargarse): solo la carga cuando tú abres iCloud o tienes que entrar. Al entrar, marca «Mantener la sesión iniciada». Igual en Windows y en Mac, sin necesitar iCloud para Windows.
- **Se actualiza sola** desde las releases de GitHub: mira al abrirla y cada 2 horas (antes si no había red: a los pocos minutos, en cuanto vuelve la conexión o el equipo sale de reposo), baja la versión nueva, comprueba su SHA-256 y **se pone sola cuando no molesta**: con la app escondida, o con la ventana abierta si llevas 20 minutos sin usar el ordenador, y nunca a mitad de una descarga o un borrado. También al pulsar «Reiniciar y actualizar» o al volver a abrirla. Se puede apagar en Ajustes.
- **Favoritas:** las fotos marcadas con el corazón en la app Fotos del iPhone llevan un corazón en la miniatura, y hay un filtro **Favoritas**.
- **Modo claro, oscuro o automático** (sigue a Windows), elegible en Ajustes.
- **Selección cómoda:** clic, Mayús+clic, arrastrando un recuadro, por día, Ctrl+A, Esc.
- **Visor** a pantalla completa (doble clic o Espacio), con HEIC en alta calidad y vídeos.
- **Descargas seguras:** progreso, velocidad y tiempo restante; nunca deja archivos a medias; fecha de los archivos = fecha de captura; reintentos.
- **No duplica:** recuerda lo descargado de cada iPhone (aunque muevas las fotos de carpeta) y salta lo que ya está en el destino.
- **Cada iPhone recuerda su carpeta** de guardado, su última descarga y su estado.
- **Live Photos** (vídeo junto a la foto, opcional) y **fotos editadas** en el iPhone: se ve una sola, la editada, y si quieres se guarda también la original.
- **Gestionar:** borra fotos (del iPhone o de iCloud: van a «Eliminado recientemente», con **Deshacer**) y marca o quita favoritas desde la propia app, sola o en grupo (tecla Supr). Mientras trabaja, un panel enseña en directo qué está haciendo (buscar las fotos, conectar con iCloud, cuántas van, el porcentaje y el tiempo que queda) y las fotos afectadas se marcan en la cuadrícula; al acabar ofrece **Deshacer** ahí mismo. Con Fotos de iCloud, el iPhone e iCloud son la misma fototeca: el cambio llega a todos tus dispositivos. El botón **iCloud** de la barra lateral abre Fotos de iCloud con tu cuenta para lo demás (editar, álbumes).
- **Carpeta de iCloud para Windows (opcional):** si ya usas esa app, sus fotos aparecen en la misma cuadrícula. No hace falta para bajar de iCloud.
- Carpetas por año/mes/día, nombre original o por fecha, HEIC original, JPG o los dos.

### Privacidad

Todo ocurre en tu ordenador. La app no envía datos a ningún sitio. Solo se conecta a internet para buscar actualizaciones en GitHub y para hablar con Fotos de iCloud con tu sesión (iniciada en la página de Apple; la app no ve tu contraseña). En iCloud solo cambia algo cuando tú lo pides: borrar (a «Eliminado recientemente», recuperable 30 días) o marcar favorita. Nunca escribe en el iPhone por el cable.

---

## English

**Turbo Gallery (for iOS)** is a Windows and Mac app to copy photos and videos from your iPhone (and iCloud) over USB and manage them: fast, simple, nothing else to install. (The interface is in Spanish.) It used to be called *iPhone Fotos*: if you have a version older than 1.8, download the new one manually; it keeps your settings, iCloud session and download history.

### Download and use

1. Download `TurboGallery.exe` from [Releases](../../releases/latest). It is a single file: no installer. On a Mac: `TurboGallery-mac-arm64.zip` (Apple Silicon) or `TurboGallery-mac-x64.zip` (Intel); unzip, drag **Turbo Gallery** to Applications and open it the first time with right-click › Open (it is not signed by Apple).
2. Connect the iPhone, unlock it and tap **Trust** if asked.
3. Pick a range (24 h, 48 h, 1 week… or **Since last download**), select photos (or none to take them all) and click **Descargar** (Download).

The app lives in the system tray and **opens by itself when the iPhone is plugged in** (can be turned off in Settings or from the tray icon; to quit: right-click › Salir).

**Requirements:** Windows 10/11 and Apple's driver, which comes with **Apple Devices** or **iTunes** (Microsoft Store). On a Mac, macOS 12 or later (nothing else needed).

### Features

- **Direct iPhone access.** With Apple's service installed and the iPhone trusted, the app reads the camera roll directly: the full list appears in seconds (about 22,000 photos in 50 s the first time, 0.3 s afterwards). Otherwise it falls back to Windows' own (WPD) access.
- **Instant thumbnails.** Pre-rendered and correctly rotated by the iPhone itself, fetched in parallel, starting from the centre of the screen and following the scroll direction. Cached on disk.
- **Ranges with counts:** 24 h, 48 h, 1 and 2 weeks, 1, 3, 6 and 12 months, all, custom dates and "since last download". Filters for photos, videos and screenshots, plus **only not yet downloaded**.
- **Your whole library, including iCloud-only items.** Over the direct channel the app reads the iPhone's Photos database and lists every photo and video (about 49,000 in ~8 s the first time, instantly afterwards). If Windows sees the iPhone before Apple's service when you plug it in, the app waits a few seconds and, if it still lands on the Windows path (camera roll only), switches to the direct channel by itself as soon as it is available. Items no longer on the phone carry a cloud badge and **download like everything else**: same button, same folder, full original (plus the edited version if you edited it), fetched from iCloud Photos. The first time, the app asks you to sign in to iCloud inside the app (Apple's page) and the download starts as soon as you do. The viewer shows them at 2048 px. **Settings › Cuenta de iCloud** shows the signed-in account and lets you sign in or out. **The session is kept** on your computer (up to 30 days or until Apple ends it): no need to sign in again after closing, restarting or updating the app. While the app is open (also hidden in the tray) it keeps the session alive by checking in with Apple every few minutes, as iCloud.com does in a browser, and restores it by itself on start. It does so without opening the iCloud Photos website (which, without «Keep me signed in», ended the saved session when it loaded): the website only loads when you open iCloud or need to sign in. When signing in, tick «Keep me signed in». Same on Windows and Mac; iCloud for Windows is not needed.
- **Updates itself** from GitHub releases: checks at launch and every 2 hours (sooner after a network failure: within minutes, as soon as the connection returns or the computer wakes up), downloads the new version, checks its SHA-256 and **installs it when it won't get in your way**: with the app hidden, or with the window open after 20 minutes without using the computer, and never in the middle of a download or a delete. Also when you click «Reiniciar y actualizar» or reopen the app. Can be turned off in Settings.
- **Favorites:** photos hearted in the iPhone Photos app show a heart on the thumbnail, plus a **Favoritas** filter.
- **Light, dark or automatic appearance** (follows Windows), set in Settings.
- **Easy selection:** click, Shift+click, rubber-band drag, per day, Ctrl+A, Esc.
- **Full-screen viewer** (double click or Space) with high-quality HEIC and video playback.
- **Safe downloads:** progress, speed and time left; never leaves half-written files; file dates = capture dates; automatic retries.
- **No duplicates:** remembers what was downloaded from each iPhone (even if you move the files) and skips what is already in the destination.
- **Each iPhone remembers its own destination folder**, last download and status.
- **Live Photos** (video next to the photo, optional) and **photos edited on the iPhone**: only the edited one is shown, optionally saving the original too.
- **Manage:** delete photos (on the iPhone or iCloud-only: they go to Recently Deleted, with **Undo**) and favorite or unfavorite them from the app, one or many (Delete key). While it works, a panel shows live what it is doing (finding the photos, connecting to iCloud, how many are done, percentage and time left) and the affected photos are marked in the grid; when it finishes, **Undo** is right there. With iCloud Photos the iPhone and iCloud are one library, so the change reaches all your devices. The **iCloud** sidebar button opens iCloud Photos with your account for anything else (editing, albums).
- **iCloud for Windows folder (optional):** if you already use that app, its photos show up in the same grid. Not needed to download from iCloud.
- Folders by year/month/day, original or date-based names, original HEIC, JPG or both.

### Privacy

Everything happens on your computer. The app sends no data anywhere. It only goes online to check GitHub for updates and to talk to iCloud Photos with your session (signed in on Apple's page; the app never sees your password). It only changes something in iCloud when you ask: delete (to Recently Deleted, recoverable for 30 days) or favorite. It never writes to the iPhone over the cable.

---

## Development

- `src/IPhoneFotos`: .NET 10 WinForms + WebView2. The UI lives in `wwwroot/` (HTML/CSS/JS, embedded in the exe).
  - `Apple/AppleLink.cs`: direct channel — usbmuxd (Apple's service, `127.0.0.1:27015`), lockdown (TLS with the pairing record created by "Trust") and AFC (file access, partial reads).
  - `DeviceService*.cs`: all device access on its own prioritised thread (direct channel first, WPD via MediaDevices as fallback), iCloud folder source, downloads.
  - `AfcThumbs.cs`: parallel thumbnail workers (`/PhotoData/Thumbnails/V2/…/5005.JPG`).
  - `Imaging.cs`: HEIC→JPG and fallback thumbnails with Magick.NET (bundles libheif; no Windows codecs needed).
  - `Apple/PhoneLibrary.cs` / `Apple/RemoteSqlite.cs`: the whole library from the iPhone's Photos.sqlite, read over AFC (read-only B-tree reader with WAL).
  - `ICloudView.cs` / `ICloudSession.cs` / `DeviceService.ICloud.cs`: iCloud sign-in inside the app; originals of iCloud-only items are looked up by their iCloud asset id and downloaded like the rest.
  - `Updater.cs`: updates from GitHub releases (SHA-256 checked).
- `src/IPhoneFotos.Mac`: macOS app (Photino/WKWebView) that links the same engine and UI, plus `Helper/iCloudHelper.swift` (iCloud sign-in window and menu bar icon); built by `.github/workflows/mac.yml` (arm64 + x64 `.app`, ad-hoc signed) and attached to each release.
  - `MainForm.cs`: window, tray icon, start with Windows (`HKCU\…\Run`, `--tray`), bridge to the UI.
- Try the UI without an iPhone: `python -m http.server -d src/IPhoneFotos/wwwroot` (mock data in `mock.js`; supports `?state=none|locked|empty`, `?n=5000`, `?fast=1`).
- Live-edit the UI inside the real app: set `IPHONEFOTOS_WEB=<path to wwwroot>` (also enables F12 dev tools).
- Diagnose the direct channel: `TurboGallery.exe --afc-probe out.txt` (read-only).
- Build (.NET 10 SDK):

```powershell
dotnet publish src/IPhoneFotos -c Release -o dist
```

- App data: `%LOCALAPPDATA%\iPhoneFotos` (kept from the old name; settings, thumbnail cache, per-iPhone index and download registry, `log.txt`).

---

## Licencia · License

[MIT](LICENSE): úsalo, modifícalo, compártelo o véndelo libremente, manteniendo el aviso de copyright. · Use, modify, share or sell it freely, keeping the copyright notice.

---

<sub>iPhone, iCloud and iTunes are trademarks of Apple Inc. This project is not affiliated with or endorsed by Apple.</sub>
