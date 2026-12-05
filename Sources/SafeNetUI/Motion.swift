import SwiftUI
import AppKit

/// Motion vocabulary: short, soft, and off when the user asked macOS to reduce motion
/// (System Settings → Accessibility → Display → Reduce motion).
enum Motion {
    /// Layout changes: tab underline, cards appearing, switches.
    static let spring = Animation.spring(response: 0.34, dampingFraction: 0.86)
    /// Colour and text changes.
    static let ease = Animation.easeInOut(duration: 0.28)
    /// Slow ambient changes (state wash).
    static let slow = Animation.easeInOut(duration: 0.7)

    static var reduced: Bool { NSWorkspace.shared.accessibilityDisplayShouldReduceMotion }

    /// Intel Macs (this slice of the universal binary) and Low Power Mode: keep the small
    /// feedback (switches, hover, underlines) but skip decorative motion that redraws large
    /// areas or digits frame by frame. SwiftUI computes every animation frame on the main
    /// thread, and on Intel that work is what the user feels as a freeze.
    static var lite: Bool {
        #if arch(x86_64)
        return true
        #else
        return ProcessInfo.processInfo.isLowPowerModeEnabled
        #endif
    }

    /// `withAnimation` that becomes an instant change under Reduce motion.
    static func perform(_ a: Animation = spring, _ body: () -> Void) {
        if reduced { body() } else { withAnimation(a, body) }
    }
}

extension View {
    /// Digits roll when the number changes (macOS 14+; a cross-fade before).
    @ViewBuilder func numericTransition() -> some View {
        if #available(macOS 14.0, *), !Motion.lite { self.contentTransition(.numericText()) } else { self }
    }

    /// Animation tied to a value, skipped under Reduce motion.
    func motion<V: Equatable>(_ a: Animation, value: V) -> some View {
        modifier(MotionModifier(animation: a, value: value))
    }
}

private struct MotionModifier<V: Equatable>: ViewModifier {
    @Environment(\.accessibilityReduceMotion) private var reduce
    let animation: Animation
    let value: V
    func body(content: Content) -> some View { content.animation(reduce ? nil : animation, value: value) }
}

/// A ring that grows out of a dot and fades, again and again: "something is going on" (frozen,
/// connecting). Runs as a Core Animation loop in the render server, so it costs the app's main
/// thread nothing per frame (a SwiftUI `repeatForever` re-renders the window 60 times a second
/// for as long as the app stays frozen). Nothing is drawn under Reduce motion.
struct PulseRing: View {
    let color: Color
    var size: CGFloat = 8
    @Environment(\.accessibilityReduceMotion) private var reduce
    var body: some View {
        Group {
            if reduce {
                Color.clear
            } else {
                PulseLayer(color: NSColor(color), diameter: size)
                    .frame(width: size * PulseLayer.growth, height: size * PulseLayer.growth)
            }
        }
        .frame(width: size, height: size)
        .allowsHitTesting(false)
        .accessibilityHidden(true)
    }
}

private struct PulseLayer: NSViewRepresentable {
    static let growth: CGFloat = 2.6
    let color: NSColor
    let diameter: CGFloat

    func makeNSView(context: Context) -> RingView { RingView() }
    func updateNSView(_ v: RingView, context: Context) { v.configure(color: color, diameter: diameter) }

    final class RingView: NSView {
        private let ring = CAShapeLayer()
        private var color: NSColor = .clear

        override init(frame: NSRect) {
            super.init(frame: frame)
            wantsLayer = true
            layer?.masksToBounds = false
            ring.fillColor = nil
            ring.lineWidth = 1.2
            layer?.addSublayer(ring)
        }
        required init?(coder: NSCoder) { nil }

        override func hitTest(_ point: NSPoint) -> NSView? { nil }

        func configure(color: NSColor, diameter: CGFloat) {
            self.color = color
            let box = CGRect(x: 0, y: 0, width: diameter, height: diameter)
            if ring.bounds != box {
                ring.bounds = box
                ring.path = CGPath(ellipseIn: box.insetBy(dx: 0.6, dy: 0.6), transform: nil)
            }
            updateColor()
            needsLayout = true
        }

        private func updateColor() {
            var cg = color.cgColor
            effectiveAppearance.performAsCurrentDrawingAppearance { cg = color.cgColor }
            ring.strokeColor = cg
        }

        override func viewDidChangeEffectiveAppearance() { super.viewDidChangeEffectiveAppearance(); updateColor() }

        override func layout() {
            super.layout()
            CATransaction.begin(); CATransaction.setDisableActions(true)
            ring.position = CGPoint(x: bounds.midX, y: bounds.midY)
            CATransaction.commit()
        }

        override func viewDidMoveToWindow() {
            super.viewDidMoveToWindow()
            ring.removeAllAnimations()
            guard window != nil else { return }
            let scale = CABasicAnimation(keyPath: "transform.scale")
            scale.fromValue = 1; scale.toValue = PulseLayer.growth
            let fade = CABasicAnimation(keyPath: "opacity")
            fade.fromValue = 0.7; fade.toValue = 0
            let g = CAAnimationGroup()
            g.animations = [scale, fade]
            g.duration = 1.6
            g.timingFunction = CAMediaTimingFunction(name: .easeOut)
            g.repeatCount = .infinity
            g.isRemovedOnCompletion = false
            ring.opacity = 0
            ring.add(g, forKey: "pulse")
        }
    }
}

/// Continuous rotation while `active` (a refresh glyph during a check).
struct Spinning: ViewModifier {
    let active: Bool
    @Environment(\.accessibilityReduceMotion) private var reduce
    @State private var angle: Double = 0
    func body(content: Content) -> some View {
        content
            .rotationEffect(.degrees(angle))
            .onChange(of: active) { on in start(on) }
            .onAppear { start(active) }
    }
    private func start(_ on: Bool) {
        guard !reduce else { return }
        if on {
            angle = 0
            withAnimation(.linear(duration: 0.9).repeatForever(autoreverses: false)) { angle = 360 }
        } else {
            withAnimation(.easeOut(duration: 0.2)) { angle = 0 }
        }
    }
}

/// Countdown ring: the share of the freeze time that is left, in the state colour.
struct CountdownRing: View {
    let progress: Double
    let color: Color
    var size: CGFloat = 34
    var body: some View {
        ZStack {
            Circle().stroke(color.opacity(0.18), lineWidth: 3)
            Circle()
                .trim(from: 0, to: max(0, min(1, progress)))
                .stroke(color, style: StrokeStyle(lineWidth: 3, lineCap: .round))
                .rotationEffect(.degrees(-90))
                // Ticks every second; easing each tick keeps SwiftUI animating nonstop while
                // frozen, so lite mode just steps.
                .motion(Motion.lite ? .linear(duration: 0) : .linear(duration: 1), value: progress)
        }
        .frame(width: size, height: size)
        .accessibilityHidden(true)
    }
}

/// Moves and fades in newly mounted content without keeping the outgoing view alive.
private struct AppearLift: ViewModifier {
    let animation: Animation
    var startingOpacity = 0.0
    @Environment(\.accessibilityReduceMotion) private var reduce
    @State private var shown = false
    func body(content: Content) -> some View {
        content
            .opacity(shown || reduce || Motion.lite ? 1 : startingOpacity)
            .offset(y: shown || reduce || Motion.lite ? 0 : 6)
            .onAppear {
                guard !reduce, !Motion.lite else { shown = true; return }
                withAnimation(animation) { shown = true }
            }
    }
}

extension View {
    func appearLift(_ index: Int = 0) -> some View {
        modifier(AppearLift(animation: .easeOut(duration: 0.32).delay(Double(min(index, 6)) * 0.045)))
    }

    func spinning(_ active: Bool) -> some View { modifier(Spinning(active: active)) }
}
