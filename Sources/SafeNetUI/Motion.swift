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

    /// `withAnimation` that becomes an instant change under Reduce motion.
    static func perform(_ a: Animation = spring, _ body: () -> Void) {
        if reduced { body() } else { withAnimation(a, body) }
    }
}

extension View {
    /// Digits roll when the number changes (macOS 14+; a cross-fade before).
    @ViewBuilder func numericTransition() -> some View {
        if #available(macOS 14.0, *) { self.contentTransition(.numericText()) } else { self }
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
/// connecting). Nothing is drawn under Reduce motion.
struct PulseRing: View {
    let color: Color
    var size: CGFloat = 8
    @Environment(\.accessibilityReduceMotion) private var reduce
    @State private var on = false
    var body: some View {
        Circle()
            .stroke(color, lineWidth: 1.2)
            .frame(width: size, height: size)
            .scaleEffect(on ? 2.6 : 1)
            .opacity(reduce ? 0 : (on ? 0 : 0.7))
            .onAppear {
                guard !reduce else { return }
                withAnimation(.easeOut(duration: 1.6).repeatForever(autoreverses: false)) { on = true }
            }
            .allowsHitTesting(false)
            .accessibilityHidden(true)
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
                .motion(.linear(duration: 1), value: progress)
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
            .opacity(shown || reduce ? 1 : startingOpacity)
            .offset(y: shown || reduce ? 0 : 6)
            .onAppear {
                guard !reduce else { shown = true; return }
                withAnimation(animation) { shown = true }
            }
    }
}

extension View {
    func appearLift(_ index: Int = 0) -> some View {
        modifier(AppearLift(animation: .easeOut(duration: 0.32).delay(Double(min(index, 6)) * 0.045)))
    }

    func tabReveal<ID: Hashable>(id: ID) -> some View {
        modifier(AppearLift(animation: .easeOut(duration: 0.22), startingOpacity: 0.72))
            .id(id)
    }

    func spinning(_ active: Bool) -> some View { modifier(Spinning(active: active)) }
}
