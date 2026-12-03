import SwiftUI
import AppKit
import Combine
import SafeNetCore

/// The menu-bar item and its window, done in AppKit instead of `MenuBarExtra`.
///
/// `MenuBarExtra` always hangs its window under the status item and refuses to be moved
/// (its window overrides `setFrame`). With a menu-bar manager (Vorssaint, Bartender, Ice) or a
/// crowded notch bar the real item sits above the screen, so the window opened half off-screen
/// or in the middle of it; it also never shrank after its content got shorter. Here SafeNet
/// places the window itself (`StatusMenu.placement`) and keeps it exactly as tall as its content.
final class StatusMenu: NSObject {
    static var shared: StatusMenu?

    private let model: AppState
    private let item = NSStatusBar.system.statusItem(withLength: NSStatusItem.variableLength)
    private var panel: MenuPanel?
    private var host: NSHostingController<AnyView>?
    private var subscriptions: Set<AnyCancellable> = []
    private var sizeObservation: NSKeyValueObservation?
    /// Where the click that opened the window happened (screen coordinates).
    private var clickPoint: NSPoint?

    init(model: AppState) {
        self.model = model
        super.init()
        if let b = item.button {
            b.target = self
            b.action = #selector(toggle(_:))
            b.sendAction(on: [.leftMouseUp, .rightMouseUp])
            b.imagePosition = .imageLeading
        }
        item.button?.setAccessibilityLabel("SafeNet")
        updateTitle()
        model.objectWillChange
            .receive(on: DispatchQueue.main)
            .sink { [weak self] _ in DispatchQueue.main.async { self?.updateTitle() } }
            .store(in: &subscriptions)
    }

    // MARK: Title

    private func updateTitle() {
        guard let b = item.button else { return }
        let symbol = Format.stateSymbol(model.state)
        let text = Format.menuTitle(model.config.menubar, confirmed: model.lastIP)
        var plainOK = false
        if case .ok = model.state { plainOK = true }
        // The own glyph set, as a template image AppKit tints for the bar.
        let image = (text == nil || !plainOK)
            ? (Glyph.named(symbol)?.templateImage(size: 16) ?? NSImage(systemSymbolName: symbol, accessibilityDescription: nil))
            : nil
        image?.isTemplate = true
        if b.image != image || b.title != (text ?? "") {
            b.image = image
            b.title = text ?? ""
            b.imagePosition = text == nil ? .imageOnly : .imageLeading
        }
        b.setAccessibilityValue(text ?? "")
    }

    // MARK: Window

    var isShown: Bool { panel?.isVisible == true }

    /// A click on the item while the window is open first makes the window resign key (which
    /// closes it), then arrives here: it must not reopen it at once.
    private var lastClose = Date.distantPast

    @objc private func toggle(_ sender: Any?) {
        if isShown { close(); return }
        if Date().timeIntervalSince(lastClose) < 0.3 { return }
        show()
    }

    func show() {
        generation += 1
        clickPoint = NSEvent.mouseLocation
        let p = panel ?? makePanel()
        resize(to: host?.view.fittingSize ?? p.frame.size, panel: p)
        NSApp.activate(ignoringOtherApps: true)
        item.button?.highlight(true)
        guard !Motion.reduced else { p.alphaValue = 1; p.makeKeyAndOrderFront(nil); return }
        // Drops in: fades up while sliding the last few points under the menu bar.
        let final = p.frame
        p.alphaValue = 0
        p.setFrame(final.offsetBy(dx: 0, dy: 6), display: false)
        p.makeKeyAndOrderFront(nil)
        NSAnimationContext.runAnimationGroup { ctx in
            ctx.duration = 0.16
            ctx.timingFunction = CAMediaTimingFunction(name: .easeOut)
            p.animator().alphaValue = 1
            p.animator().setFrame(final, display: true)
        }
    }

    func close() {
        guard let p = panel, p.isVisible else { item.button?.highlight(false); return }
        lastClose = Date()
        generation += 1
        let gen = generation
        item.button?.highlight(false)
        guard !Motion.reduced else { p.orderOut(nil); return }
        NSAnimationContext.runAnimationGroup({ ctx in
            ctx.duration = 0.1
            p.animator().alphaValue = 0
        }, completionHandler: { [weak self] in
            // A show() during the fade-out wins.
            guard let self = self, self.generation == gen else { return }
            p.orderOut(nil); p.alphaValue = 1
        })
    }

    /// Bumped by every show / close, so a late fade-out never hides a newer show.
    private var generation = 0

    private func makePanel() -> MenuPanel {
        let root = MenuBarView(model: model)
            .environmentObject(model.theme)
            .preferredColorScheme(model.theme.forcedScheme)
        let h = NSHostingController(rootView: AnyView(root))
        h.sizingOptions = [.preferredContentSize]
        let p = MenuPanel(contentRect: NSRect(x: 0, y: 0, width: 300, height: 200),
                          styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: true)
        p.isFloatingPanel = true
        p.level = .popUpMenu
        p.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .transient]
        p.isOpaque = false
        p.backgroundColor = .clear
        p.hasShadow = true
        p.hidesOnDeactivate = false
        p.isReleasedWhenClosed = false
        p.contentViewController = h
        if let v = p.contentView {
            v.wantsLayer = true
            v.layer?.cornerRadius = 12
            v.layer?.cornerCurve = .continuous
            v.layer?.masksToBounds = true
        }
        p.onResignKey = { [weak self] in self?.close() }
        sizeObservation = h.observe(\.preferredContentSize, options: [.new]) { [weak self, weak p] h, _ in
            DispatchQueue.main.async {
                guard let self = self, let p = p, p.isVisible else { return }
                self.resize(to: h.preferredContentSize, panel: p)
            }
        }
        host = h
        panel = p
        return p
    }

    /// Size to the content, top under the menu bar (`placement`).
    private func resize(to size: NSSize, panel p: NSPanel) {
        guard size.width > 0, size.height > 0 else { return }
        let itemFrame = item.button?.window?.frame
        let screens = NSScreen.screens.map { (frame: $0.frame, visible: $0.visibleFrame) }
        guard let f = StatusMenu.placement(size: size, itemFrame: itemFrame, click: clickPoint ?? NSEvent.mouseLocation,
                                           screens: screens) else { return }
        if !f.equalTo(p.frame) { p.setFrame(f, display: true) }
        p.invalidateShadow()
    }

    /// Gap between the menu bar and the window.
    static let gap: CGFloat = 4

    /// Where the window goes (AppKit coordinates, y up). The screen is the one with the status
    /// item when the item is really on it; otherwise (hidden above the screen by a menu-bar
    /// manager, which then shows its own copy where the user clicked) the screen under the click.
    /// Horizontally centred under the item (or the click), kept inside the screen; top `gap` below
    /// the menu bar. nil = no screen.
    static func placement(size: CGSize, itemFrame: CGRect?, click: CGPoint,
                          screens: [(frame: CGRect, visible: CGRect)]) -> CGRect? {
        func screen(containing p: CGPoint) -> (frame: CGRect, visible: CGRect)? {
            screens.first { $0.frame.contains(p) }
        }
        var anchorX = click.x
        var s = screen(containing: click)
        if let item = itemFrame, item.width > 0, let si = screen(containing: CGPoint(x: item.midX, y: item.midY)) {
            anchorX = item.midX
            s = si
        }
        guard let scr = s ?? screens.first else { return nil }
        // Auto-hidden menu bar: the visible frame reaches the top; keep the usual bar height free.
        let barBottom = scr.visible.maxY < scr.frame.maxY ? scr.visible.maxY : scr.frame.maxY - 24
        let w = size.width, h = size.height.rounded(.up)
        let x = min(max(anchorX - w / 2, scr.visible.minX + 6), scr.visible.maxX - w - 6)
        return CGRect(x: x.rounded(), y: barBottom - gap - h, width: w, height: h)
    }
}

/// Borderless panel that can be key (buttons, keyboard) and closes when it stops being key.
final class MenuPanel: NSPanel {
    var onResignKey: (() -> Void)?
    override var canBecomeKey: Bool { true }
    override func resignKey() {
        super.resignKey()
        onResignKey?()
    }
    override func cancelOperation(_ sender: Any?) { onResignKey?() }   // Escape
}
