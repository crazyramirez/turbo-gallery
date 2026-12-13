// Turbo Gallery — ayudante nativo para macOS.
//
// La app principal (.NET) lo arranca y habla con él por líneas JSON (stdin/stdout). Hace dos cosas que la
// ventana principal (Photino) no puede:
//   1. iCloud: una ventana WKWebView con la página oficial de Apple (www.icloud.com) para iniciar y cerrar sesión,
//      y ejecutar en ella los scripts de la app (consultas de solo lectura a Fotos de iCloud con esa sesión).
//      La página no puede hablar con la app: es la app la que pregunta.
//   2. El icono de la barra de menús (abrir, «Abrir al conectar el iPhone», salir).
//
// Órdenes (app → ayudante): ping, ensure, eval {js}, show {text}, hide, clear, menu {autoStart, version}.
// Respuestas: {"id": n, "ok": true} | {"id": n, "json": "..."} | {"id": n, "error": "..."}.
// Avisos (ayudante → app): {"event": "closed"} y {"event": "menu", "action": "open|quit|autoStart", "value": bool}.

import Cocoa
import WebKit

let home = URL(string: "https://www.icloud.com/photos/")!
// Archivo de Apple sin código (JSON, sin CSP) en www.icloud.com: las consultas de la app se hacen desde aquí. La web de Fotos, al
// cargarse en una ventana nueva sin «Mantener la sesión iniciada», cierra ella misma la sesión guardada; solo se
// carga cuando el usuario abre la ventana de iCloud o tiene que iniciar sesión.
let quiet = URL(string: "https://www.icloud.com/.well-known/apple-app-site-association")!
// Carpeta de paso para lo que se baje desde la web (la app lo coloca luego por fecha).
let staging = CommandLine.arguments.count > 1 ? CommandLine.arguments[1] : NSTemporaryDirectory()

func send(_ obj: [String: Any]) {
    guard let data = try? JSONSerialization.data(withJSONObject: obj) else { return }
    FileHandle.standardOutput.write(data)
    FileHandle.standardOutput.write("\n".data(using: .utf8)!)
}

func allowed(_ url: URL?) -> Bool {
    guard let url = url, let scheme = url.scheme?.lowercased() else { return false }
    if scheme == "about" || scheme == "blob" || scheme == "data" { return true }
    guard scheme == "https", let h = url.host?.lowercased() else { return false }
    return h == "icloud.com" || h.hasSuffix(".icloud.com") || h == "apple.com" || h.hasSuffix(".apple.com")
        || h.hasSuffix(".icloud-content.com") || h.hasSuffix(".cdn-apple.com") || h.hasSuffix(".apple-cloudkit.com")
}

final class Helper: NSObject, NSApplicationDelegate, WKNavigationDelegate, WKUIDelegate, NSWindowDelegate, WKDownloadDelegate {
    var downloads: [ObjectIdentifier: URL] = [:]
    var window: NSWindow!
    var web: WKWebView!
    var label: NSTextField!
    var status: NSStatusItem?
    var autoItem: NSMenuItem?
    var versionItem: NSMenuItem?
    var loaded = false
    var waiting: [() -> Void] = []

    func applicationDidFinishLaunching(_ notification: Notification) {
        NSApp.setActivationPolicy(.accessory)

        let cfg = WKWebViewConfiguration()
        cfg.websiteDataStore = .default()
        // iCloud.com pide un Safari: se presenta como tal.
        cfg.applicationNameForUserAgent = "Version/18.0 Safari/605.1.15"
        web = WKWebView(frame: NSRect(x: 0, y: 0, width: 1100, height: 760), configuration: cfg)
        web.navigationDelegate = self
        web.uiDelegate = self
        web.translatesAutoresizingMaskIntoConstraints = false

        label = NSTextField(wrappingLabelWithString: "")
        label.font = NSFont.systemFont(ofSize: 13)
        label.textColor = .secondaryLabelColor
        label.translatesAutoresizingMaskIntoConstraints = false

        let content = NSView()
        content.addSubview(label)
        content.addSubview(web)
        NSLayoutConstraint.activate([
            label.topAnchor.constraint(equalTo: content.topAnchor, constant: 10),
            label.leadingAnchor.constraint(equalTo: content.leadingAnchor, constant: 16),
            label.trailingAnchor.constraint(equalTo: content.trailingAnchor, constant: -16),
            web.topAnchor.constraint(equalTo: label.bottomAnchor, constant: 10),
            web.leadingAnchor.constraint(equalTo: content.leadingAnchor),
            web.trailingAnchor.constraint(equalTo: content.trailingAnchor),
            web.bottomAnchor.constraint(equalTo: content.bottomAnchor),
        ])

        window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 1100, height: 800),
                          styleMask: [.titled, .closable, .resizable, .miniaturizable], backing: .buffered, defer: false)
        window.title = "iCloud · Turbo Gallery"
        window.contentView = content
        window.isReleasedWhenClosed = false
        window.delegate = self
        window.center()

        web.load(URLRequest(url: quiet))
        readCommands()
        send(["event": "ready"])
    }

    // ---------- barra de menús ----------

    func makeStatusItem() {
        if status != nil { return }
        let item = NSStatusBar.system.statusItem(withLength: NSStatusItem.squareLength)
        if let img = NSImage(systemSymbolName: "photo.on.rectangle.angled", accessibilityDescription: "Turbo Gallery") {
            img.isTemplate = true
            item.button?.image = img
        } else {
            item.button?.title = "📷"
        }
        let menu = NSMenu()
        let open = NSMenuItem(title: "Abrir Turbo Gallery", action: #selector(menuOpen), keyEquivalent: "")
        open.target = self
        menu.addItem(open)
        let auto = NSMenuItem(title: "Abrir al conectar el iPhone", action: #selector(menuAuto), keyEquivalent: "")
        auto.target = self
        menu.addItem(auto)
        autoItem = auto
        menu.addItem(.separator())
        let ver = NSMenuItem(title: "", action: nil, keyEquivalent: "")
        ver.isEnabled = false
        menu.addItem(ver)
        versionItem = ver
        let quit = NSMenuItem(title: "Salir", action: #selector(menuQuit), keyEquivalent: "q")
        quit.target = self
        menu.addItem(quit)
        item.menu = menu
        status = item
    }

    @objc func menuOpen() { send(["event": "menu", "action": "open"]) }
    @objc func menuQuit() { send(["event": "menu", "action": "quit"]) }
    @objc func menuAuto() {
        let on = autoItem?.state != .on
        autoItem?.state = on ? .on : .off
        send(["event": "menu", "action": "autoStart", "value": on])
    }

    // ---------- órdenes de la app ----------

    func readCommands() {
        Thread.detachNewThread {
            while let line = readLine(strippingNewline: true) {
                guard let data = line.data(using: .utf8),
                      let msg = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any] else { continue }
                DispatchQueue.main.async { self.handle(msg) }
            }
            // La app se cerró: el ayudante también.
            DispatchQueue.main.async { NSApp.terminate(nil) }
        }
    }

    func reply(_ id: Any?, _ extra: [String: Any]) {
        var o = extra
        o["id"] = id ?? NSNull()
        send(o)
    }

    func handle(_ msg: [String: Any]) {
        let id = msg["id"]
        switch msg["cmd"] as? String ?? "" {
        case "ping":
            reply(id, ["ok": true])
        case "ensure":
            whenReady { self.reply(id, ["ok": true]) }
        case "eval":
            let js = msg["js"] as? String ?? "null"
            whenReady {
                self.web.callAsyncJavaScript("return JSON.stringify(await (\(js)));", arguments: [:], in: nil, in: .defaultClient) { result in
                    switch result {
                    case .success(let v): self.reply(id, ["json": (v as? String) ?? "null"])
                    case .failure(let e): self.reply(id, ["error": e.localizedDescription])
                    }
                }
            }
        case "show":
            label.stringValue = msg["text"] as? String ?? ""
            if !allowed(web.url) || web.url?.path == quiet.path { load(home) }
            window.makeKeyAndOrderFront(nil)
            NSApp.activate(ignoringOtherApps: true)
            reply(id, ["ok": true])
        case "status":
            label.stringValue = msg["text"] as? String ?? ""
            reply(id, ["ok": true])
        case "hide":
            window.orderOut(nil)
            reply(id, ["ok": true])
        case "clear":
            let store = WKWebsiteDataStore.default()
            store.removeData(ofTypes: WKWebsiteDataStore.allWebsiteDataTypes(), modifiedSince: .distantPast) {
                self.load(self.window.isVisible ? home : quiet)
                self.reply(id, ["ok": true])
            }
        case "persist":
            // Cookies de sesión de Apple/iCloud → con caducidad, para que la sesión siga al reabrir la app.
            let days = (msg["days"] as? Double) ?? 30
            let store = WKWebsiteDataStore.default().httpCookieStore
            store.getAllCookies { cookies in
                var n = 0
                let group = DispatchGroup()
                for c in cookies where c.isSessionOnly {
                    let d = c.domain.lowercased().trimmingCharacters(in: CharacterSet(charactersIn: "."))
                    guard d == "icloud.com" || d.hasSuffix(".icloud.com") || d == "apple.com" || d.hasSuffix(".apple.com") else { continue }
                    var p = c.properties ?? [:]
                    p[.discard] = nil
                    p[.maximumAge] = nil
                    p[.expires] = Date().addingTimeInterval(days * 86400)
                    if let nc = HTTPCookie(properties: p) { n += 1; group.enter(); store.setCookie(nc) { group.leave() } }
                }
                group.notify(queue: .main) { self.reply(id, ["ok": true, "n": n]) }
            }
        case "menu":
            makeStatusItem()
            autoItem?.state = (msg["autoStart"] as? Bool ?? false) ? .on : .off
            versionItem?.title = "Versión " + (msg["version"] as? String ?? "")
            reply(id, ["ok": true])
        default:
            reply(id, ["error": "orden desconocida"])
        }
    }

    func load(_ url: URL = quiet) {
        loaded = false
        web.load(URLRequest(url: url))
    }

    /// Las consultas van desde www.icloud.com (mismo origen que la web de Apple).
    func whenReady(_ f: @escaping () -> Void) {
        if web.url?.host != "www.icloud.com" && loaded { load() }
        if loaded { f() } else {
            waiting.append(f)
            // Si la página no termina de cargar, no se queda esperando para siempre.
            DispatchQueue.main.asyncAfter(deadline: .now() + 25) {
                if !self.loaded { self.loaded = true; self.flush() }
            }
        }
    }

    func flush() {
        let w = waiting
        waiting = []
        w.forEach { $0() }
    }

    // ---------- navegación ----------

    func webView(_ webView: WKWebView, didFinish navigation: WKNavigation!) {
        if webView.url?.host == "www.icloud.com" { loaded = true; flush() }
    }

    func webView(_ webView: WKWebView, didFail navigation: WKNavigation!, withError error: Error) { loaded = true; flush() }
    func webView(_ webView: WKWebView, didFailProvisionalNavigation navigation: WKNavigation!, withError error: Error) { loaded = true; flush() }

    func webView(_ webView: WKWebView, decidePolicyFor action: WKNavigationAction, decisionHandler: @escaping (WKNavigationActionPolicy) -> Void) {
        if action.shouldPerformDownload { decisionHandler(.download); return }
        if allowed(action.request.url) { decisionHandler(.allow); return }
        // Fuera de Apple: al navegador del Mac.
        if let u = action.request.url, u.scheme == "https" || u.scheme == "http" { NSWorkspace.shared.open(u) }
        decisionHandler(.cancel)
    }

    // ---------- descargas desde la web de iCloud ----------

    func webView(_ webView: WKWebView, decidePolicyFor response: WKNavigationResponse, decisionHandler: @escaping (WKNavigationResponsePolicy) -> Void) {
        decisionHandler(response.canShowMIMEType ? .allow : .download)
    }

    func webView(_ webView: WKWebView, navigationAction: WKNavigationAction, didBecome download: WKDownload) { download.delegate = self }
    func webView(_ webView: WKWebView, navigationResponse: WKNavigationResponse, didBecome download: WKDownload) { download.delegate = self }

    func download(_ download: WKDownload, decideDestinationUsing response: URLResponse, suggestedFilename: String,
                  completionHandler: @escaping (URL?) -> Void) {
        var name = (suggestedFilename as NSString).lastPathComponent
        if name.isEmpty { name = "iCloud.zip" }
        let dir = URL(fileURLWithPath: staging, isDirectory: true)
        try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        let base = (name as NSString).deletingPathExtension, ext = (name as NSString).pathExtension
        var url = dir.appendingPathComponent(name)
        var n = 1
        while FileManager.default.fileExists(atPath: url.path) {
            url = dir.appendingPathComponent(ext.isEmpty ? "\(base) (\(n))" : "\(base) (\(n)).\(ext)")
            n += 1
        }
        downloads[ObjectIdentifier(download)] = url
        label.stringValue = "Descargando \(name)…"
        completionHandler(url)
    }

    func downloadDidFinish(_ download: WKDownload) {
        guard let url = downloads.removeValue(forKey: ObjectIdentifier(download)) else { return }
        send(["event": "download", "path": url.path])
    }

    func download(_ download: WKDownload, didFailWithError error: Error, resumeData: Data?) {
        let url = downloads.removeValue(forKey: ObjectIdentifier(download))
        label.stringValue = "No se pudo descargar \(url?.lastPathComponent ?? "el archivo"). Prueba otra vez."
    }

    // Ventanas nuevas (p. ej. el inicio de sesión de Apple) se abren en la misma.
    func webView(_ webView: WKWebView, createWebViewWith configuration: WKWebViewConfiguration,
                 for action: WKNavigationAction, windowFeatures: WKWindowFeatures) -> WKWebView? {
        if allowed(action.request.url) { webView.load(action.request) }
        else if let u = action.request.url { NSWorkspace.shared.open(u) }
        return nil
    }

    // Cerrar la ventana solo la esconde: la app sabe que el usuario la cerró.
    func windowShouldClose(_ sender: NSWindow) -> Bool {
        window.orderOut(nil)
        send(["event": "closed"])
        return false
    }
}

let app = NSApplication.shared
let helper = Helper()
app.delegate = helper
app.run()
