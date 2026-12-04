import SwiftUI
import AppKit
import SafeNetCore

/// SafeNet's own icon set: a few strokes on a 24-unit grid, one line weight, round caps — the
/// same hand as the "сетевая снежинка" mark. Replaces SF Symbols, whose shapes and weights
/// differ from icon to icon. Unknown names fall back to the SF Symbol of that name.
enum Glyph: String, CaseIterable {
    case shield, shieldCheck, lock, lockOpen, apps, allowed, wifi, wifiOff, pulse, list, sliders
    case check, checkCircle, cross, crossCircle, minusCircle, plus, warning, info, question
    case pause, play, power, snow, globe, branch, arrowRight, refresh, link, clock, ring, radioOn

    /// SF Symbol names used around the app -> glyph.
    static func named(_ sf: String) -> Glyph? {
        switch sf {
        case "shield.lefthalf.filled", "shield": return .shield
        case "checkmark.shield", "checkmark.shield.fill": return .shieldCheck
        case "lock.shield", "lock.fill", "lock": return .lock
        case "lock.open", "lock.open.fill": return .lockOpen
        case "square.grid.2x2": return .apps
        case "checkmark.seal": return .allowed
        case "wifi": return .wifi
        case "wifi.slash": return .wifiOff
        case "stethoscope", "waveform.path.ecg": return .pulse
        case "list.bullet.rectangle", "list.bullet": return .list
        case "gearshape", "slider.horizontal.3": return .sliders
        case "checkmark": return .check
        case "checkmark.circle", "checkmark.circle.fill": return .checkCircle
        case "xmark": return .cross
        case "xmark.circle", "xmark.circle.fill", "xmark.octagon", "xmark.octagon.fill", "xmark.shield": return .crossCircle
        case "minus.circle": return .minusCircle
        case "plus", "plus.circle": return .plus
        case "exclamationmark.triangle", "exclamationmark.triangle.fill", "exclamationmark.circle": return .warning
        case "info.circle": return .info
        case "questionmark.circle": return .question
        case "pause.circle", "pause", "pause.fill": return .pause
        case "play.circle", "play", "play.fill": return .play
        case "power": return .power
        case "snowflake", "exclamationmark.shield": return .snow
        case "globe": return .globe
        case "arrow.triangle.branch": return .branch
        case "arrow.right": return .arrowRight
        case "arrow.triangle.2.circlepath", "arrow.clockwise": return .refresh
        case "link": return .link
        case "hourglass", "clock": return .clock
        case "circle": return .ring
        case "largecircle.fill.circle": return .radioOn
        default: return nil
        }
    }

    /// Strokes and solid parts, in a 24×24 box (y down).
    var paths: (stroke: Path, fill: Path) {
        var s = Path(), f = Path()
        func line(_ pts: [CGPoint]) { guard let a = pts.first else { return }; s.move(to: a); pts.dropFirst().forEach { s.addLine(to: $0) } }
        func p(_ x: CGFloat, _ y: CGFloat) -> CGPoint { CGPoint(x: x, y: y) }
        func circle(_ cx: CGFloat, _ cy: CGFloat, _ r: CGFloat) { s.addEllipse(in: CGRect(x: cx - r, y: cy - r, width: 2 * r, height: 2 * r)) }
        func dot(_ cx: CGFloat, _ cy: CGFloat, _ r: CGFloat = 1.25) { f.addEllipse(in: CGRect(x: cx - r, y: cy - r, width: 2 * r, height: 2 * r)) }
        func shieldOutline() {
            s.move(to: p(12, 3))
            s.addLine(to: p(19, 5.8))
            s.addLine(to: p(19, 11.2))
            s.addCurve(to: p(12, 21), control1: p(19, 15.6), control2: p(16, 19.3))
            s.addCurve(to: p(5, 11.2), control1: p(8, 19.3), control2: p(5, 15.6))
            s.addLine(to: p(5, 5.8))
            s.closeSubpath()
        }
        func lockBody() { s.addRoundedRect(in: CGRect(x: 5.5, y: 10.5, width: 13, height: 9.5), cornerSize: CGSize(width: 2.5, height: 2.5)) }
        switch self {
        case .shield: shieldOutline()
        case .shieldCheck: shieldOutline(); line([p(8.8, 12), p(11.2, 14.4), p(15.4, 9.8)])
        case .lock:
            lockBody()
            s.move(to: p(8.5, 10.5)); s.addLine(to: p(8.5, 8)); s.addArc(center: p(12, 8), radius: 3.5, startAngle: .degrees(180), endAngle: .degrees(0), clockwise: false)
            s.addLine(to: p(15.5, 10.5))
            dot(12, 15.2, 1.2)
        case .lockOpen:
            lockBody()
            s.move(to: p(8.5, 10.5)); s.addLine(to: p(8.5, 7.5)); s.addArc(center: p(12, 7.5), radius: 3.5, startAngle: .degrees(180), endAngle: .degrees(-10), clockwise: false)
            dot(12, 15.2, 1.2)
        case .apps:
            for (x, y) in [(4.5, 4.5), (13.5, 4.5), (4.5, 13.5), (13.5, 13.5)] as [(CGFloat, CGFloat)] {
                s.addRoundedRect(in: CGRect(x: x, y: y, width: 6, height: 6), cornerSize: CGSize(width: 1.8, height: 1.8))
            }
        case .allowed: circle(12, 12, 8.5); line([p(8.2, 12.2), p(10.9, 14.9), p(15.9, 9.4)])
        case .wifi, .wifiOff:
            for r in [5.2, 10] as [CGFloat] {
                let a0 = CGFloat.pi * 1.22, a1 = CGFloat.pi * 1.78
                s.move(to: p(12 + r * cos(a0), 18.5 + r * sin(a0)))
                s.addArc(center: p(12, 18.5), radius: r, startAngle: .radians(a0), endAngle: .radians(a1), clockwise: false)
            }
            dot(12, 18.5, 1.5)
            if self == .wifiOff { line([p(4.5, 4.5), p(19.5, 19.5)]) }
        case .pulse: line([p(3, 12.5), p(7.5, 12.5), p(9.8, 7), p(14, 18), p(16.4, 12.5), p(21, 12.5)])
        case .list:
            for y in [7, 12, 17] as [CGFloat] { line([p(9.5, y), p(19.5, y)]); dot(5.5, y, 1.25) }
        case .sliders:
            line([p(4, 8), p(20, 8)]); line([p(4, 16), p(20, 16)])
            f.addEllipse(in: CGRect(x: 12.5, y: 5.5, width: 5, height: 5)); f.addEllipse(in: CGRect(x: 6.5, y: 13.5, width: 5, height: 5))
        case .check: line([p(5, 12.5), p(10, 17.2), p(19, 7.5)])
        case .checkCircle: circle(12, 12, 8.5); line([p(8.2, 12.2), p(10.9, 14.9), p(15.9, 9.4)])
        case .cross: line([p(6.5, 6.5), p(17.5, 17.5)]); line([p(17.5, 6.5), p(6.5, 17.5)])
        case .crossCircle: circle(12, 12, 8.5); line([p(9, 9), p(15, 15)]); line([p(15, 9), p(9, 15)])
        case .minusCircle: circle(12, 12, 8.5); line([p(8.5, 12), p(15.5, 12)])
        case .plus: line([p(12, 5.5), p(12, 18.5)]); line([p(5.5, 12), p(18.5, 12)])
        case .warning:
            s.move(to: p(12, 4.2)); s.addLine(to: p(20.5, 19)); s.addLine(to: p(3.5, 19)); s.closeSubpath()
            line([p(12, 9.8), p(12, 13.6)]); dot(12, 16.3, 1.1)
        case .info: circle(12, 12, 8.5); line([p(12, 11), p(12, 16)]); dot(12, 8, 1.1)
        case .question:
            circle(12, 12, 8.5)
            s.move(to: p(9.6, 9.8)); s.addCurve(to: p(14.4, 9.8), control1: p(9.8, 7), control2: p(14.2, 7))
            s.addCurve(to: p(12, 13.4), control1: p(14.6, 11.6), control2: p(12, 11.8))
            dot(12, 16.2, 1.1)
        case .pause: line([p(9.5, 6.5), p(9.5, 17.5)]); line([p(14.5, 6.5), p(14.5, 17.5)])
        case .play:
            s.move(to: p(8.5, 6.2)); s.addLine(to: p(17.5, 12)); s.addLine(to: p(8.5, 17.8)); s.closeSubpath()
        case .power:
            s.move(to: p(16.6, 7.6)); s.addArc(center: p(12, 12.6), radius: 6.8, startAngle: .degrees(-48), endAngle: .degrees(228), clockwise: false)
            line([p(12, 4), p(12, 11.5)])
        case .snow:
            for i in 0..<3 {
                let a = CGFloat(i) * .pi / 3 - .pi / 2
                line([p(12 + cos(a) * 8.5, 12 + sin(a) * 8.5), p(12 - cos(a) * 8.5, 12 - sin(a) * 8.5)])
                for sgn in [1.0, -1.0] as [CGFloat] {
                    let tip = p(12 + cos(a) * 5.6 * sgn, 12 + sin(a) * 5.6 * sgn)
                    for side in [1.0, -1.0] as [CGFloat] {
                        let b = a + side * .pi / 4.2
                        line([tip, p(tip.x + cos(b) * 2.6 * sgn, tip.y + sin(b) * 2.6 * sgn)])
                    }
                }
            }
        case .globe:
            circle(12, 12, 8.5)
            s.addEllipse(in: CGRect(x: 8.4, y: 3.5, width: 7.2, height: 17))
            line([p(3.5, 12), p(20.5, 12)])
        case .branch:
            line([p(12, 20.5), p(12, 12.5)]); line([p(12, 12.5), p(6, 4.5)]); line([p(12, 12.5), p(18, 4.5)])
            dot(6, 4.5, 1.4); dot(18, 4.5, 1.4)
        case .arrowRight: line([p(5, 12), p(19, 12)]); line([p(13.5, 6.5), p(19, 12), p(13.5, 17.5)])
        case .refresh:
            let r: CGFloat = 7, a0: CGFloat = .pi * 0.15, a1: CGFloat = .pi * 1.8
            s.move(to: p(12 + r * cos(a0), 12 + r * sin(a0)))
            s.addArc(center: p(12, 12), radius: r, startAngle: .radians(a0), endAngle: .radians(a1), clockwise: false)
            let e = p(12 + r * cos(a1), 12 + r * sin(a1))
            let tx = -sin(a1), ty = cos(a1)                       // direction of travel at the end
            for turn in [0.6, -0.6] as [CGFloat] {
                let bx = -(tx * cos(turn) - ty * sin(turn)), by = -(tx * sin(turn) + ty * cos(turn))
                line([e, p(e.x + bx * 3.6, e.y + by * 3.6)])
            }
        case .link:
            s.addRoundedRect(in: CGRect(x: 3.5, y: 9, width: 10, height: 6), cornerSize: CGSize(width: 3, height: 3))
            s.addRoundedRect(in: CGRect(x: 10.5, y: 9, width: 10, height: 6), cornerSize: CGSize(width: 3, height: 3))
        case .clock: circle(12, 12, 8.5); line([p(12, 7.2), p(12, 12), p(15.4, 14)])
        case .ring: circle(12, 12, 8)
        case .radioOn: circle(12, 12, 8); dot(12, 12, 4)
        }
        return (s, f)
    }
}

/// Draws a glyph at `size` points in the current foreground colour.
struct GlyphShape: Shape {
    let glyph: Glyph
    let fill: Bool
    func path(in rect: CGRect) -> Path {
        let p = fill ? glyph.paths.fill : glyph.paths.stroke
        let k = min(rect.width, rect.height) / 24
        return p.applying(CGAffineTransform(scaleX: k, y: k).translatedBy(x: rect.minX / k, y: rect.minY / k))
    }
}

/// An icon by name (SF Symbol names map to the own set; unknown ones stay SF Symbols).
struct Icon: View {
    let name: String
    var size: CGFloat = 13
    /// Line weight relative to the size (1.65 units on the 24 grid by default).
    var weight: CGFloat = 1.65

    init(_ name: String, size: CGFloat = 13, weight: CGFloat = 1.65) {
        self.name = name; self.size = size; self.weight = weight
    }

    var body: some View {
        if let g = Glyph.named(name) {
            ZStack {
                GlyphShape(glyph: g, fill: false)
                    .stroke(style: StrokeStyle(lineWidth: max(1, size * weight / 24), lineCap: .round, lineJoin: .round))
                GlyphShape(glyph: g, fill: true)
            }
            .frame(width: size, height: size)
            // Sit on the text baseline like an SF Symbol does.
            .alignmentGuide(.firstTextBaseline) { d in d.height * 0.82 }
            .alignmentGuide(.lastTextBaseline) { d in d.height * 0.82 }
            .accessibilityHidden(true)
        } else {
            Image(systemName: name).font(.system(size: size * 0.92)).accessibilityHidden(true)
        }
    }
}

extension Glyph {
    /// Template image for the menu bar (AppKit tints it for light / dark bars and highlight).
    func templateImage(size: CGFloat = 16, weight: CGFloat = 1.8) -> NSImage {
        let paths = self.paths
        let img = NSImage(size: NSSize(width: size, height: size), flipped: true) { rect in
            let k = rect.width / 24
            let t = CGAffineTransform(scaleX: k, y: k)
            guard let ctx = NSGraphicsContext.current?.cgContext else { return false }
            ctx.setStrokeColor(NSColor.black.cgColor)
            ctx.setFillColor(NSColor.black.cgColor)
            ctx.setLineWidth(max(1, size * weight / 24))
            ctx.setLineCap(.round); ctx.setLineJoin(.round)
            ctx.addPath(paths.stroke.cgPath.copy(using: [t]) ?? paths.stroke.cgPath)
            ctx.strokePath()
            ctx.addPath(paths.fill.cgPath.copy(using: [t]) ?? paths.fill.cgPath)
            ctx.fillPath()
            return true
        }
        img.isTemplate = true
        return img
    }
}
