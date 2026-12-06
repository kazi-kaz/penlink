import Foundation
import Network

/// Listens on a TCP port. The PC reaches it through Apple's usbmuxd tunnel over the USB-C cable
/// (it can also reach it over Wi-Fi with `--tcp <ipad-ip>`).
final class Connection {
    var onMessage: ((Msg, Data) -> Void)?
    var onConnectionChanged: ((Bool) -> Void)?
    /// Called on the network queue when a PC connects; returns the Hello payload.
    var helloProvider: (() -> Data)?

    private let queue = DispatchQueue(label: "penlink.net", qos: .userInteractive)
    private var listener: NWListener?
    private var current: NWConnection?
    private var buffer = Data()

    func start(port: UInt16) {
        do {
            let params = NWParameters.tcp
            if let tcp = params.defaultProtocolStack.transportProtocol as? NWProtocolTCP.Options {
                tcp.noDelay = true
                tcp.enableKeepalive = true
            }
            params.allowLocalEndpointReuse = true
            let l = try NWListener(using: params, on: NWEndpoint.Port(rawValue: port)!)
            l.newConnectionHandler = { [weak self] c in self?.accept(c) }
            l.stateUpdateHandler = { [weak self] state in
                if case .failed = state {   // e.g. app returned from background: re-arm the listener
                    self?.queue.asyncAfter(deadline: .now() + 1) { self?.start(port: port) }
                }
            }
            l.start(queue: queue)
            listener = l
        } catch {
            queue.asyncAfter(deadline: .now() + 1) { [weak self] in self?.start(port: port) }
        }
    }

    func restart(port: UInt16) {
        queue.async { [weak self] in
            self?.listener?.cancel(); self?.listener = nil
            self?.start(port: port)
        }
    }

    private func accept(_ c: NWConnection) {
        current?.cancel()
        current = c
        buffer.removeAll(keepingCapacity: true)
        c.stateUpdateHandler = { [weak self, weak c] state in
            guard let self = self, let c = c, self.current === c else { return }
            switch state {
            case .ready:
                self.onConnectionChanged?(true)
                if let hello = self.helloProvider?() { self.send(.hello, hello) }
            case .failed, .cancelled:
                self.onConnectionChanged?(false)
            default: break
            }
        }
        c.start(queue: queue)
        receive(on: c)
    }

    private func receive(on c: NWConnection) {
        c.receive(minimumIncompleteLength: 1, maximumLength: 1 << 18) { [weak self, weak c] data, _, isComplete, error in
            guard let self = self, let c = c, self.current === c else { return }
            if let data = data, !data.isEmpty {
                self.buffer.append(data)
                self.drain()
            }
            if error != nil || isComplete { c.cancel(); return }
            self.receive(on: c)
        }
    }

    private func drain() {
        while buffer.count >= 5 {
            let len = Int(buffer.le32(1))
            if len > (1 << 24) { current?.cancel(); buffer.removeAll(); return }
            guard buffer.count >= 5 + len else { return }
            let type = buffer.byte(0)
            let payload = buffer.subdata(in: buffer.startIndex + 5 ..< buffer.startIndex + 5 + len)
            buffer.removeSubrange(buffer.startIndex ..< buffer.startIndex + 5 + len)
            if let t = Msg(rawValue: type) { onMessage?(t, payload) }
        }
    }

    func send(_ type: Msg, _ payload: Data = Data()) {
        guard let c = current, case .ready = c.state else { return }
        c.send(content: frame(type, payload), completion: .contentProcessed { _ in })
    }
}
