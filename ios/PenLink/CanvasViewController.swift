import UIKit
import AVFoundation

/// A view whose backing layer is the video display layer.
final class VideoView: UIView {
    override class var layerClass: AnyClass { AVSampleBufferDisplayLayer.self }
    var displayLayer: AVSampleBufferDisplayLayer { layer as! AVSampleBufferDisplayLayer }
}

final class CanvasViewController: UIViewController, UIPencilInteractionDelegate {
    static let port: UInt16 = 5005

    private let videoView = VideoView()
    private let surface = InputSurface()
    private let toolbar = ToolbarView()
    private let collapseButton = UIButton(type: .system)
    private let waiting = UIView()
    private let hud = UILabel()
    private let connection = Connection()
    private lazy var decoder = VideoDecoder(layer: videoView.displayLayer)

    private var toolbarOnLeft = true
    private var toolbarHidden = false
    private var toolbarLeading: NSLayoutConstraint!
    private var toolbarTrailing: NSLayoutConstraint!
    private var collapseLeading: NSLayoutConstraint!
    private var collapseTrailing: NSLayoutConstraint!

    private var erasing = false
    private var altLatched = false
    private var frames = 0
    private var rttMs: Double = 0
    private var connected = false
    private var helloLock = NSLock()
    private var helloData = Data()
    private var pingTimer: Timer?

    override var prefersStatusBarHidden: Bool { true }
    override var prefersHomeIndicatorAutoHidden: Bool { true }
    override var preferredScreenEdgesDeferringSystemGestures: UIRectEdge { .all }
    override var supportedInterfaceOrientations: UIInterfaceOrientationMask { .landscape }

    override func viewDidLoad() {
        super.viewDidLoad()
        view.backgroundColor = .black
        UIApplication.shared.isIdleTimerDisabled = true

        videoView.displayLayer.videoGravity = .resize   // PC already letterboxes to our exact aspect ratio
        for v in [videoView, surface, waiting, toolbar, collapseButton, hud] as [UIView] {
            v.translatesAutoresizingMaskIntoConstraints = false
            view.addSubview(v)
        }
        for v in [videoView, surface, waiting] as [UIView] {
            NSLayoutConstraint.activate([
                v.topAnchor.constraint(equalTo: view.topAnchor), v.bottomAnchor.constraint(equalTo: view.bottomAnchor),
                v.leadingAnchor.constraint(equalTo: view.leadingAnchor), v.trailingAnchor.constraint(equalTo: view.trailingAnchor),
            ])
        }
        videoView.isHidden = true

        buildWaitingView()

        toolbarLeading = toolbar.leadingAnchor.constraint(equalTo: view.safeAreaLayoutGuide.leadingAnchor, constant: 8)
        toolbarTrailing = toolbar.trailingAnchor.constraint(equalTo: view.safeAreaLayoutGuide.trailingAnchor, constant: -8)
        collapseLeading = collapseButton.leadingAnchor.constraint(equalTo: toolbar.trailingAnchor, constant: 6)
        collapseTrailing = collapseButton.trailingAnchor.constraint(equalTo: toolbar.leadingAnchor, constant: -6)
        NSLayoutConstraint.activate([
            toolbar.topAnchor.constraint(equalTo: view.safeAreaLayoutGuide.topAnchor, constant: 8),
            toolbar.bottomAnchor.constraint(equalTo: view.safeAreaLayoutGuide.bottomAnchor, constant: -8),
            toolbar.widthAnchor.constraint(equalToConstant: 76),
            collapseButton.topAnchor.constraint(equalTo: toolbar.topAnchor),
            collapseButton.widthAnchor.constraint(equalToConstant: 30), collapseButton.heightAnchor.constraint(equalToConstant: 44),
            hud.topAnchor.constraint(equalTo: view.safeAreaLayoutGuide.topAnchor, constant: 4),
            hud.centerXAnchor.constraint(equalTo: view.centerXAnchor),
        ])
        applyToolbarSide()

        collapseButton.setTitle("◀", for: .normal)
        collapseButton.tintColor = .white
        collapseButton.backgroundColor = UIColor(white: 0.08, alpha: 0.7)
        collapseButton.layer.cornerRadius = 8
        collapseButton.addTarget(self, action: #selector(toggleToolbar), for: .touchUpInside)

        hud.font = .monospacedDigitSystemFont(ofSize: 11, weight: .regular)
        hud.textColor = UIColor(white: 1, alpha: 0.55)
        hud.isHidden = true

        let levels = ["Aim\nOff", "Aim\nLight", "Aim\nMed", "Aim\nFirm"]
        var level = UserDefaults.standard.object(forKey: "aimLevel") as? Int ?? 2
        surface.aimLevel = level
        toolbar.setAimTitle(levels[level])
        toolbar.onAimCycle = { [weak self] in
            level = (level + 1) % levels.count
            UserDefaults.standard.set(level, forKey: "aimLevel")
            self?.surface.aimLevel = level
            return levels[level]
        }
        toolbar.onKey = { [weak self] down, vk in self?.sendKey(down, vk) }
        toolbar.onSideFlip = { [weak self] in
            guard let self = self else { return }
            self.toolbarOnLeft.toggle(); self.applyToolbarSide()
        }

        surface.onPen = { [weak self] data in self?.connection.send(.pen, data) }
        surface.onPan = { [weak self] phase, p in
            var k = Packet(); k.u8(phase); k.f32(Float(p.x)); k.f32(Float(p.y)); self?.connection.send(.pan, k.bytes)
        }
        surface.onZoom = { [weak self] phase, scale, p in
            var k = Packet(); k.u8(phase); k.f32(Float(scale)); k.f32(Float(p.x)); k.f32(Float(p.y)); self?.connection.send(.zoom, k.bytes)
        }
        surface.onTap = { [weak self] n in var k = Packet(); k.u8(UInt8(n)); self?.connection.send(.tap, k.bytes) }
        surface.onPenUp = { [weak self] in
            guard let self = self, self.altLatched else { return }
            self.altLatched = false; self.sendKey(false, VK.alt)
        }
        view.bringSubviewToFront(toolbar); view.bringSubviewToFront(collapseButton); view.bringSubviewToFront(hud)

        // Pencil double-tap = brush/eraser toggle; Pencil Pro squeeze = eyedropper (Alt) for the next stroke.
        let pencil = UIPencilInteraction()
        pencil.delegate = self
        surface.addInteraction(pencil)

        decoder.onFrameShown = { [weak self] in self?.frames += 1 }   // approximate; read once per second
        decoder.onNeedKeyframe = { [weak self] in self?.connection.send(.requestKeyframe) }

        connection.helloProvider = { [weak self] in
            guard let self = self else { return Data() }
            self.helloLock.lock(); defer { self.helloLock.unlock() }
            return self.helloData
        }
        connection.onMessage = { [weak self] type, payload in self?.handle(type, payload) }
        connection.onConnectionChanged = { [weak self] up in
            DispatchQueue.main.async { self?.setConnected(up) }
        }
        connection.start(port: Self.port)

        NotificationCenter.default.addObserver(forName: UIApplication.willEnterForegroundNotification, object: nil, queue: .main) { [weak self] _ in
            self?.connection.restart(port: Self.port)
        }

        pingTimer = Timer.scheduledTimer(withTimeInterval: 1, repeats: true) { [weak self] _ in self?.tick() }
    }

    override func viewDidLayoutSubviews() {
        super.viewDidLayoutSubviews()
        let scale = view.window?.screen.nativeScale ?? UIScreen.main.nativeScale
        var p = Packet()
        p.u16(UInt16(min(view.bounds.width * scale, 8192)))
        p.u16(UInt16(min(view.bounds.height * scale, 8192)))
        p.u8(UInt8(min(view.window?.screen.maximumFramesPerSecond ?? 60, 120)))
        p.u8(1)   // flags: pencil hover may be available
        helloLock.lock(); helloData = p.bytes; helloLock.unlock()
    }

    // MARK: Messages from the PC

    private func handle(_ type: Msg, _ payload: Data) {
        switch type {
        case .config:
            DispatchQueue.main.async { self.videoView.isHidden = false; self.waiting.isHidden = true; self.hud.isHidden = false }
        case .video:
            guard payload.count > 9 else { return }
            decoder.decode(payload.subdata(in: payload.startIndex + 9 ..< payload.endIndex))
        case .pong:
            guard payload.count >= 8 else { return }
            let sent = payload.le64(0)
            let now = DispatchTime.now().uptimeNanoseconds
            if now >= sent { let ms = Double(now - sent) / 1e6; DispatchQueue.main.async { self.rttMs = ms } }
        default: break
        }
    }

    private func setConnected(_ up: Bool) {
        connected = up
        if !up {
            decoder.reset()
            videoView.isHidden = true; waiting.isHidden = false; hud.isHidden = true
            sendLocalKeyRelease()
        }
    }

    private func sendLocalKeyRelease() { altLatched = false }

    private func tick() {
        guard connected else { return }
        var p = Packet(); p.u64(DispatchTime.now().uptimeNanoseconds)
        connection.send(.ping, p.bytes)
        hud.text = String(format: "%d fps · RTT %.1f ms", frames, rttMs)
        frames = 0
    }

    // MARK: Keys, toolbar

    private func sendKey(_ down: Bool, _ vk: UInt16) {
        var p = Packet(); p.u8(down ? 1 : 0); p.u16(vk)
        connection.send(.key, p.bytes)
    }

    private func tapKey(_ vk: UInt16) { sendKey(true, vk); sendKey(false, vk) }

    @objc private func toggleToolbar() {
        toolbarHidden.toggle()
        UIView.animate(withDuration: 0.15) {
            self.toolbar.alpha = self.toolbarHidden ? 0 : 1
            self.toolbar.isUserInteractionEnabled = !self.toolbarHidden
        }
        collapseButton.setTitle(toolbarHidden ? (toolbarOnLeft ? "▶" : "◀") : (toolbarOnLeft ? "◀" : "▶"), for: .normal)
    }

    private func applyToolbarSide() {
        toolbarLeading.isActive = false; toolbarTrailing.isActive = false
        collapseLeading.isActive = false; collapseTrailing.isActive = false
        if toolbarOnLeft { toolbarLeading.isActive = true; collapseLeading.isActive = true }
        else { toolbarTrailing.isActive = true; collapseTrailing.isActive = true }
        collapseButton.setTitle(toolbarHidden ? (toolbarOnLeft ? "▶" : "◀") : (toolbarOnLeft ? "◀" : "▶"), for: .normal)
    }

    private func buildWaitingView() {
        waiting.backgroundColor = UIColor(white: 0.07, alpha: 1)
        let title = UILabel(); title.text = "PenLink"; title.font = .systemFont(ofSize: 34, weight: .bold); title.textColor = .white
        let sub = UILabel()
        sub.text = "Waiting for your PC…\n\n1. Plug the USB-C cable into the PC and unlock this iPad (tap Trust).\n2. Start PenLinkHost.exe on the PC."
        sub.numberOfLines = 0; sub.textAlignment = .center
        sub.font = .systemFont(ofSize: 17); sub.textColor = UIColor(white: 1, alpha: 0.65)
        let s = UIStackView(arrangedSubviews: [title, sub]); s.axis = .vertical; s.spacing = 14; s.alignment = .center
        s.translatesAutoresizingMaskIntoConstraints = false
        waiting.addSubview(s)
        NSLayoutConstraint.activate([
            s.centerXAnchor.constraint(equalTo: waiting.centerXAnchor), s.centerYAnchor.constraint(equalTo: waiting.centerYAnchor),
            s.widthAnchor.constraint(lessThanOrEqualToConstant: 520),
        ])
    }

    // MARK: Apple Pencil double-tap / squeeze

    @available(iOS, deprecated: 17.5)
    func pencilInteractionDidTap(_ interaction: UIPencilInteraction) { toggleEraser() }

    @available(iOS 17.5, *)
    func pencilInteraction(_ interaction: UIPencilInteraction, didReceiveTap tap: UIPencilInteraction.Tap) { toggleEraser() }

    @available(iOS 17.5, *)
    func pencilInteraction(_ interaction: UIPencilInteraction, didReceiveSqueeze squeeze: UIPencilInteraction.Squeeze) {
        guard squeeze.phase == .ended, !altLatched else { return }
        altLatched = true; sendKey(true, VK.alt)   // released automatically after the next stroke
    }

    private func toggleEraser() {
        erasing.toggle()
        tapKey(VK.letter(erasing ? "E" : "B"))
    }
}
