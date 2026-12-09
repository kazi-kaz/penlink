import UIKit

/// One toolbar key. `hold` keys are down while your finger is on them; `chord` keys fire a shortcut on tap.
final class KeyButton: UIControl {
    enum Kind { case hold(UInt16), chord([UInt16]), action(() -> Void) }
    var kind: Kind
    var onKey: ((Bool, UInt16) -> Void)?
    private let label = UILabel()

    init(_ title: String, _ kind: Kind) {
        self.kind = kind
        super.init(frame: .zero)
        isMultipleTouchEnabled = false
        backgroundColor = UIColor(white: 0.18, alpha: 0.92)
        layer.cornerRadius = 10
        label.text = title
        label.font = .systemFont(ofSize: 12, weight: .semibold)
        label.textColor = .white
        label.textAlignment = .center
        label.numberOfLines = 2
        label.translatesAutoresizingMaskIntoConstraints = false
        label.isUserInteractionEnabled = false
        addSubview(label)
        NSLayoutConstraint.activate([
            label.leadingAnchor.constraint(equalTo: leadingAnchor, constant: 2),
            label.trailingAnchor.constraint(equalTo: trailingAnchor, constant: -2),
            label.centerYAnchor.constraint(equalTo: centerYAnchor),
            heightAnchor.constraint(equalToConstant: 46),
        ])
    }
    required init?(coder: NSCoder) { fatalError() }

    override func beginTracking(_ touch: UITouch, with event: UIEvent?) -> Bool {
        backgroundColor = UIColor.systemBlue
        switch kind {
        case .hold(let k): onKey?(true, k)
        case .chord(let keys):
            keys.forEach { onKey?(true, $0) }
            keys.reversed().forEach { onKey?(false, $0) }
        case .action(let f): f()
        }
        return true
    }
    override func endTracking(_ touch: UITouch?, with event: UIEvent?) { release() }
    override func cancelTracking(with event: UIEvent?) { release() }
    func setTitle(_ t: String) { label.text = t }

    private func release() {
        backgroundColor = UIColor(white: 0.18, alpha: 0.92)
        if case .hold(let k) = kind { onKey?(false, k) }
    }
}

/// Photoshop-opinionated shortcut strip. Everything is a standard default Photoshop shortcut on Windows.
final class ToolbarView: UIView {
    var onKey: ((Bool, UInt16) -> Void)?
    var onSideFlip: (() -> Void)?
    /// Cycles the pencil aiming sensitivity and returns the new button label.
    var onAimCycle: (() -> String)?
    private var aimButton: KeyButton?
    func setAimTitle(_ t: String) { aimButton?.setTitle(t) }
    private let scroll = UIScrollView()
    private let stack = UIStackView()

    override init(frame: CGRect) {
        super.init(frame: frame)
        backgroundColor = UIColor(white: 0.08, alpha: 0.85)
        layer.cornerRadius = 14

        scroll.showsVerticalScrollIndicator = false
        scroll.translatesAutoresizingMaskIntoConstraints = false
        addSubview(scroll)
        stack.axis = .vertical; stack.spacing = 6; stack.alignment = .fill
        stack.translatesAutoresizingMaskIntoConstraints = false
        scroll.addSubview(stack)
        NSLayoutConstraint.activate([
            scroll.topAnchor.constraint(equalTo: topAnchor, constant: 6),
            scroll.bottomAnchor.constraint(equalTo: bottomAnchor, constant: -6),
            scroll.leadingAnchor.constraint(equalTo: leadingAnchor, constant: 6),
            scroll.trailingAnchor.constraint(equalTo: trailingAnchor, constant: -6),
            stack.topAnchor.constraint(equalTo: scroll.contentLayoutGuide.topAnchor),
            stack.bottomAnchor.constraint(equalTo: scroll.contentLayoutGuide.bottomAnchor),
            stack.leadingAnchor.constraint(equalTo: scroll.contentLayoutGuide.leadingAnchor),
            stack.trailingAnchor.constraint(equalTo: scroll.contentLayoutGuide.trailingAnchor),
            stack.widthAnchor.constraint(equalTo: scroll.frameLayoutGuide.widthAnchor),
        ])

        let L = VK.letter, ctrl = VK.ctrl, shift = VK.shift, alt = VK.alt
        let aim = KeyButton("Aim", .action({}))
        aim.kind = .action { [weak self, weak aim] in if let t = self?.onAimCycle?() { aim?.setTitle(t) } }
        stack.addArrangedSubview(aim); aimButton = aim
        // Hold keys (keep a finger on them while drawing with the pencil).
        add("Hand\n(Space)", .hold(VK.space))
        add("Alt\npicker", .hold(alt))
        add("Ctrl", .hold(ctrl))
        add("Shift", .hold(shift))
        // History
        add("Undo", .chord([ctrl, alt, L("Z")]))
        add("Redo", .chord([ctrl, shift, L("Z")]))
        // Tools & brush
        add("Brush", .chord([L("B")]))
        add("Eraser", .chord([L("E")]))
        add("Brush −", .chord([VK.openBracket]))
        add("Brush +", .chord([VK.closeBracket]))
        add("Softer", .chord([shift, VK.openBracket]))
        add("Harder", .chord([shift, VK.closeBracket]))
        add("Swap\ncolors", .chord([L("X")]))
        add("Default\ncolors", .chord([L("D")]))
        add("Lasso", .chord([L("L")]))
        add("Move", .chord([L("V")]))
        // View & document
        add("Fit", .chord([ctrl, VK.digit(0)]))
        add("100%", .chord([ctrl, VK.digit(1)]))
        add("Hide\npanels", .chord([VK.tab]))
        add("Deselect", .chord([ctrl, L("D")]))
        add("Transform", .chord([ctrl, L("T")]))
        add("Save", .chord([ctrl, L("S")]))

        let flip = UIButton(type: .system)
        flip.setTitle("⇄", for: .normal)
        flip.tintColor = .lightGray
        flip.addTarget(self, action: #selector(flipTapped), for: .touchUpInside)
        stack.addArrangedSubview(flip)
    }
    required init?(coder: NSCoder) { fatalError() }

    private func add(_ title: String, _ kind: KeyButton.Kind) {
        let b = KeyButton(title, kind)
        b.onKey = { [weak self] down, vk in self?.onKey?(down, vk) }
        stack.addArrangedSubview(b)
    }

    @objc private func flipTapped() { onSideFlip?() }
}
