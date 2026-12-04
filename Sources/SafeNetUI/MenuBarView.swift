import SwiftUI
import AppKit
import SafeNetCore

/// Compact network status and protection actions. App selection lives in the panel.
public struct MenuBarView: View {
    @ObservedObject var model: AppState
    @EnvironmentObject var theme: Theme

    public init(model: AppState) { self.model = model }

    public var body: some View {
        VStack(alignment: .leading, spacing: theme.spacing + 2) {
            header
            ipBlock
            VPNMenuRow(model: model, vpn: model.vpn, openPanel: { model.requestedTab = .vpn; openPanel() })
            notices
            buttons
        }
        .padding(theme.padding + 4)
        .frame(width: 300)
        // State changes: the title cross-fades, cards slide in and out.
        .motion(Motion.spring, value: model.state)
        .background(
            ZStack {
                GlassBackground(material: .popover)
                theme.palette.background.swiftUIColor.opacity(theme.isDark ? 0.55 : 0.45)
            }
        )
    }

    // MARK: Sections

    private var notices: some View {
        let p = theme.palette
        return VStack(alignment: .leading, spacing: theme.spacing) {
            if model.testMode != nil {
                Text(model.configReadOnly
                     ? "Подставной IP вместо проверки. Настройки не сохраняются."
                     : "Подставной IP вместо проверки (SAFENET_FAKE_IP).")
                    .font(theme.font(11, weight: .medium)).foregroundColor(p.frozen.swiftUIColor)
                    .fixedSize(horizontal: false, vertical: true)
            }
            ForEach(warnings, id: \.self) { w in
                Label(w, systemImage: "exclamationmark.triangle")
                    .font(theme.font(11)).foregroundColor(p.frozen.swiftUIColor)
                    .fixedSize(horizontal: false, vertical: true)
            }
            ForEach(model.messages, id: \.text) { m in
                Label(m.text, systemImage: m.isError ? "xmark.octagon" : "info.circle")
                    .font(theme.font(11)).foregroundColor((m.isError ? p.danger : p.muted).swiftUIColor)
                    .fixedSize(horizontal: false, vertical: true)
            }
            if let u = UpdateText.menuLine(model.updateState) {
                HStack(spacing: theme.smallGap) {
                    Label(u, systemImage: "arrow.down.circle")
                        .font(theme.font(11)).foregroundColor(p.accent.swiftUIColor)
                        .fixedSize(horizontal: false, vertical: true)
                    if case .available = model.updateState {
                        Spacer(minLength: 4)
                        Button("Обновить") { model.installUpdate() }
                            .buttonStyle(SNButtonStyle(kind: .secondary, theme: theme)).fixedSize()
                    }
                }
            }
            if model.needsAllowSetup { FirstRunCard(model: model, openPanel: openPanel) }
            if case .frozen(_, let r, let d) = model.state {
                FrozenCard(model: model, reason: r, deadline: d)
                    .transition(.opacity.combined(with: .scale(scale: 0.96, anchor: .top)))
            }
            if case .closed(let at) = model.state {
                Text("Закрыты в \(at.formatted(date: .omitted, time: .shortened)); вернутся под защиту после успешной проверки")
                    .font(theme.font(11)).foregroundColor(p.danger.swiftUIColor)
                    .fixedSize(horizontal: false, vertical: true)
            }
        }
    }

    private var header: some View {
        let p = theme.palette
        return HStack(spacing: theme.spacing - 2) {
            AppMark(size: 26, state: stateColor(model.state, p), ring: p.background.swiftUIColor)
                .overlay(alignment: .bottomTrailing) {
                    if case .frozen = model.state {
                        PulseRing(color: stateColor(model.state, p).swiftUIColor, size: 9.4).offset(x: 2.6, y: 2.6)
                    }
                }
            if case .paused(let until?) = model.state {
                TimelineView(.periodic(from: Date(), by: 1)) { ctx in
                    Text("Пауза, ещё \(Format.countdown(until.timeIntervalSince(ctx.date)))")
                        .font(theme.display(13)).foregroundColor(p.text.swiftUIColor)
                }
            } else {
                let title = Format.stateTitle(model.state, hasApps: model.hasProtectedApps)
                Text(title)
                    .font(theme.display(13)).foregroundColor(p.text.swiftUIColor)
                    .id(title)
                    .transition(.opacity.combined(with: .offset(y: 4)))
            }
            if model.testMode != nil { Badge(text: "Тест", color: p.frozen) }
            Spacer(minLength: 4)
            Button(action: model.quit) {
                Icon("power", size: 15, weight: 1.9)
                    .frame(width: 24, height: 24)
                    .background(Circle().fill(p.text.swiftUIColor.opacity(Metrics.neutralFill)))
            }
            .buttonStyle(.plain)
            .foregroundColor(p.muted.swiftUIColor)
            .help("Выйти из SafeNet")
            .accessibilityLabel("Выйти из SafeNet")
        }
    }

    private var ipBlock: some View {
        let p = theme.palette
        return VStack(alignment: .leading, spacing: theme.smallGap + 2) {
            if let a = model.lastIP {
                Text(a.ip)
                    .font(theme.display(30))
                    .foregroundColor(p.text.swiftUIColor)
                    .lineLimit(1).minimumScaleFactor(0.55).textSelection(.enabled)
                    .numericTransition()
                    .motion(Motion.spring, value: a.ip)
            } else if let country = model.status.sharedCountry {
                Text("\(Format.flag(country)) \(Format.countryName(country)), несколько IP")
                    .font(theme.display(17)).foregroundColor(p.text.swiftUIColor)
            } else {
                Text(model.status.snapshot?.online == false ? "Нет сети" : (model.status.lastCheck == nil ? "Проверка…" : "IP не подтверждён"))
                    .font(theme.display(20)).foregroundColor(p.muted.swiftUIColor)
            }
            NetworkFacts(model: model)
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .padding(.vertical, theme.smallGap)
        .background(StateHalo(color: stateColor(model.state, p)))
    }

    private var buttons: some View {
        HStack(spacing: theme.spacing - 4) {
            if case .paused = model.state {
                Button("Возобновить") { model.resumeProtection() }
                    .buttonStyle(SNButtonStyle(kind: .secondary, theme: theme))
            } else {
                Menu {
                    Button("\(Int(model.defaultPause / 60)) мин (по умолчанию)") { model.pause() }
                    Button("5 мин") { model.pause(for: 5 * 60) }
                    Button("15 мин") { model.pause(for: 15 * 60) }
                    Button("1 час") { model.pause(for: 60 * 60) }
                    Button("До перезапуска") { model.pauseUntilRestart() }
                } label: {
                    Text("Пауза").font(theme.font(12, weight: .semibold))
                }
                .menuStyle(.borderlessButton)
                .menuIndicator(.hidden)
                .fixedSize()
                .frame(maxWidth: .infinity)
                .padding(.vertical, theme.rowPadding + 1)
                .background(Capsule().fill(theme.palette.text.swiftUIColor.opacity(Metrics.neutralFill)))
                .overlay(Capsule().strokeBorder(theme.palette.text.swiftUIColor.opacity(Metrics.tintStroke),
                                                lineWidth: Metrics.hairlineWidth))
            }
            Button("Открыть панель") { openPanel() }
                .buttonStyle(SNButtonStyle(kind: .primary, theme: theme))
        }
    }

    // MARK: Text

    private var warnings: [String] {
        var w: [String] = []
        let s = model.status
        if let pw = model.proxyWarning { w.append(pw) }
        if s.dnsUnknown { w.append("DNS: нет данных о серверах, утечку проверить нельзя") }
        if model.config.dnsCheck == .warn, s.observation?.dnsLeak == true { w.append("Возможна утечка DNS мимо VPN") }
        if model.status.observation?.trustedNetwork == true { w.append("Доверенная сеть: VPN не требуется") }
        return w
    }

    private func openPanel() { PanelOpener.openFromCLI { _ in } }
}

/// Country, tunnel and IPv6 under the IP: three small facts, each with its own symbol.
struct NetworkFacts: View {
    @ObservedObject var model: AppState
    @EnvironmentObject var theme: Theme

    var body: some View {
        let p = theme.palette
        HStack(spacing: theme.spacing) {
            if let a = model.lastIP {
                if a.country.isEmpty {
                    fact(Icon("questionmark.circle", size: 12), "Страна неизвестна", p.muted)
                } else {
                    fact(Text(Format.flag(a.country)), Format.countryName(a.country), p.muted)
                }
            }
            if !model.status.splitIPs.isEmpty {
                fact(Icon("arrow.triangle.branch", size: 12), "Раздельно", p.muted)
                    .help("Часть трафика идёт мимо VPN (так настроен VPN): некоторые сервисы видят \(model.status.splitIPs.joined(separator: ", ")). Пропускать ли ИИ-сервисы, решает проверка маршрута до них.")
            }
            if let s = model.snapshot {
                fact(Icon(s.hasTunnel ? "lock.fill" : "lock.open", size: 12), s.hasTunnel ? "VPN" : "Без VPN",
                     s.hasTunnel ? p.muted : p.frozen)
            }
            if model.config.checkIPv6 {
                let leak = model.status.observation?.ipv6Leak == true
                fact(Icon(leak ? "exclamationmark.triangle.fill" : "checkmark", size: 12), leak ? "Утечка IPv6" : "IPv6",
                     leak ? p.danger : p.muted)
            }
        }
        .font(theme.font(11, weight: .medium))
        .lineLimit(1)
    }

    private func fact<I: View>(_ icon: I, _ text: String, _ color: RGB) -> some View {
        HStack(spacing: 4) {
            icon.font(.system(size: 10, weight: .semibold))
            Text(text)
        }
        .foregroundColor(color.swiftUIColor)
    }
}

/// State dot with a soft glow of the same colour.
struct StatusDot: View {
    let color: RGB
    /// A ring keeps growing out of the dot (frozen, connecting).
    var pulsing = false
    var body: some View {
        Circle().fill(color.swiftUIColor).frame(width: 8, height: 8)
            .overlay { if pulsing { PulseRing(color: color.swiftUIColor, size: 8) } }
            .motion(Motion.ease, value: color)
            .background(Circle().fill(RadialGradient(colors: [color.swiftUIColor.opacity(0.45), color.swiftUIColor.opacity(0)],
                                                     center: .center, startRadius: 3, endRadius: 9))
                .frame(width: 18, height: 18))
            .accessibilityHidden(true)
    }
}

/// The one loud element: a soft wash of the state colour behind the IP address. An elliptical
/// gradient that reaches zero at its own edge, so it never shows a border.
struct StateHalo: View {
    let color: RGB
    var body: some View {
        // A new state colour cross-fades in over ~0.7 s instead of switching.
        ZStack {
            wash.id("\(color.r)-\(color.g)-\(color.b)").transition(.opacity)
        }
        .motion(Motion.slow, value: color)
        .allowsHitTesting(false)
        .accessibilityHidden(true)
    }

    private var wash: some View {
        EllipticalGradient(stops: [.init(color: color.swiftUIColor.opacity(0.24), location: 0),
                                   .init(color: color.swiftUIColor.opacity(0.10), location: 0.45),
                                   .init(color: color.swiftUIColor.opacity(0), location: 1)],
                           center: UnitPoint(x: 0.3, y: 0.5), startRadiusFraction: 0, endRadiusFraction: 0.5)
            .padding(.horizontal, -40).padding(.vertical, -30)
            .allowsHitTesting(false)
            .accessibilityHidden(true)
    }
}

/// One line in the menu for the built-in VPN: state, server and the on/off switch. Hidden until
/// a server is added.
struct VPNMenuRow: View {
    @ObservedObject var model: AppState
    @ObservedObject var vpn: VPNController
    let openPanel: () -> Void
    @EnvironmentObject var theme: Theme

    var body: some View {
        let p = theme.palette
        if vpn.settings.selectedProfile != nil {
            let on = vpn.settings.enabled
            HStack(spacing: theme.spacing - 4) {
                Icon("lock.shield", size: 15)
                    .foregroundColor((on ? (vpn.isRunning ? p.ok : p.frozen) : p.muted).swiftUIColor)
                Button(action: openPanel) {
                    VStack(alignment: .leading, spacing: 1) {
                        Text(on ? (vpn.isRunning ? "VPN подключён" : (vpn.busy ?? "VPN не подключён")) : "VPN выключен")
                            .font(theme.font(12, weight: .semibold)).foregroundColor(p.text.swiftUIColor)
                        Text(vpn.settings.selectedProfile?.name ?? "").font(theme.font(10)).foregroundColor(p.muted.swiftUIColor).lineLimit(1)
                    }
                }
                .buttonStyle(.plain)
                Spacer()
                Toggle("VPN", isOn: Binding(get: { on }, set: { $0 ? vpn.connect() : vpn.disconnect() }))
                    .toggleStyle(SNSwitchStyle(theme: theme, showLabel: false))
                    .disabled(vpn.busy != nil)
            }
        }
    }
}
