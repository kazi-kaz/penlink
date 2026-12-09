import UIKit

/// Transparent full-screen view that turns Apple Pencil and finger input into protocol messages.
///  - Pencil: every coalesced sample is forwarded with pressure/tilt, plus hover on supporting iPads.
///  - Fingers are ignored while the pencil is down (palm rejection).
///  - Two fingers: pan (Space+drag on the PC) or pinch (Alt+wheel); decided by what you do first, then locked.
///  - Two-finger tap = undo, three-finger tap = redo.
final class InputSurface: UIView {
    var onPen: ((Data) -> Void)?
    var onPan: ((UInt8, CGPoint) -> Void)?
    var onZoom: ((UInt8, CGFloat, CGPoint) -> Void)?
    var onTap: ((Int) -> Void)?
    var onPenUp: (() -> Void)?
    var gesturesEnabled = true

    /// Light-touch aiming for iPads without Pencil hover (M1 Air and older): a light touch only moves the PC cursor,
    /// pressing past a threshold starts ink. 0 = off, 1 = light, 2 = medium, 3 = firm.
    var aimLevel = 2 { didSet { if aimLevel == 0 { inking = true } } }
    private var inking = true
    private func thresholds() -> (down: Float, up: Float)? {
        switch aimLevel {
        case 1: return (0.025, 0.012)
        case 2: return (0.05, 0.025)
        case 3: return (0.09, 0.045)
        default: return nil
        }
    }

    private let ring = CAShapeLayer()
    private var penTouch: UITouch?
    private var penRecentUntil = Date.distantPast
    private var leaveTimer: Timer?

    // finger gesture state
    private enum Mode { case idle, pending, pan, zoom, finished }
    private var fingers: [UITouch] = []
    private var mode = Mode.idle
    private var startCentroid = CGPoint.zero
    private var startSpread: CGFloat = 1
    private var lastCentroid = CGPoint.zero
    private var maxFingers = 0
    private var gestureStart = Date()
    private var tapMoved = false

    override init(frame: CGRect) {
        super.init(frame: frame)
        isMultipleTouchEnabled = true
        backgroundColor = .clear

        ring.path = UIBezierPath(ovalIn: CGRect(x: -7, y: -7, width: 14, height: 14)).cgPath
        ring.fillColor = UIColor.clear.cgColor
        ring.strokeColor = UIColor.white.withAlphaComponent(0.9).cgColor
        ring.shadowColor = UIColor.black.cgColor
        ring.shadowOpacity = 0.8; ring.shadowRadius = 1; ring.shadowOffset = .zero
        ring.lineWidth = 1.5
        ring.isHidden = true
        layer.addSublayer(ring)

        let hover = UIHoverGestureRecognizer(target: self, action: #selector(hovered(_:)))
        addGestureRecognizer(hover)
    }
    required init?(coder: NSCoder) { fatalError() }

    // MARK: Pencil

    private func rawPressure(_ t: UITouch) -> Float {
        let maxF = t.maximumPossibleForce
        return maxF > 0 ? Float(min(1, t.force / maxF)) : 0.5
    }

    private func record(_ t: UITouch, phase: UInt8, pressure: Float, into p: inout Packet) {
        let loc = t.preciseLocation(in: self)
        let w = max(bounds.width, 1), h = max(bounds.height, 1)
        p.u8(phase); p.u8(0); p.u16(0)
        p.f32(Float(min(max(loc.x / w, 0), 1)))
        p.f32(Float(min(max(loc.y / h, 0), 1)))
        p.f32(pressure)
        p.f32(Float(t.altitudeAngle))
        p.f32(Float(t.azimuthAngle(in: self)))
    }

    /// phase: 1 = touch began, 2 = moved, 3 = ended. With aiming on, each sample is classified as hover (0) or ink (1/2/3).
    private func sendPen(_ t: UITouch, _ event: UIEvent?, phase: UInt8) {
        var samples = [t]
        if phase == 2, let co = event?.coalescedTouches(for: t), !co.isEmpty { samples = co }
        var p = Packet()
        var records = 0
        var body = Packet()
        for s in samples {
            let raw = rawPressure(s)
            guard let th = thresholds() else {
                body_record(&body, s, phase, raw); records += 1; continue
            }
            if phase == 3 {   // lift-off
                if inking { body_record(&body, s, 3, 0); records += 1 }
                else { body_record(&body, s, 0, 0); records += 1 }
                inking = false
                continue
            }
            if !inking && raw >= th.down {
                inking = true
                body_record(&body, s, 1, rescale(raw, th.up)); records += 1
            } else if inking && raw < th.up {
                inking = false
                body_record(&body, s, 3, 0); records += 1
                body_record(&body, s, 0, 0); records += 1
            } else if inking {
                body_record(&body, s, 2, rescale(raw, th.up)); records += 1
            } else {
                body_record(&body, s, 0, 0); records += 1
            }
        }
        p.u8(UInt8(records))
        var out = p.bytes; out.append(body.bytes)
        onPen?(out)
        let active = thresholds() == nil ? true : inking
        setRingStyle(inking: active)
        moveRing(to: t.preciseLocation(in: self))
    }

    private func rescale(_ raw: Float, _ floor: Float) -> Float { min(max((raw - floor) / (1 - floor), 0.001), 1) }

    private func body_record(_ body: inout Packet, _ t: UITouch, _ phase: UInt8, _ pressure: Float) {
        record(t, phase: phase, pressure: pressure, into: &body)
    }

    private func setRingStyle(inking: Bool) {
        CATransaction.begin(); CATransaction.setDisableActions(true)
        ring.fillColor = inking ? UIColor.black.withAlphaComponent(0.25).cgColor : UIColor.clear.cgColor
        ring.strokeColor = (inking ? UIColor.systemBlue : UIColor.white).withAlphaComponent(0.95).cgColor
        CATransaction.commit()
    }

    private func moveRing(to pt: CGPoint) {
        CATransaction.begin(); CATransaction.setDisableActions(true)
        ring.position = pt; ring.isHidden = false
        CATransaction.commit()
    }

    @objc private func hovered(_ g: UIHoverGestureRecognizer) {
        guard penTouch == nil else { return }
        let loc = g.location(in: self)
        switch g.state {
        case .began, .changed:
            leaveTimer?.invalidate()
            var altitude: Float = .pi / 2, azimuth: Float = 0
            if #available(iOS 16.4, *) { altitude = Float(g.altitudeAngle); azimuth = Float(g.azimuthAngle(in: self)) }
            var p = Packet(); p.u8(1)
            p.u8(0); p.u8(0); p.u16(0)
            p.f32(Float(min(max(loc.x / max(bounds.width, 1), 0), 1)))
            p.f32(Float(min(max(loc.y / max(bounds.height, 1), 0), 1)))
            p.f32(0); p.f32(altitude); p.f32(azimuth)
            onPen?(p.bytes)
            moveRing(to: loc)
        case .ended, .cancelled:
            sendLeave()
        default: break
        }
    }

    private func sendLeave() {
        var p = Packet(); p.u8(1); p.u8(4); p.u8(0); p.u16(0)
        p.f32(0.5); p.f32(0.5); p.f32(0); p.f32(.pi / 2); p.f32(0)
        onPen?(p.bytes)
        ring.isHidden = true
    }

    // MARK: Touches

    override func touchesBegan(_ touches: Set<UITouch>, with event: UIEvent?) {
        for t in touches {
            if t.type == .pencil {
                leaveTimer?.invalidate()
                penTouch = t
                inking = thresholds() == nil
                sendPen(t, event, phase: 1)
            } else if t.type == .direct, gesturesEnabled, penTouch == nil, Date() > penRecentUntil {
                fingers.append(t)
                fingersChanged(event)
            }
        }
    }

    override func touchesMoved(_ touches: Set<UITouch>, with event: UIEvent?) {
        for t in touches {
            if t === penTouch { sendPen(t, event, phase: 2) }
        }
        if touches.contains(where: { fingers.contains($0) }) { fingersMoved() }
    }

    override func touchesEnded(_ touches: Set<UITouch>, with event: UIEvent?) { finish(touches, event, cancelled: false) }
    override func touchesCancelled(_ touches: Set<UITouch>, with event: UIEvent?) { finish(touches, event, cancelled: true) }

    private func finish(_ touches: Set<UITouch>, _ event: UIEvent?, cancelled: Bool) {
        for t in touches {
            if t === penTouch {
                sendPen(t, event, phase: 3)
                penTouch = nil
                penRecentUntil = Date().addingTimeInterval(0.4)
                onPenUp?()
                // iPads without hover never send hover events; leave the PC's pen range shortly after lift-off.
                leaveTimer?.invalidate()
                leaveTimer = Timer.scheduledTimer(withTimeInterval: 0.25, repeats: false) { [weak self] _ in self?.sendLeave() }
            }
        }
        let ending = fingers.filter { touches.contains($0) }
        if !ending.isEmpty { fingersEnding(ending, cancelled: cancelled) }
    }

    // MARK: Finger gestures

    private func centroidAndSpread() -> (CGPoint, CGFloat) {
        let pts = fingers.map { $0.location(in: self) }
        guard !pts.isEmpty else { return (.zero, 1) }
        let c = CGPoint(x: pts.map(\.x).reduce(0, +) / CGFloat(pts.count), y: pts.map(\.y).reduce(0, +) / CGFloat(pts.count))
        var spread: CGFloat = 1
        if pts.count >= 2 { spread = max(hypot(pts[0].x - pts[1].x, pts[0].y - pts[1].y), 1) }
        return (c, spread)
    }

    private func norm(_ p: CGPoint) -> CGPoint {
        CGPoint(x: min(max(p.x / max(bounds.width, 1), 0), 1), y: min(max(p.y / max(bounds.height, 1), 0), 1))
    }

    private func fingersChanged(_ event: UIEvent?) {
        if fingers.count == 1 { mode = .idle; maxFingers = 1; gestureStart = Date(); tapMoved = false }
        maxFingers = max(maxFingers, fingers.count)
        if fingers.count == 2 && (mode == .idle || mode == .pending) {
            mode = .pending
            (startCentroid, startSpread) = centroidAndSpread()
            lastCentroid = startCentroid
        }
    }

    private func fingersMoved() {
        guard fingers.count == 2 else { return }
        let (c, s) = centroidAndSpread()
        lastCentroid = c
        switch mode {
        case .pending:
            let dC = hypot(c.x - startCentroid.x, c.y - startCentroid.y)
            let dS = abs(s - startSpread)
            if dS > 16 && dS > dC * 0.8 {
                mode = .zoom; tapMoved = true
                onZoom?(0, 1, norm(startCentroid))
                onZoom?(1, s / startSpread, norm(c))
            } else if dC > 10 {
                mode = .pan; tapMoved = true
                onPan?(0, norm(startCentroid))
                onPan?(1, norm(c))
            }
        case .pan: onPan?(1, norm(c))
        case .zoom: onZoom?(1, s / startSpread, norm(c))
        default: break
        }
    }

    private func fingersEnding(_ ending: [UITouch], cancelled: Bool) {
        switch mode {
        case .pan: onPan?(2, norm(lastCentroid)); mode = .finished
        case .zoom: onZoom?(2, 1, norm(lastCentroid)); mode = .finished
        default: break
        }
        let wasTap = mode != .finished && !tapMoved && !cancelled
        fingers.removeAll { t in ending.contains { $0 === t } }
        if fingers.isEmpty {
            if wasTap, maxFingers >= 2, maxFingers <= 3, Date().timeIntervalSince(gestureStart) < 0.35 { onTap?(maxFingers) }
            mode = .idle; maxFingers = 0
        } else if mode == .pending, fingers.count < 2 {
            mode = .finished
        }
    }
}
