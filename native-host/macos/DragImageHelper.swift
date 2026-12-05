import Foundation
import AppKit
import Carbon.HIToolbox
import ImageIO

// MARK: - Protocol & Mode Helpers

private let maxMessageBytes = 40 * 1024 * 1024
private let writeQueue = DispatchQueue(label: "com.dragimage.stdout")

private func normalizeBgMode(_ mode: String?) -> String {
    let clean = (mode ?? "").trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
    if clean == "white" || clean == "transparent" {
        return clean
    }
    return "original"
}

private func normalizeEnhanceMode(_ mode: String?) -> String {
    let clean = (mode ?? "").trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
    if clean == "1x" || clean == "2x" || clean == "4x" {
        return clean
    }
    return "off"
}

private func normalizeWatermarkMode(_ mode: String?) -> String {
    let clean = (mode ?? "").trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
    return clean == "auto" ? "auto" : "off"
}

private func normalizeOutputFormat(_ format: String?) -> String {
    let clean = (format ?? "").trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
    return clean == "svg" ? "svg" : "png"
}

private func sendNativeMessage(_ payload: [String: Any]) {
    guard let jsonData = try? JSONSerialization.data(withJSONObject: payload, options: []) else {
        return
    }
    var len = UInt32(jsonData.count).littleEndian
    let lenData = Data(bytes: &len, count: 4)
    writeQueue.sync {
        let stdoutHandle = FileHandle.standardOutput
        stdoutHandle.write(lenData)
        stdoutHandle.write(jsonData)
    }
}

private func sanitizeFilename(_ raw: String?) -> String {
    let input = (raw ?? "").isEmpty ? "imagen.png" : raw!
    let base = (input as NSString).lastPathComponent
    let cleaned = base.replacingOccurrences(of: "[<>:\"/\\\\|?*\\x00-\\x1F]", with: "_", options: .regularExpression)
        .trimmingCharacters(in: .whitespacesAndNewlines)
    if cleaned.isEmpty || cleaned == "." || cleaned == ".." {
        return "imagen.png"
    }
    return cleaned
}

private func dragImageTempRoot() -> URL {
    return URL(fileURLWithPath: NSTemporaryDirectory(), isDirectory: true)
        .appendingPathComponent("DragImage", isDirectory: true)
}

private func cleanupOldTempFolders(root: URL) {
    let fm = FileManager.default
    guard let entries = try? fm.contentsOfDirectory(at: root, includingPropertiesForKeys: [.contentModificationDateKey], options: []) else {
        return
    }
    let cutoff = Date().addingTimeInterval(-3600)
    for url in entries {
        if let vals = try? url.resourceValues(forKeys: [.contentModificationDateKey]),
           let mod = vals.contentModificationDate,
           mod < cutoff {
            try? fm.removeItem(at: url)
        }
    }
}

private func stageFileToTemp(filename: String?, data: Data) throws -> String {
    if data.isEmpty {
        throw NSError(domain: "DragImage", code: 1, userInfo: [NSLocalizedDescriptionKey: "Archivo vacío"])
    }
    let fm = FileManager.default
    let root = dragImageTempRoot()
    try fm.createDirectory(at: root, withIntermediateDirectories: true, attributes: nil)
    cleanupOldTempFolders(root: root)

    let sub = root.appendingPathComponent(String(UUID().uuidString.prefix(8)), isDirectory: true)
    try fm.createDirectory(at: sub, withIntermediateDirectories: true, attributes: nil)

    let target = sub.appendingPathComponent(sanitizeFilename(filename))
    try data.write(to: target, options: .atomic)
    return target.path
}

private func executableDir() -> URL {
    let exePath = CommandLine.arguments.first ?? ""
    let resolved = URL(fileURLWithPath: exePath).resolvingSymlinksInPath()
    return resolved.deletingLastPathComponent()
}

private func findBgWorkerScript() -> String? {
    let fm = FileManager.default
    let exeDir = executableDir()
    let sameDir = exeDir.appendingPathComponent("bg_worker.py").path
    if fm.fileExists(atPath: sameDir) {
        return sameDir
    }
    let parentDir = exeDir.deletingLastPathComponent().appendingPathComponent("bg_worker.py").path
    if fm.fileExists(atPath: parentDir) {
        return parentDir
    }
    return nil
}

private func findPythonExecutable() -> String? {
    let fm = FileManager.default
    if let envPy = ProcessInfo.processInfo.environment["DRAGIMAGE_PYTHON"], !envPy.isEmpty, fm.isExecutableFile(atPath: envPy) {
        return envPy
    }
    let venvPy = (NSHomeDirectory() as NSString).appendingPathComponent(".dragimage/venv/bin/python3")
    if fm.isExecutableFile(atPath: venvPy) {
        return venvPy
    }
    for candidate in ["/opt/homebrew/bin/python3", "/usr/local/bin/python3", "/usr/bin/python3"] {
        if fm.isExecutableFile(atPath: candidate) {
            return candidate
        }
    }
    if let pathEnv = ProcessInfo.processInfo.environment["PATH"] {
        for dir in pathEnv.split(separator: ":") {
            let cand = String(dir) + "/python3"
            if fm.isExecutableFile(atPath: cand) {
                return cand
            }
        }
    }
    return nil
}

private var aiCacheLock = NSLock()
private var cachedPyPath: String?
private var cachedDepsReady: Bool = false
private var lastAiCheckAt: Date = Date.distantPast

private func checkAiReadiness(forceRefresh: Bool = false) -> (pythonInstalled: Bool, bgAvailable: Bool) {
    guard let py = findPythonExecutable() else {
        return (false, false)
    }
    guard let script = findBgWorkerScript() else {
        return (true, false)
    }

    aiCacheLock.lock()
    if !forceRefresh && cachedPyPath == py && (cachedDepsReady || Date().timeIntervalSince(lastAiCheckAt) < 15.0) {
        let ready = cachedDepsReady
        aiCacheLock.unlock()
        return (true, ready)
    }
    aiCacheLock.unlock()

    let p = Process()
    p.executableURL = URL(fileURLWithPath: py)
    p.arguments = [script, "--check"]
    p.standardOutput = Pipe()
    p.standardError = Pipe()
    var ok = false
    do {
        try p.run()
        p.waitUntilExit()
        ok = (p.terminationStatus == 0)
    } catch {
        ok = false
    }

    aiCacheLock.lock()
    cachedPyPath = py
    cachedDepsReady = ok
    lastAiCheckAt = Date()
    aiCacheLock.unlock()
    return (true, ok)
}

private func isBgAvailable() -> Bool {
    return checkAiReadiness().bgAvailable
}

// MARK: - Persistent Python AI Worker Manager

private final class BgJob {
    let id: String
    let inputPath: String
    let outputPath: String
    let mode: String
    let enhanceMode: String
    let watermarkMode: String
    let regions: [[Int]]
    let outputFormat: String
    var previewPath: String?
    var engine = ""
    var cancelled = false
    var onStart: (() -> Void)?
    var onProgress: ((String, Int) -> Void)?
    var onComplete: ((Bool, String?, String?) -> Void)?

    init(id: String, inputPath: String, outputPath: String, mode: String, enhanceMode: String, watermarkMode: String, regions: [[Int]], outputFormat: String) {
        self.id = id
        self.inputPath = inputPath
        self.outputPath = outputPath
        self.mode = mode
        self.enhanceMode = enhanceMode
        self.watermarkMode = watermarkMode
        self.regions = regions
        self.outputFormat = outputFormat
    }
}

private final class BgWorkerClient {
    private let lock = NSCondition()
    private var queue: [BgJob] = []
    private var shuttingDown = false
    private var workerStarted = false
    private var process: Process?
    private var stdinPipe: Pipe?
    private var stdoutHandle: FileHandle?
    private var stdoutBuffer = Data()
    private var lastActivity = Date()

    func enqueue(_ job: BgJob) {
        lock.lock()
        if !shuttingDown {
            queue.append(job)
            if !workerStarted {
                workerStarted = true
                let t = Thread { [weak self] in
                    self?.workerLoop()
                }
                t.start()
            }
            lock.signal()
        }
        lock.unlock()
    }

    func shutdown() {
        lock.lock()
        shuttingDown = true
        for j in queue {
            j.cancelled = true
        }
        queue.removeAll()
        lock.broadcast()
        lock.unlock()
        stopWorkerProcess()
    }

    private func workerLoop() {
        while true {
            lock.lock()
            while queue.isEmpty && !shuttingDown {
                let until = Date(timeIntervalSinceNow: 15.0)
                lock.wait(until: until)
                if queue.isEmpty && !shuttingDown && process != nil {
                    if Date().timeIntervalSince(lastActivity) >= 300.0 {
                        stopWorkerProcess()
                    }
                }
            }
            if shuttingDown {
                lock.unlock()
                break
            }
            let job = queue.removeFirst()
            lock.unlock()

            if job.cancelled { continue }
            processOneJob(job)
        }
        stopWorkerProcess()
    }

    private func ensureWorkerStarted() -> String? {
        if let p = process, p.isRunning, stdinPipe != nil, stdoutHandle != nil {
            return nil
        }
        stopWorkerProcess()

        guard let py = findPythonExecutable() else {
            return "No se encontro python3 instalado"
        }
        guard let script = findBgWorkerScript() else {
            return "No se encontro bg_worker.py"
        }

        let proc = Process()
        proc.executableURL = URL(fileURLWithPath: py)
        proc.arguments = ["-u", script]
        proc.currentDirectoryURL = URL(fileURLWithPath: script).deletingLastPathComponent()

        var env = ProcessInfo.processInfo.environment
        env["PYTHONUTF8"] = "1"
        env["ORT_LOGGING_LEVEL"] = "3"
        proc.environment = env

        let inPipe = Pipe()
        let outPipe = Pipe()
        let errPipe = Pipe()
        proc.standardInput = inPipe
        proc.standardOutput = outPipe
        proc.standardError = errPipe

        // Drain stderr so child never deadlocks on full pipe buffer
        errPipe.fileHandleForReading.readabilityHandler = { handle in
            _ = handle.availableData
        }

        do {
            try proc.run()
        } catch {
            return error.localizedDescription
        }

        process = proc
        stdinPipe = inPipe
        stdoutHandle = outPipe.fileHandleForReading
        stdoutBuffer.removeAll()
        return nil
    }

    private func readStdoutLine() -> String? {
        guard let handle = stdoutHandle else { return nil }
        while true {
            if let nlRange = stdoutBuffer.range(of: Data([0x0A])) {
                let lineData = stdoutBuffer.subdata(in: 0..<nlRange.lowerBound)
                stdoutBuffer.removeSubrange(0..<nlRange.upperBound)
                return String(data: lineData, encoding: .utf8)
            }
            let chunk = handle.availableData
            if chunk.isEmpty {
                return nil
            }
            stdoutBuffer.append(chunk)
        }
    }

    private func processOneJob(_ job: BgJob) {
        job.onStart?()
        if let err = ensureWorkerStarted() {
            job.onComplete?(false, nil, err)
            return
        }

        let req: [String: Any] = [
            "id": job.id,
            "input": job.inputPath,
            "output": job.outputPath,
            "mode": job.mode,
            "enhance": job.enhanceMode,
            "watermark": job.watermarkMode,
            "regions": job.regions,
            "format": job.outputFormat
        ]
        guard let reqData = try? JSONSerialization.data(withJSONObject: req, options: []),
              var lineStr = String(data: reqData, encoding: .utf8) else {
            job.onComplete?(false, nil, "Error serializando solicitud")
            return
        }
        lineStr.append("\n")
        if let bytes = lineStr.data(using: .utf8) {
            stdinPipe?.fileHandleForWriting.write(bytes)
        }
        lastActivity = Date()

        while let line = readStdoutLine() {
            let trimmed = line.trimmingCharacters(in: .whitespacesAndNewlines)
            if trimmed.isEmpty { continue }
            guard let data = trimmed.data(using: .utf8),
                  let evt = (try? JSONSerialization.jsonObject(with: data, options: [])) as? [String: Any] else {
                continue
            }
            let evtName = evt["event"] as? String ?? ""
            if evtName == "loading_model" {
                if !job.cancelled { job.onProgress?("loading_model", 12) }
            } else if evtName == "ready" {
                if !job.cancelled { job.onProgress?("mask", 15) }
            } else if evtName == "progress" {
                if (evt["id"] as? String ?? "") == job.id && !job.cancelled {
                    let stage = evt["stage"] as? String ?? ""
                    let pct = (evt["pct"] as? NSNumber)?.intValue ?? 50
                    job.onProgress?(stage, pct)
                }
            } else if evtName == "done" {
                if (evt["id"] as? String ?? "") == job.id {
                    let ok = evt["ok"] as? Bool ?? false
                    let output = evt["output"] as? String
                    let err = evt["error"] as? String
                    job.previewPath = evt["preview"] as? String
                    job.engine = evt["engine"] as? String ?? ""
                    lastActivity = Date()
                    job.onComplete?(ok, output, err)
                    return
                }
            }
        }

        stopWorkerProcess()
        job.onComplete?(false, nil, "El proceso de IA se cerro inesperadamente")
    }

    private func stopWorkerProcess() {
        if let handle = stdinPipe?.fileHandleForWriting {
            if let bye = "{\"cmd\":\"quit\"}\n".data(using: .utf8) {
                try? handle.write(contentsOf: bye)
            }
            try? handle.close()
        }
        stdinPipe = nil
        stdoutHandle = nil
        if let proc = process {
            if proc.isRunning {
                proc.terminate()
            }
            process = nil
        }
    }
}

// MARK: - Shelf UI (Liquid Glass NSPanel)

private final class ShelfItem {
    let originalPath: String
    var filePath: String
    var activeBgMode = "original"
    var activeEnhanceMode = "off"
    var activeWatermarkMode = "off"
    var activeOutputFormat = "png"
    var regions: [[Int]] = []
    // PNG shown as thumbnail when filePath is an SVG
    var previewPath: String?
    var cachedOutputs: [String: String] = [:]
    var cachedPreviews: [String: String] = [:]
    var activeJob: BgJob?
    var disposed = false
    weak var cardView: ShelfCardView?
    // The open editor listens here; startProcessing reports after updating the card
    var onChange: ((ShelfItemEvent) -> Void)?

    init(originalPath: String) {
        self.originalPath = originalPath
        self.filePath = originalPath
    }
}

private enum ShelfItemEvent {
    case progress(String, Int)
    case completed(ok: Bool, message: String?)
}

private struct ItemSnapshot {
    var bg, enh, wm, fmt: String
    var filePath: String
    var previewPath: String?
    var regions: [[Int]]
}

extension ItemSnapshot {
    fileprivate init(_ item: ShelfItem) {
        self.init(bg: item.activeBgMode, enh: item.activeEnhanceMode, wm: item.activeWatermarkMode, fmt: item.activeOutputFormat,
                  filePath: item.filePath, previewPath: item.previewPath, regions: item.regions)
    }
}

private final class DragAllBadgeView: NSView, NSDraggingSource {
    weak var controller: ShelfController?
    private var downPoint: NSPoint?

    override init(frame frameRect: NSRect) {
        super.init(frame: frameRect)
        wantsLayer = true
        layer?.cornerRadius = 11
        layer?.backgroundColor = NSColor(calibratedRed: 0.04, green: 0.52, blue: 1.0, alpha: 0.92).cgColor
        let lbl = NSTextField(labelWithString: "Todos")
        lbl.font = NSFont.systemFont(ofSize: 11, weight: .bold)
        lbl.textColor = .white
        lbl.alignment = .center
        lbl.frame = NSRect(x: 0, y: 3, width: frameRect.width, height: frameRect.height - 6)
        addSubview(lbl)
    }

    required init?(coder: NSCoder) { fatalError("init(coder:) has not been implemented") }

    func draggingSession(_ session: NSDraggingSession, sourceOperationMaskFor context: NSDraggingContext) -> NSDragOperation {
        return .copy
    }

    override func mouseDown(with event: NSEvent) {
        downPoint = convert(event.locationInWindow, from: nil)
    }

    override func mouseDragged(with event: NSEvent) {
        guard let start = downPoint, let ctrl = controller else { return }
        let cur = convert(event.locationInWindow, from: nil)
        if hypot(cur.x - start.x, cur.y - start.y) < 4 { return }
        downPoint = nil

        let urls = ctrl.readyFileURLs()
        if urls.isEmpty { return }
        var dragItems: [NSDraggingItem] = []
        for url in urls {
            let item = NSDraggingItem(pasteboardWriter: url as NSURL)
            item.setDraggingFrame(bounds, contents: nil)
            dragItems.append(item)
        }
        beginDraggingSession(with: dragItems, event: event, source: self)
    }
}

private final class ShelfCardView: NSView, NSDraggingSource {
    let item: ShelfItem
    weak var controller: ShelfController?

    private let thumbView = NSImageView()
    private let nameLabel = NSTextField(labelWithString: "")
    private let badgeLabel = NSTextField(labelWithString: "")
    private let progressOverlay = NSView()
    private let progressText = NSTextField(labelWithString: "")
    private let progressBar = NSProgressIndicator()
    private let removeButton = NSButton(title: "×", target: nil, action: nil)
    private var downPoint: NSPoint?

    init(item: ShelfItem, controller: ShelfController) {
        self.item = item
        self.controller = controller
        super.init(frame: NSRect(x: 0, y: 0, width: 100, height: 118))

        wantsLayer = true
        layer?.cornerRadius = 12
        layer?.backgroundColor = NSColor(white: 1.0, alpha: 0.08).cgColor
        layer?.borderWidth = 1
        layer?.borderColor = NSColor(white: 1.0, alpha: 0.22).cgColor

        thumbView.frame = NSRect(x: 7, y: 30, width: 86, height: 80)
        thumbView.imageScaling = .scaleProportionallyUpOrDown
        thumbView.wantsLayer = true
        thumbView.layer?.cornerRadius = 8
        thumbView.layer?.backgroundColor = NSColor(calibratedRed: 0.04, green: 0.05, blue: 0.07, alpha: 0.85).cgColor
        addSubview(thumbView)

        progressOverlay.frame = thumbView.frame
        progressOverlay.wantsLayer = true
        progressOverlay.layer?.cornerRadius = 8
        progressOverlay.layer?.backgroundColor = NSColor(calibratedRed: 0.04, green: 0.04, blue: 0.06, alpha: 0.72).cgColor
        progressOverlay.isHidden = true

        progressText.frame = NSRect(x: 4, y: 36, width: 78, height: 18)
        progressText.font = NSFont.systemFont(ofSize: 10.5, weight: .bold)
        progressText.textColor = .white
        progressText.alignment = .center
        progressOverlay.addSubview(progressText)

        progressBar.frame = NSRect(x: 8, y: 12, width: 70, height: 12)
        progressBar.style = .bar
        progressBar.isIndeterminate = false
        progressBar.minValue = 0
        progressBar.maxValue = 100
        progressOverlay.addSubview(progressBar)
        addSubview(progressOverlay)

        badgeLabel.frame = NSRect(x: 10, y: 92, width: 64, height: 15)
        badgeLabel.font = NSFont.systemFont(ofSize: 8.5, weight: .bold)
        badgeLabel.textColor = .white
        badgeLabel.alignment = .center
        badgeLabel.wantsLayer = true
        badgeLabel.layer?.cornerRadius = 6
        badgeLabel.layer?.backgroundColor = NSColor(calibratedRed: 0.06, green: 0.09, blue: 0.16, alpha: 0.85).cgColor
        badgeLabel.isHidden = true
        addSubview(badgeLabel)

        removeButton.frame = NSRect(x: 76, y: 94, width: 18, height: 18)
        removeButton.bezelStyle = .circular
        removeButton.isBordered = false
        removeButton.wantsLayer = true
        removeButton.layer?.cornerRadius = 9
        removeButton.layer?.backgroundColor = NSColor(calibratedRed: 1.0, green: 0.27, blue: 0.23, alpha: 0.85).cgColor
        removeButton.contentTintColor = .white
        removeButton.font = NSFont.systemFont(ofSize: 11, weight: .bold)
        removeButton.target = self
        removeButton.action = #selector(onRemoveClicked)
        addSubview(removeButton)

        nameLabel.frame = NSRect(x: 6, y: 6, width: 88, height: 18)
        nameLabel.font = NSFont.systemFont(ofSize: 10.5, weight: .regular)
        nameLabel.textColor = NSColor(white: 0.95, alpha: 1.0)
        nameLabel.alignment = .center
        nameLabel.lineBreakMode = .byTruncatingMiddle
        addSubview(nameLabel)

        refreshDisplay()
    }

    required init?(coder: NSCoder) { fatalError("init(coder:) has not been implemented") }

    @objc private func onRemoveClicked() {
        controller?.removeItem(item)
    }

    func refreshDisplay() {
        nameLabel.stringValue = URL(fileURLWithPath: item.filePath).lastPathComponent
        thumbView.image = NSImage(contentsOfFile: item.previewPath ?? item.filePath)
        let badge = controller?.buildModeBadge(bg: item.activeBgMode, enh: item.activeEnhanceMode, fmt: item.activeOutputFormat) ?? ""
        if badge.isEmpty {
            badgeLabel.isHidden = true
        } else {
            badgeLabel.stringValue = " \(badge) "
            badgeLabel.sizeToFit()
            let w = min(64, max(28, badgeLabel.frame.width + 6))
            badgeLabel.frame = NSRect(x: 10, y: 92, width: w, height: 15)
            badgeLabel.isHidden = false
        }
    }

    func setProgress(busy: Bool, text: String, pct: Int) {
        progressOverlay.isHidden = !busy
        progressText.stringValue = text
        progressBar.doubleValue = Double(max(4, min(100, pct)))
    }

    func draggingSession(_ session: NSDraggingSession, sourceOperationMaskFor context: NSDraggingContext) -> NSDragOperation {
        return .copy
    }

    override func mouseDown(with event: NSEvent) {
        downPoint = convert(event.locationInWindow, from: nil)
        if event.clickCount == 2 { controller?.openEditor(for: item) }
    }

    override func mouseDragged(with event: NSEvent) {
        guard let start = downPoint, progressOverlay.isHidden else { return }
        let cur = convert(event.locationInWindow, from: nil)
        if hypot(cur.x - start.x, cur.y - start.y) < 4 { return }
        downPoint = nil

        guard FileManager.default.fileExists(atPath: item.filePath) else { return }
        let url = URL(fileURLWithPath: item.filePath) as NSURL
        let dragItem = NSDraggingItem(pasteboardWriter: url)
        dragItem.setDraggingFrame(thumbView.frame, contents: thumbView.image)
        beginDraggingSession(with: [dragItem], event: event, source: self)
    }

    override func menu(for event: NSEvent) -> NSMenu? {
        return controller?.buildContextMenu(for: item)
    }
}

private final class DropContainerView: NSView {
    weak var controller: ShelfController?

    override init(frame frameRect: NSRect) {
        super.init(frame: frameRect)
        registerForDraggedTypes([.fileURL])
    }

    required init?(coder: NSCoder) { fatalError("init(coder:) has not been implemented") }

    override func draggingEntered(_ sender: NSDraggingInfo) -> NSDragOperation {
        return .copy
    }

    override func performDragOperation(_ sender: NSDraggingInfo) -> Bool {
        guard let urls = sender.draggingPasteboard.readObjects(forClasses: [NSURL.self], options: [.urlReadingFileURLsOnly: true]) as? [URL] else {
            return false
        }
        for url in urls {
            controller?.addFile(url.path, bgMode: controller?.currentBgMode ?? "original", enhanceMode: controller?.currentEnhanceMode ?? "off", watermarkMode: controller?.currentWatermarkMode ?? "off", outputFormat: controller?.currentOutputFormat ?? "png")
        }
        return !urls.isEmpty
    }
}

// MARK: - Watermark region editor

/// r and viewImageRect use a top-left origin (the editor view is flipped, so AppKit's Y-up never reaches here).
/// Returns [x,y,w,h] in original oriented pixels, clipped to the image; [0,0,0,0] if nothing is left.
private func viewRectToImageRect(_ r: CGRect, viewImageRect: CGRect, originalSize: CGSize) -> [Int] {
    let c = r.standardized.intersection(viewImageRect)
    if c.isNull || c.isEmpty || viewImageRect.width <= 0 || viewImageRect.height <= 0 { return [0, 0, 0, 0] }
    let sx = originalSize.width / viewImageRect.width
    let sy = originalSize.height / viewImageRect.height
    let x0 = Int(((c.minX - viewImageRect.minX) * sx).rounded())
    let y0 = Int(((c.minY - viewImageRect.minY) * sy).rounded())
    let x1 = Int(((c.maxX - viewImageRect.minX) * sx).rounded())
    let y1 = Int(((c.maxY - viewImageRect.minY) * sy).rounded())
    return [x0, y0, x1 - x0, y1 - y0]
}

/// Pixel size after EXIF orientation (what the worker sees after exif_transpose).
private func orientedPixelSize(_ path: String) -> CGSize? {
    guard let src = CGImageSourceCreateWithURL(URL(fileURLWithPath: path) as CFURL, nil),
          let props = CGImageSourceCopyPropertiesAtIndex(src, 0, nil) as? [CFString: Any],
          let w = props[kCGImagePropertyPixelWidth] as? Int,
          let h = props[kCGImagePropertyPixelHeight] as? Int, w > 0, h > 0 else { return nil }
    let o = props[kCGImagePropertyOrientation] as? Int ?? 1
    return (5...8).contains(o) ? CGSize(width: h, height: w) : CGSize(width: w, height: h)
}

private final class WatermarkCanvasView: NSView {
    var image: NSImage { didSet { needsDisplay = true } }
    let originalSize: CGSize
    var existing: [[Int]] { didSet { needsDisplay = true } }
    enum Tool { case rect, brush }
    var tool: Tool = .rect
    var brushSize: CGFloat = 16  // view points
    /// Each draft is one rectangle or one brush stroke (a run of square dabs); undo/remove work per stroke
    private(set) var strokes: [[CGRect]] = [] { didSet { needsDisplay = true; onDraftsChanged?() } }
    var newRects: [CGRect] { strokes.flatMap { $0 } }
    var onDraftsChanged: (() -> Void)?
    private var dragStart: NSPoint?
    private var dragRect: CGRect?
    private var lastDab: NSPoint?
    private var strokeEnd: NSPoint?  // Shift+click draws a straight stroke from here

    func removeDrafts(where pred: (CGRect) -> Bool) {
        strokes = strokes.map { $0.filter { !pred($0) } }.filter { !$0.isEmpty }
    }

    func undoStroke() { if !strokes.isEmpty { strokes.removeLast() } }

    private func paint(to p: NSPoint) {
        // A dab every third of the brush so the stroke has no gaps
        let step = max(brushSize / 3, 1)
        var pts = [p]
        if let from = lastDab {
            let d = hypot(p.x - from.x, p.y - from.y)
            guard d >= step else { return }
            pts = (1...Int(d / step)).map { i in
                let t = CGFloat(i) * step / d
                return NSPoint(x: from.x + (p.x - from.x) * t, y: from.y + (p.y - from.y) * t)
            }
        }
        var dabs: [CGRect] = []
        for q in pts {
            let r = CGRect(x: q.x - brushSize / 2, y: q.y - brushSize / 2, width: brushSize, height: brushSize).intersection(imageRect)
            if !r.isNull, r.width >= 1, r.height >= 1 { dabs.append(r) }
        }
        lastDab = pts.last
        if !dabs.isEmpty, !strokes.isEmpty { strokes[strokes.count - 1].append(contentsOf: dabs) }
    }

    init(frame: NSRect, image: NSImage, originalSize: CGSize, existing: [[Int]]) {
        self.image = image
        self.originalSize = originalSize
        self.existing = existing
        super.init(frame: frame)
    }

    required init?(coder: NSCoder) { fatalError("init(coder:) has not been implemented") }

    override var isFlipped: Bool { true }
    override var mouseDownCanMoveWindow: Bool { false }

    var imageRect: CGRect {
        let s = image.size
        guard s.width > 0, s.height > 0 else { return .zero }
        let k = min(bounds.width / s.width, bounds.height / s.height)
        let w = s.width * k, h = s.height * k
        return CGRect(x: (bounds.width - w) / 2, y: (bounds.height - h) / 2, width: w, height: h)
    }

    override func draw(_ dirtyRect: NSRect) {
        let ir = imageRect
        image.draw(in: ir, from: .zero, operation: .sourceOver, fraction: 1, respectFlipped: true, hints: nil)
        let saved = existing.compactMap { r -> CGRect? in
            guard r.count == 4, originalSize.width > 0, originalSize.height > 0 else { return nil }
            let kx = ir.width / originalSize.width, ky = ir.height / originalSize.height
            return CGRect(x: ir.minX + CGFloat(r[0]) * kx, y: ir.minY + CGFloat(r[1]) * ky, width: CGFloat(r[2]) * kx, height: CGFloat(r[3]) * ky)
        }
        let drafts = newRects + (dragRect.map { [$0] } ?? [])
        // Saved regions faint, drafts (removable) strong; filled as one union so overlapping dabs don't darken
        for (rs, alpha) in [(saved, CGFloat(0.14)), (drafts, CGFloat(0.35))] where !rs.isEmpty {
            let p = NSBezierPath()
            p.windingRule = .nonZero
            rs.forEach { p.appendRect($0) }
            NSColor.systemRed.withAlphaComponent(alpha).setFill()
            p.fill()
        }
        // Outline rectangles only: brush dabs read as a painted stroke
        NSColor.systemRed.withAlphaComponent(0.9).setStroke()
        for r in strokes.filter({ $0.count == 1 }).map({ $0[0] }) + (dragRect.map { [$0] } ?? []) {
            let p = NSBezierPath(rect: r.insetBy(dx: 0.5, dy: 0.5))
            p.lineWidth = 1
            p.stroke()
        }
    }

    override func mouseDown(with event: NSEvent) {
        let p = convert(event.locationInWindow, from: nil)
        dragStart = p
        dragRect = nil
        if tool == .brush {
            let straight = event.modifierFlags.contains(.shift) && strokeEnd != nil
            lastDab = straight ? strokeEnd : nil
            strokes.append([])
            paint(to: p)
        }
    }

    override func mouseDragged(with event: NSEvent) {
        guard let s = dragStart else { return }
        let p = convert(event.locationInWindow, from: nil)
        if tool == .brush { paint(to: p); return }
        let r = CGRect(x: min(s.x, p.x), y: min(s.y, p.y), width: abs(p.x - s.x), height: abs(p.y - s.y)).intersection(imageRect)
        dragRect = r.isNull ? nil : r
        needsDisplay = true
    }

    override func mouseUp(with event: NSEvent) {
        if tool == .brush, let d = lastDab { strokeEnd = d }
        defer { dragStart = nil; dragRect = nil; lastDab = nil; needsDisplay = true }
        if tool == .brush {
            if strokes.last?.isEmpty == true { strokes.removeLast() }
            return
        }
        if let r = dragRect, r.width >= 4, r.height >= 4 {
            strokes.append([r])
        } else if let s = dragStart, let i = strokes.lastIndex(where: { $0.contains { $0.contains(s) } }) {
            // Plain click removes a new rectangle or stroke; existing regions stay (regions only accumulate)
            strokes.remove(at: i)
        }
    }
}

/// "Editar imagen": per-image options with live preview. Cancel (Esc / close box) restores the snapshot taken at open.
private final class ImageEditorWindow: NSWindow {
    let item: ShelfItem
    private weak var controller: ShelfController?
    private let snapshot: ItemSnapshot
    private let canvas: WatermarkCanvasView
    private var segments: [(NSSegmentedControl, [String])] = []
    private let statusLabel = NSTextField(labelWithString: "")
    private let overlay = NSTextField(labelWithString: "")
    private let eraseBtn = NSButton(title: "Borrar marcas", target: nil, action: nil)
    private let toolSeg = NSSegmentedControl(labels: ["Rectángulo", "Pincel"], trackingMode: .selectOne, target: nil, action: nil)
    private let sizeSlider = NSSlider(value: 16, minValue: 2, maxValue: 60, target: nil, action: nil)
    private let undoBtn = NSButton(title: "Deshacer", target: nil, action: nil)
    private var done = false
    private var dirty = false
    private var closed = false
    var onClosed: (() -> Void)?

    /// What NSImage may show: the PNG preview or the output itself, never an .svg
    private static func displayPath(_ item: ShelfItem) -> String? {
        let p = item.previewPath ?? item.filePath
        return p.lowercased().hasSuffix(".svg") ? nil : p
    }

    /// initialModes (bg, enh, wm, fmt) only preselects the segments; the snapshot is still the item's real state
    init?(item: ShelfItem, controller: ShelfController, initialModes: [String]? = nil) {
        guard let size = orientedPixelSize(item.originalPath),
              let img = NSImage(contentsOfFile: ImageEditorWindow.displayPath(item) ?? item.originalPath),
              img.size.width > 0, img.size.height > 0 else { return nil }
        self.item = item
        self.controller = controller
        snapshot = ItemSnapshot(item)
        let width: CGFloat = 900
        let height: CGFloat = 600
        let barH: CGFloat = 52
        let sideW: CGFloat = 230
        let canvasFrame = NSRect(x: 12, y: barH, width: width - sideW - 36, height: height - barH - 34)
        canvas = WatermarkCanvasView(frame: canvasFrame, image: img, originalSize: size, existing: item.regions)
        super.init(contentRect: NSRect(x: 0, y: 0, width: width, height: height),
                   styleMask: [.titled, .closable, .fullSizeContentView],
                   backing: .buffered, defer: false)
        title = "Editar imagen"
        titlebarAppearsTransparent = true
        isReleasedWhenClosed = false
        // One level above the shelf panel (.floating) so showShelfAt never covers it
        level = NSWindow.Level(rawValue: NSWindow.Level.floating.rawValue + 1)
        isOpaque = false
        backgroundColor = .clear

        let glass = NSVisualEffectView(frame: NSRect(x: 0, y: 0, width: width, height: height))
        glass.material = .hudWindow
        glass.blendingMode = .behindWindow
        glass.state = .active
        glass.appearance = NSAppearance(named: .darkAqua)
        glass.wantsLayer = true
        glass.layer?.cornerRadius = 14
        glass.layer?.masksToBounds = true
        glass.layer?.borderWidth = 1
        glass.layer?.borderColor = NSColor(white: 1.0, alpha: 0.25).cgColor
        glass.addSubview(canvas)

        overlay.frame = NSRect(x: canvasFrame.midX - 90, y: canvasFrame.midY - 14, width: 180, height: 28)
        overlay.alignment = .center
        overlay.font = NSFont.systemFont(ofSize: 14, weight: .semibold)
        overlay.textColor = .white
        overlay.wantsLayer = true
        overlay.layer?.cornerRadius = 8
        overlay.layer?.backgroundColor = NSColor(white: 0, alpha: 0.55).cgColor
        overlay.isHidden = true
        glass.addSubview(overlay)

        // Same option sets as the shelf rows
        let rows: [(String, [String], [String], String)] = [
            ("Fondo", ["Original", "Blanco", "Sin fondo"], ["original", "white", "transparent"], item.activeBgMode),
            ("HD", ["Off", "1×", "2×", "4×"], ["off", "1x", "2x", "4x"], item.activeEnhanceMode),
            ("Marca", ["Off", "Auto"], ["off", "auto"], item.activeWatermarkMode),
            ("Formato", ["PNG", "SVG"], ["png", "svg"], item.activeOutputFormat),
        ]
        let sideX = width - sideW - 12
        var y = height - 60
        for (label, labels, modes, _) in rows {
            let lbl = NSTextField(labelWithString: label)
            lbl.frame = NSRect(x: sideX, y: y, width: sideW, height: 16)
            lbl.font = NSFont.systemFont(ofSize: 11, weight: .semibold)
            lbl.textColor = NSColor(white: 0.85, alpha: 1.0)
            glass.addSubview(lbl)
            let seg = NSSegmentedControl(labels: labels, trackingMode: .selectOne, target: nil, action: #selector(onSegmentChanged))
            seg.target = self
            seg.frame = NSRect(x: sideX, y: y - 30, width: sideW, height: 26)
            glass.addSubview(seg)
            segments.append((seg, modes))
            y -= 66
        }
        syncSegments(initialModes)

        let toolLbl = NSTextField(labelWithString: "Herramienta")
        toolLbl.frame = NSRect(x: sideX, y: y, width: sideW, height: 16)
        toolLbl.font = NSFont.systemFont(ofSize: 11, weight: .semibold)
        toolLbl.textColor = NSColor(white: 0.85, alpha: 1.0)
        glass.addSubview(toolLbl)
        toolSeg.frame = NSRect(x: sideX, y: y - 30, width: sideW, height: 26)
        toolSeg.selectedSegment = 0
        toolSeg.target = self
        toolSeg.action = #selector(onToolChanged)
        glass.addSubview(toolSeg)
        sizeSlider.frame = NSRect(x: sideX, y: y - 60, width: sideW - 96, height: 24)
        sizeSlider.target = self
        sizeSlider.action = #selector(onSizeChanged)
        glass.addSubview(sizeSlider)
        undoBtn.frame = NSRect(x: sideX + sideW - 90, y: y - 60, width: 90, height: 24)
        undoBtn.bezelStyle = .rounded
        undoBtn.controlSize = .small
        undoBtn.target = self
        undoBtn.action = #selector(onUndo)
        undoBtn.isEnabled = false
        glass.addSubview(undoBtn)
        canvas.brushSize = CGFloat(sizeSlider.doubleValue)
        onToolChanged()
        y -= 66

        let hint = NSTextField(wrappingLabelWithString: "Pinta sobre la marca y pulsa «Borrar marcas» · Mayús+clic: línea recta desde el último trazo · clic en modo Rectángulo quita una marca nueva")
        hint.frame = NSRect(x: sideX, y: y - 50, width: sideW, height: 44)
        hint.font = NSFont.systemFont(ofSize: 10, weight: .regular)
        hint.textColor = NSColor(white: 0.75, alpha: 1.0)
        glass.addSubview(hint)

        statusLabel.frame = NSRect(x: 14, y: 18, width: width - 430, height: 16)
        statusLabel.font = NSFont.systemFont(ofSize: 11, weight: .regular)
        statusLabel.textColor = NSColor(white: 0.85, alpha: 1.0)
        statusLabel.lineBreakMode = .byTruncatingTail
        glass.addSubview(statusLabel)

        let cancelBtn = NSButton(title: "Cancelar", target: nil, action: #selector(onCancel))
        cancelBtn.keyEquivalent = "\u{1b}"
        let okBtn = NSButton(title: "Listo", target: nil, action: #selector(onDone))
        okBtn.keyEquivalent = "\r"
        eraseBtn.action = #selector(onErase)
        eraseBtn.isEnabled = false
        for (b, x, w) in [(eraseBtn, width - 400, CGFloat(130)), (cancelBtn, width - 260, CGFloat(110)), (okBtn, width - 140, CGFloat(126))] {
            b.frame = NSRect(x: x, y: 12, width: w, height: 28)
            b.target = self
            b.bezelStyle = .rounded
            glass.addSubview(b)
        }
        canvas.onDraftsChanged = { [weak self] in
            guard let self = self else { return }
            self.eraseBtn.isEnabled = !self.canvas.strokes.isEmpty
            self.undoBtn.isEnabled = !self.canvas.strokes.isEmpty
        }
        if ImageEditorWindow.displayPath(item) == nil { statusLabel.stringValue = "Vista previa no disponible para este formato" }

        contentView = glass
        center()
        item.onChange = { [weak self] ev in self?.handle(ev) }
    }

    private func syncSegments(_ preset: [String]? = nil) {
        let values = preset ?? [item.activeBgMode, item.activeEnhanceMode, item.activeWatermarkMode, item.activeOutputFormat]
        for ((seg, modes), v) in zip(segments, values) { seg.selectedSegment = modes.firstIndex(of: v) ?? 0 }
    }

    private func selectedModes() -> [String] {
        return segments.map { seg, modes in modes[max(0, min(modes.count - 1, seg.selectedSegment))] }
    }

    private func process(regions: [[Int]]?) {
        let m = selectedModes()
        dirty = true
        controller?.startProcessing(item: item, bgMode: m[0], enhanceMode: m[1], watermarkMode: m[2], outputFormat: m[3], regions: regions)
    }

    @objc private func onSegmentChanged() {
        // Drafts stay drafts: nil keeps saved regions (or those of a pending Borrar marcas job)
        process(regions: nil)
    }

    @objc private func onErase() {
        let ir = canvas.imageRect
        let new = canvas.newRects
            .map { viewRectToImageRect($0, viewImageRect: ir, originalSize: canvas.originalSize) }
            .filter { $0[2] > 0 && $0[3] > 0 }
        if !new.isEmpty { process(regions: item.regions + new) }
    }

    private func handle(_ ev: ShelfItemEvent) {
        switch ev {
        case .progress(_, let pct):
            let t = "Procesando… \(pct)%"
            overlay.stringValue = t
            overlay.isHidden = false
            statusLabel.stringValue = t
        case .completed(let ok, let message):
            overlay.isHidden = true
            if ok {
                // Drafts the job adopted are now saved regions
                let ir = canvas.imageRect
                canvas.removeDrafts { item.regions.contains(viewRectToImageRect($0, viewImageRect: ir, originalSize: canvas.originalSize)) }
            }
            canvas.existing = item.regions
            syncSegments()
            let path = ImageEditorWindow.displayPath(item)
            if let p = path, let img = NSImage(contentsOfFile: p), img.size.width > 0 { canvas.image = img }
            statusLabel.stringValue = message ?? (path == nil ? "Vista previa no disponible para este formato" : "Listo")
        }
    }

    @objc private func onToolChanged() {
        canvas.tool = toolSeg.selectedSegment == 1 ? .brush : .rect
        sizeSlider.isEnabled = canvas.tool == .brush
    }

    @objc private func onSizeChanged() { canvas.brushSize = CGFloat(sizeSlider.doubleValue) }

    @objc private func onUndo() { canvas.undoStroke() }

    @objc private func onCancel() { close() }

    @objc private func onDone() { finish() }

    /// Close keeping the item as it is (Listo, another editor opening, item removed)
    func finish() {
        done = true
        close()
    }

    override func close() {
        if closed { return }
        closed = true
        item.onChange = nil
        // Cancel with no changes leaves the item (and any shelf job) alone
        if !done && dirty { controller?.restore(item, to: snapshot) }
        // Last strong ref may drop inside onClosed: don't touch self after it
        let cb = onClosed
        onClosed = nil
        super.close()
        cb?()
    }
}

private final class ShelfController: NSObject {
    var currentBgMode = "original"
    var currentEnhanceMode = "off"
    var currentWatermarkMode = "off"
    var currentOutputFormat = "png"
    let worker = BgWorkerClient()

    private var panel: NSPanel?
    private var bgSegment: NSSegmentedControl?
    private var enhSegment: NSSegmentedControl?
    private var wmSegment: NSSegmentedControl?
    private var fmtSegment: NSSegmentedControl?
    private var countLabel: NSTextField?
    private var footerLabel: NSTextField?
    private var emptyLabel: NSTextField?
    private var gridContainer: NSView?
    private var items: [ShelfItem] = []
    private var imageEditor: ImageEditorWindow?

    private func ensurePanel() {
        if panel != nil { return }

        let width: CGFloat = 356
        let height: CGFloat = 392
        let p = NSPanel(
            contentRect: NSRect(x: 200, y: 200, width: width, height: height),
            styleMask: [.borderless, .nonactivatingPanel],
            backing: .buffered,
            defer: false
        )
        p.isFloatingPanel = true
        p.level = .floating
        p.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary]
        p.isOpaque = false
        p.backgroundColor = .clear
        p.hasShadow = true
        p.isMovableByWindowBackground = true

        let glass = NSVisualEffectView(frame: NSRect(x: 0, y: 0, width: width, height: height))
        glass.material = .hudWindow
        glass.blendingMode = .behindWindow
        glass.state = .active
        glass.appearance = NSAppearance(named: .darkAqua)
        glass.wantsLayer = true
        glass.layer?.cornerRadius = 14
        glass.layer?.masksToBounds = true
        glass.layer?.borderWidth = 1
        glass.layer?.borderColor = NSColor(white: 1.0, alpha: 0.25).cgColor

        let dropRoot = DropContainerView(frame: glass.bounds)
        dropRoot.controller = self
        glass.addSubview(dropRoot)

        // Header
        let titleLbl = NSTextField(labelWithString: "DragImage")
        titleLbl.frame = NSRect(x: 14, y: height - 34, width: 92, height: 20)
        titleLbl.font = NSFont.systemFont(ofSize: 13, weight: .bold)
        titleLbl.textColor = .white
        dropRoot.addSubview(titleLbl)

        let cnt = NSTextField(labelWithString: "0")
        cnt.frame = NSRect(x: 108, y: height - 33, width: 28, height: 18)
        cnt.font = NSFont.systemFont(ofSize: 11, weight: .bold)
        cnt.textColor = NSColor(white: 0.9, alpha: 1.0)
        cnt.alignment = .center
        cnt.wantsLayer = true
        cnt.layer?.cornerRadius = 9
        cnt.layer?.backgroundColor = NSColor(white: 1.0, alpha: 0.14).cgColor
        dropRoot.addSubview(cnt)
        countLabel = cnt

        let dragAll = DragAllBadgeView(frame: NSRect(x: 170, y: height - 35, width: 64, height: 22))
        dragAll.controller = self
        dropRoot.addSubview(dragAll)

        let clearBtn = NSButton(title: "Limpiar", target: self, action: #selector(onClearClicked))
        clearBtn.frame = NSRect(x: 240, y: height - 36, width: 68, height: 24)
        clearBtn.bezelStyle = .rounded
        dropRoot.addSubview(clearBtn)

        let closeBtn = NSButton(title: "×", target: self, action: #selector(onCloseClicked))
        closeBtn.frame = NSRect(x: 314, y: height - 35, width: 26, height: 22)
        closeBtn.bezelStyle = .circular
        dropRoot.addSubview(closeBtn)

        // Mode bars
        let bgSeg = NSSegmentedControl(labels: ["Original", "Blanco", "Sin fondo"], trackingMode: .selectOne, target: self, action: #selector(onBgSegmentChanged(_:)))
        bgSeg.frame = NSRect(x: 12, y: height - 72, width: width - 24, height: 26)
        bgSegment = bgSeg
        dropRoot.addSubview(bgSeg)

        let enhSeg = NSSegmentedControl(labels: ["IA Off", "1x", "2x", "4x"], trackingMode: .selectOne, target: self, action: #selector(onEnhanceSegmentChanged(_:)))
        enhSeg.frame = NSRect(x: 12, y: height - 102, width: width - 24, height: 24)
        enhSegment = enhSeg
        dropRoot.addSubview(enhSeg)

        let half = (width - 32) / 2
        let wmSeg = NSSegmentedControl(labels: ["Marca Off", "Marca Auto"], trackingMode: .selectOne, target: self, action: #selector(onWatermarkSegmentChanged(_:)))
        wmSeg.frame = NSRect(x: 12, y: height - 132, width: half, height: 24)
        wmSegment = wmSeg
        dropRoot.addSubview(wmSeg)

        let fmtSeg = NSSegmentedControl(labels: ["PNG", "SVG"], trackingMode: .selectOne, target: self, action: #selector(onFormatSegmentChanged(_:)))
        fmtSeg.frame = NSRect(x: 20 + half, y: height - 132, width: half, height: 24)
        fmtSegment = fmtSeg
        dropRoot.addSubview(fmtSeg)

        // Scroll grid
        let scroll = NSScrollView(frame: NSRect(x: 10, y: 32, width: width - 20, height: height - 172))
        scroll.drawsBackground = false
        scroll.hasVerticalScroller = true
        let doc = NSView(frame: NSRect(x: 0, y: 0, width: width - 20, height: height - 172))
        scroll.documentView = doc
        gridContainer = doc
        dropRoot.addSubview(scroll)

        let empty = NSTextField(labelWithString: "Suelta imágenes aquí\no usa Alt+Clic / clic derecho en Chrome")
        empty.frame = NSRect(x: 16, y: 76, width: width - 52, height: 48)
        empty.alignment = .center
        empty.textColor = NSColor(white: 0.78, alpha: 1.0)
        empty.font = NSFont.systemFont(ofSize: 12, weight: .medium)
        doc.addSubview(empty)
        emptyLabel = empty

        // Footer
        let footer = NSTextField(labelWithString: "Arrastra cualquier miniatura a tu editor favorito")
        footer.frame = NSRect(x: 12, y: 7, width: width - 24, height: 18)
        footer.alignment = .center
        footer.font = NSFont.systemFont(ofSize: 11, weight: .regular)
        footer.textColor = NSColor(white: 0.85, alpha: 1.0)
        footer.lineBreakMode = .byTruncatingTail
        dropRoot.addSubview(footer)
        footerLabel = footer

        p.contentView = glass
        panel = p
        syncModeSegments()
    }

    @objc private func onClearClicked() {
        clearItems()
    }

    @objc private func onCloseClicked() {
        panel?.orderOut(nil)
    }

    @objc private func onBgSegmentChanged(_ sender: NSSegmentedControl) {
        let modes = ["original", "white", "transparent"]
        let idx = sender.selectedSegment
        if idx >= 0 && idx < modes.count {
            currentBgMode = modes[idx]
            sendNativeMessage(["type": "BG_MODE_CHANGED", "bgMode": currentBgMode])
            updateModeHint()
        }
    }

    @objc private func onEnhanceSegmentChanged(_ sender: NSSegmentedControl) {
        let modes = ["off", "1x", "2x", "4x"]
        let idx = sender.selectedSegment
        if idx >= 0 && idx < modes.count {
            currentEnhanceMode = modes[idx]
            sendNativeMessage(["type": "ENHANCE_MODE_CHANGED", "enhanceMode": currentEnhanceMode])
            updateModeHint()
        }
    }

    @objc private func onWatermarkSegmentChanged(_ sender: NSSegmentedControl) {
        currentWatermarkMode = sender.selectedSegment == 1 ? "auto" : "off"
        sendNativeMessage(["type": "WATERMARK_MODE_CHANGED", "watermarkMode": currentWatermarkMode])
        updateModeHint()
    }

    @objc private func onFormatSegmentChanged(_ sender: NSSegmentedControl) {
        currentOutputFormat = sender.selectedSegment == 1 ? "svg" : "png"
        sendNativeMessage(["type": "OUTPUT_FORMAT_CHANGED", "outputFormat": currentOutputFormat])
        updateModeHint()
    }

    func setModesFromHost(bgMode: String?, enhanceMode: String?, watermarkMode: String? = nil, outputFormat: String? = nil) {
        if let bg = bgMode { currentBgMode = normalizeBgMode(bg) }
        if let enh = enhanceMode { currentEnhanceMode = normalizeEnhanceMode(enh) }
        if let wm = watermarkMode { currentWatermarkMode = normalizeWatermarkMode(wm) }
        if let fmt = outputFormat { currentOutputFormat = normalizeOutputFormat(fmt) }
        syncModeSegments()
        updateModeHint()
    }

    private func syncModeSegments() {
        let bgIdx = currentBgMode == "white" ? 1 : (currentBgMode == "transparent" ? 2 : 0)
        bgSegment?.selectedSegment = bgIdx
        let enhIdx = currentEnhanceMode == "1x" ? 1 : (currentEnhanceMode == "2x" ? 2 : (currentEnhanceMode == "4x" ? 3 : 0))
        enhSegment?.selectedSegment = enhIdx
        wmSegment?.selectedSegment = currentWatermarkMode == "auto" ? 1 : 0
        fmtSegment?.selectedSegment = currentOutputFormat == "svg" ? 1 : 0
    }

    private func updateModeHint() {
        if currentBgMode == "original" && currentEnhanceMode == "off" && currentWatermarkMode == "off" && currentOutputFormat == "png" {
            footerLabel?.stringValue = "Arrastra cualquier miniatura a tu editor favorito"
        } else if !isBgAvailable() {
            footerLabel?.stringValue = "python3/rembg no detectado; usando Original"
        } else {
            footerLabel?.stringValue = "Modo activo: \(currentBgMode) | IA: \(currentEnhanceMode) | Marca: \(currentWatermarkMode) | \(currentOutputFormat.uppercased())"
        }
    }

    func showShelfAt(x: Int?, y: Int?) {
        ensurePanel()
        guard let p = panel else { return }
        if let screen = NSScreen.main {
            let area = screen.visibleFrame
            var tx = area.maxX - p.frame.width - 24
            var ty = area.minY + 24
            if let px = x, let py = y {
                tx = CGFloat(px) + 18
                ty = screen.frame.height - CGFloat(py) - (p.frame.height / 2)
            }
            tx = max(area.minX + 8, min(area.maxX - p.frame.width - 8, tx))
            ty = max(area.minY + 8, min(area.maxY - p.frame.height - 8, ty))
            p.setFrameOrigin(NSPoint(x: tx, y: ty))
        }
        p.orderFront(nil)
    }

    func hideShelf() {
        panel?.orderOut(nil)
    }

    func toggleShelf(x: Int?, y: Int?) {
        if let p = panel, p.isVisible {
            p.orderOut(nil)
        } else {
            showShelfAt(x: x, y: y)
        }
    }

    @discardableResult
    func addFile(_ path: String, bgMode: String, enhanceMode: String, watermarkMode: String, outputFormat: String, process: Bool = true) -> ShelfItem? {
        guard FileManager.default.fileExists(atPath: path) else { return nil }
        if items.contains(where: { $0.originalPath == path || $0.filePath == path }) {
            return nil
        }
        ensurePanel()
        let item = ShelfItem(originalPath: path)
        let card = ShelfCardView(item: item, controller: self)
        item.cardView = card
        items.append(item)
        gridContainer?.addSubview(card)
        layoutCards()

        let bg = normalizeBgMode(bgMode)
        let enh = normalizeEnhanceMode(enhanceMode)
        let wm = normalizeWatermarkMode(watermarkMode)
        let fmt = normalizeOutputFormat(outputFormat)
        if process && (bg != "original" || enh != "off" || wm != "off" || fmt != "png") && isBgAvailable() {
            startProcessing(item: item, bgMode: bg, enhanceMode: enh, watermarkMode: wm, outputFormat: fmt)
        }
        return item
    }

    func removeItem(_ item: ShelfItem) {
        if imageEditor?.item === item { imageEditor?.finish() }
        item.disposed = true
        item.activeJob?.cancelled = true
        item.cardView?.removeFromSuperview()
        items.removeAll(where: { $0 === item })
        layoutCards()
    }

    func clearItems() {
        imageEditor?.finish()
        for item in items {
            item.disposed = true
            item.activeJob?.cancelled = true
            item.cardView?.removeFromSuperview()
        }
        items.removeAll()
        layoutCards()
    }

    private func layoutCards() {
        countLabel?.stringValue = "\(items.count)"
        emptyLabel?.isHidden = !items.isEmpty
        guard let doc = gridContainer else { return }
        let cols = 3
        let cardW: CGFloat = 100
        let cardH: CGFloat = 118
        let gap: CGFloat = 8
        let rows = max(1, (items.count + cols - 1) / cols)
        let totalH = max(220, CGFloat(rows) * (cardH + gap) + 12)
        doc.frame = NSRect(x: 0, y: 0, width: doc.frame.width, height: totalH)
        for (i, item) in items.enumerated() {
            let col = i % cols
            let row = i / cols
            let x = 8 + CGFloat(col) * (cardW + gap)
            let y = totalH - CGFloat(row + 1) * (cardH + gap)
            item.cardView?.frame = NSRect(x: x, y: y, width: cardW, height: cardH)
        }
    }

    func readyFileURLs() -> [URL] {
        return items.compactMap { FileManager.default.fileExists(atPath: $0.filePath) ? URL(fileURLWithPath: $0.filePath) : nil }
    }

    func buildModeBadge(bg: String, enh: String, fmt: String) -> String {
        let svg = fmt == "svg"
        var base = ""
        if bg == "transparent" { base = svg ? "SVG" : "PNG" }
        else if bg == "white" { base = svg ? "BLANCO SVG" : "BLANCO" }
        else if svg { base = "SVG" }
        if enh != "off" {
            let up = enh.uppercased()
            return base.isEmpty ? "HD \(up)" : "\(base) \(up)"
        }
        return base
    }

    func buildContextMenu(for item: ShelfItem) -> NSMenu {
        let menu = NSMenu()
        let edit = NSMenuItem(title: "Editar…", action: #selector(onMarkWatermark(_:)), keyEquivalent: "")
        edit.target = self
        edit.representedObject = item
        menu.addItem(edit)
        menu.addItem(.separator())
        let bgChoices: [(String, String)] = [("Original", "original"), ("Fondo blanco", "white"), ("Sin fondo (Transparente)", "transparent")]
        for (title, val) in bgChoices {
            let mi = NSMenuItem(title: title, action: #selector(onContextAction(_:)), keyEquivalent: "")
            mi.target = self
            mi.representedObject = [item, "bg", val]
            mi.state = (item.activeBgMode == val) ? .on : .off
            menu.addItem(mi)
        }
        menu.addItem(.separator())
        let enhChoices: [(String, String)] = [("Mejorar: Off", "off"), ("Mejorar: 1x", "1x"), ("Mejorar: 2x", "2x"), ("Mejorar: 4x", "4x")]
        for (title, val) in enhChoices {
            let mi = NSMenuItem(title: title, action: #selector(onContextAction(_:)), keyEquivalent: "")
            mi.target = self
            mi.representedObject = [item, "enh", val]
            mi.state = (item.activeEnhanceMode == val) ? .on : .off
            menu.addItem(mi)
        }
        menu.addItem(.separator())
        let wmChoices: [(String, String)] = [("Marca de agua: Off", "off"), ("Marca de agua: Auto", "auto")]
        for (title, val) in wmChoices {
            let mi = NSMenuItem(title: title, action: #selector(onContextAction(_:)), keyEquivalent: "")
            mi.target = self
            mi.representedObject = [item, "wm", val]
            mi.state = (item.activeWatermarkMode == val) ? .on : .off
            menu.addItem(mi)
        }
        let mark = NSMenuItem(title: "Marcar marca de agua…", action: #selector(onMarkWatermark(_:)), keyEquivalent: "")
        mark.target = self
        mark.representedObject = item
        menu.addItem(mark)
        menu.addItem(.separator())
        let fmtChoices: [(String, String)] = [("Formato: PNG", "png"), ("Formato: SVG", "svg")]
        for (title, val) in fmtChoices {
            let mi = NSMenuItem(title: title, action: #selector(onContextAction(_:)), keyEquivalent: "")
            mi.target = self
            mi.representedObject = [item, "fmt", val]
            mi.state = (item.activeOutputFormat == val) ? .on : .off
            menu.addItem(mi)
        }
        menu.addItem(.separator())
        let rm = NSMenuItem(title: "Quitar del estante", action: #selector(onContextAction(_:)), keyEquivalent: "")
        rm.target = self
        rm.representedObject = [item, "rm", ""]
        menu.addItem(rm)
        return menu
    }

    @objc private func onContextAction(_ sender: NSMenuItem) {
        guard let arr = sender.representedObject as? [Any],
              arr.count == 3,
              let item = arr[0] as? ShelfItem,
              let kind = arr[1] as? String,
              let val = arr[2] as? String else {
            return
        }
        if kind == "rm" {
            removeItem(item)
        } else if kind == "bg" {
            startProcessing(item: item, bgMode: val, enhanceMode: item.activeEnhanceMode, watermarkMode: item.activeWatermarkMode, outputFormat: item.activeOutputFormat)
        } else if kind == "enh" {
            startProcessing(item: item, bgMode: item.activeBgMode, enhanceMode: val, watermarkMode: item.activeWatermarkMode, outputFormat: item.activeOutputFormat)
        } else if kind == "wm" {
            startProcessing(item: item, bgMode: item.activeBgMode, enhanceMode: item.activeEnhanceMode, watermarkMode: val, outputFormat: item.activeOutputFormat)
        } else if kind == "fmt" {
            startProcessing(item: item, bgMode: item.activeBgMode, enhanceMode: item.activeEnhanceMode, watermarkMode: item.activeWatermarkMode, outputFormat: val)
        }
    }

    @objc private func onMarkWatermark(_ sender: NSMenuItem) {
        guard let item = sender.representedObject as? ShelfItem else { return }
        openEditor(for: item)
    }

    func openEditor(for item: ShelfItem, initialModes: [String]? = nil) {
        // Same item: bring the open editor back instead of committing and re-snapshotting
        if let e = imageEditor, e.item === item {
            NSApp.activate(ignoringOtherApps: true)
            e.makeKeyAndOrderFront(nil)
            return
        }
        // One editor at a time: the open one closes as Listo
        imageEditor?.finish()
        guard let editor = ImageEditorWindow(item: item, controller: self, initialModes: initialModes) else {
            footerLabel?.stringValue = "No se pudo abrir la imagen para editar"
            return
        }
        imageEditor = editor
        // Release the window, image and item once it closes
        editor.onClosed = { [weak self, weak editor] in
            if let self = self, self.imageEditor === editor { self.imageEditor = nil }
        }
        NSApp.activate(ignoringOtherApps: true)
        editor.makeKeyAndOrderFront(nil)
    }

    func restore(_ item: ShelfItem, to snap: ItemSnapshot) {
        item.activeJob?.cancelled = true
        item.activeJob = nil
        item.activeBgMode = snap.bg
        item.activeEnhanceMode = snap.enh
        item.activeWatermarkMode = snap.wm
        item.activeOutputFormat = snap.fmt
        item.filePath = snap.filePath
        item.previewPath = snap.previewPath
        item.regions = snap.regions
        item.cardView?.setProgress(busy: false, text: "", pct: 0)
        item.cardView?.refreshDisplay()
        updateModeHint()
    }

    func startProcessing(item: ShelfItem, bgMode: String, enhanceMode: String, watermarkMode: String, outputFormat: String, regions newRegions: [[Int]]? = nil) {
        let bg = normalizeBgMode(bgMode)
        let enh = normalizeEnhanceMode(enhanceMode)
        let wm = normalizeWatermarkMode(watermarkMode)
        let fmt = normalizeOutputFormat(outputFormat)
        // Keep regions from an editor job still running, so changing another option doesn't drop them
        let regions = newRegions ?? item.activeJob?.regions ?? item.regions
        item.activeJob?.cancelled = true
        // Instant results below leave no job running
        item.activeJob = nil

        if bg == "original" && enh == "off" && wm == "off" && fmt == "png" && regions.isEmpty {
            item.filePath = item.originalPath
            item.previewPath = nil
            item.activeBgMode = "original"
            item.activeEnhanceMode = "off"
            item.activeWatermarkMode = "off"
            item.activeOutputFormat = "png"
            item.cardView?.setProgress(busy: false, text: "", pct: 0)
            item.cardView?.refreshDisplay()
            item.onChange?(.completed(ok: true, message: nil))
            return
        }

        let cacheKey = "\(bg)|\(enh)|\(wm)|\(fmt)|\(regions)"
        if let cached = item.cachedOutputs[cacheKey], FileManager.default.fileExists(atPath: cached) {
            item.filePath = cached
            item.previewPath = item.cachedPreviews[cacheKey]
            item.regions = regions
            item.activeBgMode = bg
            item.activeEnhanceMode = enh
            item.activeWatermarkMode = wm
            item.activeOutputFormat = fmt
            item.cardView?.setProgress(busy: false, text: "", pct: 0)
            item.cardView?.refreshDisplay()
            item.onChange?(.completed(ok: true, message: nil))
            return
        }

        let outDir = dragImageTempRoot().appendingPathComponent("bg_\(String(UUID().uuidString.prefix(8)))", isDirectory: true)
        try? FileManager.default.createDirectory(at: outDir, withIntermediateDirectories: true, attributes: nil)
        let baseName = URL(fileURLWithPath: item.originalPath).deletingPathExtension().lastPathComponent
        var suffix = ""
        if wm != "off" || !regions.isEmpty { suffix += "_limpia" }
        if bg == "white" { suffix += "_blanco" }
        else if bg == "transparent" { suffix += "_transparente" }
        if enh != "off" { suffix += "_\(enh)" }
        if fmt == "svg" { suffix += "_vector" }
        let outPath = outDir.appendingPathComponent("\(baseName)\(suffix).\(fmt)").path

        let job = BgJob(id: UUID().uuidString.replacingOccurrences(of: "-", with: ""), inputPath: item.originalPath, outputPath: outPath, mode: bg, enhanceMode: enh, watermarkMode: wm, regions: regions, outputFormat: fmt)
        item.activeJob = job
        item.cardView?.setProgress(busy: true, text: "En cola...", pct: 5)
        item.onChange?(.progress("En cola...", 5))

        job.onStart = {
            DispatchQueue.main.async {
                if item.disposed || job.cancelled { return }
                item.cardView?.setProgress(busy: true, text: enh != "off" ? "HD \(enh.uppercased())" : "Procesando...", pct: 10)
            }
        }
        job.onProgress = { stage, pct in
            DispatchQueue.main.async {
                if item.disposed || job.cancelled { return }
                var lbl = "\(pct)%"
                if stage == "downloading_model" { lbl = "Descargando..." }
                else if stage == "loading_model" || stage == "loading_enhancer" { lbl = "Cargando IA..." }
                else if stage == "enhance" { lbl = "HD \(pct)%" }
                else if stage == "watermark" { lbl = "Marca \(pct)%" }
                else if stage == "wm_download" { lbl = "Descargando modelo \(pct)%" }
                else if stage == "mask" { lbl = "Detectando..." }
                else if stage == "compose" { lbl = "Refinando..." }
                item.cardView?.setProgress(busy: true, text: lbl, pct: pct)
                self.footerLabel?.stringValue = "Procesando con IA... \(pct)%"
                item.onChange?(.progress(lbl, pct))
            }
        }
        job.onComplete = { ok, path, err in
            DispatchQueue.main.async {
                if item.disposed || job.cancelled { return }
                // A finished job is no longer active, so its regions aren't carried into later jobs
                if item.activeJob === job { item.activeJob = nil }
                if ok, let p = path, FileManager.default.fileExists(atPath: p) {
                    item.cachedOutputs[cacheKey] = p
                    item.cachedPreviews[cacheKey] = job.previewPath
                    item.filePath = p
                    item.previewPath = job.previewPath
                    item.regions = regions
                    item.activeBgMode = bg
                    item.activeEnhanceMode = enh
                    item.activeWatermarkMode = wm
                    item.activeOutputFormat = fmt
                    item.cardView?.setProgress(busy: false, text: "", pct: 0)
                    item.cardView?.refreshDisplay()
                    let hint: String? = job.engine.contains("wm:none") ? "No se detectó texto; usa «Marcar marca de agua…»" : nil
                    self.footerLabel?.stringValue = hint ?? "¡Listo! Arrastra la miniatura a tu editor"
                    item.onChange?(.completed(ok: true, message: hint))
                } else {
                    item.cardView?.setProgress(busy: false, text: "", pct: 0)
                    let msg = err ?? "Error procesando; usando Original"
                    self.footerLabel?.stringValue = msg
                    item.onChange?(.completed(ok: false, message: msg))
                }
            }
        }
        worker.enqueue(job)
    }
}

// MARK: - Native Messaging Read Loop

private func readExact(_ handle: FileHandle, count: Int) -> Data? {
    var collected = Data()
    while collected.count < count {
        let chunk = handle.readData(ofLength: count - collected.count)
        if chunk.isEmpty {
            return nil
        }
        collected.append(chunk)
    }
    return collected
}

private func startStdioLoop(controller: ShelfController) {
    let stdinHandle = FileHandle.standardInput
    DispatchQueue(label: "com.dragimage.stdin").async {
        while let lenData = readExact(stdinHandle, count: 4) {
            let msgLen = lenData.withUnsafeBytes { ptr -> Int in
                let raw = ptr.load(as: UInt32.self)
                return Int(UInt32(littleEndian: raw))
            }
            if msgLen <= 0 || msgLen > maxMessageBytes {
                break
            }
            guard let payloadData = readExact(stdinHandle, count: msgLen),
                  let msg = (try? JSONSerialization.jsonObject(with: payloadData, options: [])) as? [String: Any] else {
                break
            }

            let reqId = msg["id"] as? String ?? ""
            let msgType = msg["type"] as? String ?? ""

            switch msgType {
            case "PING":
                let readiness = checkAiReadiness(forceRefresh: (msg["forceCheck"] as? Bool) ?? false)
                sendNativeMessage([
                    "ok": true,
                    "type": "PONG",
                    "id": reqId,
                    "version": "2.0.0",
                    "platform": "macos",
                    "bgMode": controller.currentBgMode,
                    "enhanceMode": controller.currentEnhanceMode,
                    "watermarkMode": controller.currentWatermarkMode,
                    "outputFormat": controller.currentOutputFormat,
                    "pythonInstalled": readiness.pythonInstalled,
                    "bgAvailable": readiness.bgAvailable,
                    "hotKeyRegistered": DispatchQueue.main.sync { GlobalHotKey.registered },
                    "shortcut": DispatchQueue.main.sync { GlobalHotKey.shortcut }
                ])

            case "SET_HOTKEY":
                let mods = (msg["mods"] as? NSNumber)?.intValue ?? 0
                let vk = (msg["vk"] as? NSNumber)?.intValue ?? 0
                let label = (msg["shortcut"] as? String) ?? "Ctrl+Alt+D"
                let registered = DispatchQueue.main.sync { GlobalHotKey.set(mods: mods, vk: vk, label: label) }
                sendNativeMessage([
                    "ok": true,
                    "type": "HOTKEY_SET",
                    "id": reqId,
                    "shortcut": label,
                    "registered": registered,
                    "conflict": !registered
                ])

            case "INSTALL_AI_DEPS":
                aiCacheLock.lock()
                cachedDepsReady = false
                lastAiCheckAt = Date.distantPast
                aiCacheLock.unlock()
                let exeDir = URL(fileURLWithPath: CommandLine.arguments[0]).resolvingSymlinksInPath().deletingLastPathComponent()
                let installer = exeDir.appendingPathComponent("install-macos.sh").path
                if FileManager.default.fileExists(atPath: installer) {
                    let osa = Process()
                    osa.executableURL = URL(fileURLWithPath: "/usr/bin/osascript")
                    osa.arguments = ["-e", "tell application \"Terminal\" to activate", "-e", "tell application \"Terminal\" to do script \"bash '\(installer)' --ai-only\""]
                    try? osa.run()
                    sendNativeMessage(["ok": true, "type": "AI_INSTALL_STARTED", "id": reqId])
                } else {
                    sendNativeMessage(["ok": false, "type": "AI_INSTALL_ERROR", "id": reqId, "error": "No se encontro install-macos.sh"])
                }

            case "SET_BG_MODE":
                let mode = normalizeBgMode(msg["bgMode"] as? String)
                let enhOpt = msg["enhanceMode"] as? String
                DispatchQueue.main.async {
                    controller.setModesFromHost(bgMode: mode, enhanceMode: enhOpt)
                }
                sendNativeMessage([
                    "ok": true,
                    "type": "BG_MODE_SET",
                    "id": reqId,
                    "bgMode": mode,
                    "enhanceMode": enhOpt != nil ? normalizeEnhanceMode(enhOpt) : controller.currentEnhanceMode
                ])

            case "SET_ENHANCE_MODE":
                let enh = normalizeEnhanceMode(msg["enhanceMode"] as? String)
                DispatchQueue.main.async {
                    controller.setModesFromHost(bgMode: nil, enhanceMode: enh)
                }
                sendNativeMessage([
                    "ok": true,
                    "type": "ENHANCE_MODE_SET",
                    "id": reqId,
                    "enhanceMode": enh
                ])

            case "SET_WATERMARK_MODE":
                let wm = normalizeWatermarkMode(msg["watermarkMode"] as? String)
                DispatchQueue.main.async {
                    controller.setModesFromHost(bgMode: nil, enhanceMode: nil, watermarkMode: wm)
                }
                sendNativeMessage([
                    "ok": true,
                    "type": "WATERMARK_MODE_SET",
                    "id": reqId,
                    "watermarkMode": wm
                ])

            case "SET_OUTPUT_FORMAT":
                let fmt = normalizeOutputFormat(msg["outputFormat"] as? String)
                DispatchQueue.main.async {
                    controller.setModesFromHost(bgMode: nil, enhanceMode: nil, outputFormat: fmt)
                }
                sendNativeMessage([
                    "ok": true,
                    "type": "OUTPUT_FORMAT_SET",
                    "id": reqId,
                    "outputFormat": fmt
                ])

            case "STAGE_FILE":
                let filename = msg["filename"] as? String
                let b64 = msg["base64"] as? String ?? ""
                let addToShelf = msg["addToShelf"] as? Bool ?? true
                let showShelf = msg["showShelf"] as? Bool ?? false
                let openEditor = msg["openEditor"] as? Bool ?? false
                let x = (msg["x"] as? NSNumber)?.intValue
                let y = (msg["y"] as? NSNumber)?.intValue
                let reqBg = msg["bgMode"] as? String
                let reqEnh = msg["enhanceMode"] as? String
                let effectiveBg = (reqBg != nil && !reqBg!.isEmpty) ? normalizeBgMode(reqBg) : controller.currentBgMode
                let effectiveEnh = (reqEnh != nil && !reqEnh!.isEmpty) ? normalizeEnhanceMode(reqEnh) : controller.currentEnhanceMode
                let reqWm = msg["watermarkMode"] as? String
                let reqFmt = msg["outputFormat"] as? String
                let effectiveWm = (reqWm != nil && !reqWm!.isEmpty) ? normalizeWatermarkMode(reqWm) : controller.currentWatermarkMode
                let effectiveFmt = (reqFmt != nil && !reqFmt!.isEmpty) ? normalizeOutputFormat(reqFmt) : controller.currentOutputFormat

                guard let rawBytes = Data(base64Encoded: b64),
                      let stagedPath = try? stageFileToTemp(filename: filename, data: rawBytes) else {
                    sendNativeMessage(["ok": false, "id": reqId, "error": "Error guardando archivo temporal"])
                    continue
                }

                if addToShelf || showShelf {
                    DispatchQueue.main.async {
                        if addToShelf {
                            // openEditor: add as Original, the editor preselects the globals and the user taps to process
                            let added = controller.addFile(stagedPath, bgMode: effectiveBg, enhanceMode: effectiveEnh, watermarkMode: effectiveWm, outputFormat: effectiveFmt, process: !openEditor)
                            if openEditor, let item = added {
                                controller.openEditor(for: item, initialModes: [effectiveBg, effectiveEnh, effectiveWm, effectiveFmt])
                            }
                        }
                        if showShelf {
                            controller.showShelfAt(x: x, y: y)
                        }
                    }
                }

                var staged: [String: Any] = [
                    "ok": true,
                    "type": "STAGED",
                    "id": reqId,
                    "path": stagedPath,
                    "bgMode": effectiveBg,
                    "enhanceMode": effectiveEnh,
                    "watermarkMode": effectiveWm,
                    "outputFormat": effectiveFmt,
                    // openEditor launches no job, so "processing" must not claim one
                    "processing": !(openEditor && addToShelf) && (effectiveBg != "original" || effectiveEnh != "off" || effectiveWm != "off" || effectiveFmt != "png") && isBgAvailable()
                ]
                if openEditor { staged["openEditor"] = true }
                sendNativeMessage(staged)

            case "SHOW_SHELF":
                let x = (msg["x"] as? NSNumber)?.intValue
                let y = (msg["y"] as? NSNumber)?.intValue
                DispatchQueue.main.async { controller.showShelfAt(x: x, y: y) }
                sendNativeMessage(["ok": true, "type": "SHELF_SHOWN", "id": reqId])

            case "HIDE_SHELF":
                DispatchQueue.main.async { controller.hideShelf() }
                sendNativeMessage(["ok": true, "type": "SHELF_HIDDEN", "id": reqId])

            case "TOGGLE_SHELF":
                let x = (msg["x"] as? NSNumber)?.intValue
                let y = (msg["y"] as? NSNumber)?.intValue
                DispatchQueue.main.async { controller.toggleShelf(x: x, y: y) }
                sendNativeMessage(["ok": true, "type": "SHELF_TOGGLED", "id": reqId])

            case "CLEAR_SHELF":
                DispatchQueue.main.async { controller.clearItems() }
                sendNativeMessage(["ok": true, "type": "SHELF_CLEARED", "id": reqId])

            default:
                sendNativeMessage(["ok": false, "id": reqId, "error": "unknown_type"])
            }
        }

        controller.worker.shutdown()
        DispatchQueue.main.async {
            NSApp.terminate(nil)
            exit(0)
        }
    }
}

// Global hotkey via Carbon: works outside Chrome and needs no Accessibility permission.
enum GlobalHotKey {
    static var ref: EventHotKeyRef?
    static var handlerInstalled = false
    static var registered = false
    static var shortcut = "Ctrl+Alt+D"
    static var onPress: (() -> Void)?

    // The extension sends Windows virtual-key codes; map them to macOS key codes.
    static func macKeyCode(vk: Int) -> Int? {
        let letters = [kVK_ANSI_A, kVK_ANSI_B, kVK_ANSI_C, kVK_ANSI_D, kVK_ANSI_E, kVK_ANSI_F, kVK_ANSI_G,
                       kVK_ANSI_H, kVK_ANSI_I, kVK_ANSI_J, kVK_ANSI_K, kVK_ANSI_L, kVK_ANSI_M, kVK_ANSI_N,
                       kVK_ANSI_O, kVK_ANSI_P, kVK_ANSI_Q, kVK_ANSI_R, kVK_ANSI_S, kVK_ANSI_T, kVK_ANSI_U,
                       kVK_ANSI_V, kVK_ANSI_W, kVK_ANSI_X, kVK_ANSI_Y, kVK_ANSI_Z]
        let digits = [kVK_ANSI_0, kVK_ANSI_1, kVK_ANSI_2, kVK_ANSI_3, kVK_ANSI_4,
                      kVK_ANSI_5, kVK_ANSI_6, kVK_ANSI_7, kVK_ANSI_8, kVK_ANSI_9]
        let fkeys = [kVK_F1, kVK_F2, kVK_F3, kVK_F4, kVK_F5, kVK_F6,
                     kVK_F7, kVK_F8, kVK_F9, kVK_F10, kVK_F11, kVK_F12]
        switch vk {
        case 0x41...0x5A: return letters[vk - 0x41]
        case 0x30...0x39: return digits[vk - 0x30]
        case 0x70...0x7B: return fkeys[vk - 0x70]
        default: return nil
        }
    }

    /// Must run on the main thread. mods bitmask from the extension: 1=Alt/Option, 2=Ctrl/Control, 4=Shift.
    static func set(mods: Int, vk: Int, label: String) -> Bool {
        if let old = ref { UnregisterEventHotKey(old); ref = nil }
        shortcut = label
        registered = false
        if !handlerInstalled {
            var spec = EventTypeSpec(eventClass: OSType(kEventClassKeyboard), eventKind: UInt32(kEventHotKeyPressed))
            InstallEventHandler(GetEventDispatcherTarget(), { _, _, _ in
                GlobalHotKey.onPress?()
                return noErr
            }, 1, &spec, nil, nil)
            handlerInstalled = true
        }
        guard let code = macKeyCode(vk: vk) else { return false }
        var carbonMods: UInt32 = 0
        if mods & 1 != 0 { carbonMods |= UInt32(optionKey) }
        if mods & 2 != 0 { carbonMods |= UInt32(controlKey) }
        if mods & 4 != 0 { carbonMods |= UInt32(shiftKey) }
        guard carbonMods != 0 else { return false }
        var newRef: EventHotKeyRef?
        let hkId = EventHotKeyID(signature: OSType(0x4452_4749), id: 1) // 'DRGI'
        registered = RegisterEventHotKey(UInt32(code), carbonMods, hkId, GetEventDispatcherTarget(), 0, &newRef) == noErr
        ref = registered ? newRef : nil
        return registered
    }
}

#if DEBUG
assert(viewRectToImageRect(CGRect(x: 10, y: 10, width: 20, height: 10), viewImageRect: CGRect(x: 0, y: 0, width: 100, height: 50), originalSize: CGSize(width: 400, height: 200)) == [40, 40, 80, 40])
#endif
private let app = NSApplication.shared
app.setActivationPolicy(.accessory)
private let controller = ShelfController()
#if DEBUG
private func restoreSelfCheck(_ c: ShelfController) {
    let png = dragImageTempRoot().appendingPathComponent("selfcheck_\(UUID().uuidString.prefix(8)).png")
    try? FileManager.default.createDirectory(at: png.deletingLastPathComponent(), withIntermediateDirectories: true, attributes: nil)
    let rep = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: 4, pixelsHigh: 4, bitsPerSample: 8, samplesPerPixel: 4, hasAlpha: true, isPlanar: false, colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0)!
    try? rep.representation(using: .png, properties: [:])?.write(to: png)
    let item = ShelfItem(originalPath: png.path)
    item.regions = [[1, 1, 2, 2]]
    let snap = ItemSnapshot(item)
    let job = BgJob(id: "x", inputPath: png.path, outputPath: "/dev/null", mode: "white", enhanceMode: "2x", watermarkMode: "auto", regions: [], outputFormat: "svg")
    item.activeJob = job
    item.activeBgMode = "white"; item.activeEnhanceMode = "2x"; item.activeWatermarkMode = "auto"; item.activeOutputFormat = "svg"
    item.filePath = "/tmp/other.svg"; item.previewPath = "/tmp/other.png"; item.regions = [[0, 0, 3, 3]]
    c.restore(item, to: snap)
    assert(item.activeBgMode == snap.bg && item.activeEnhanceMode == snap.enh && item.activeWatermarkMode == snap.wm && item.activeOutputFormat == snap.fmt)
    assert(item.filePath == png.path && item.previewPath == nil && item.regions == [[1, 1, 2, 2]])
    assert(item.activeJob == nil && job.cancelled)
    try? FileManager.default.removeItem(at: png)
    FileHandle.standardError.write("restoreSelfCheck ok\n".data(using: .utf8)!)
}
restoreSelfCheck(controller)
#endif
GlobalHotKey.onPress = { controller.toggleShelf(x: nil, y: nil) }
_ = GlobalHotKey.set(mods: 3, vk: 0x44, label: "Ctrl+Alt+D")
startStdioLoop(controller: controller)
app.run()
