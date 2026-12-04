import SwiftUI
import SafeNetCore

/// "Журнал": statistics counters and the event history (newest first) with filters and clearing.
struct JournalTab: View {
    @ObservedObject var model: AppState
    @EnvironmentObject var theme: Theme
    @State private var filter: Set<EventKind>?
    @State private var events: [Event] = []
    @State private var stats = Stats()
    @State private var week = WeeklyProtection()
    @State private var confirmClear = false
    /// Stamp of the files last loaded; status changes reload only when it differs.
    @State private var loadedStamp: String?

    static let limit = 300

    var body: some View {
        let p = theme.palette
        VStack(alignment: .leading, spacing: theme.spacing + 2) {
            HStack(alignment: .top) {
                SectionHeader(title: "Статистика и журнал", subtitle: "Счётчики накапливаются с начала работы или с последней очистки.")
                Spacer()
                Button("Очистить…") { confirmClear = true }
                    .buttonStyle(SNButtonStyle(kind: .danger, theme: theme)).fixedSize()
                    .disabled(model.eventLog == nil)
                    .confirmationDialog("Очистить журнал и статистику?", isPresented: $confirmClear) {
                        Button("Очистить", role: .destructive) { model.eventLog?.clear(); reload(force: true) }
                        Button("Отмена", role: .cancel) {}
                    } message: { Text("Это действие нельзя отменить.") }
            }
            HStack(spacing: theme.spacing - 2) {
                counter("\(stats.resumedInTime)", "VPN вернулся вовремя", "checkmark.circle", p.ok)
                counter("\(stats.freezes)", "Заморозок", "snowflake", p.frozen)
                counter("\(stats.closed)", "Закрытий", "xmark.circle", p.danger)
            }
            Card {
                CardTitle("Последние 7 дней")
                Note("Заморозок: \(week.freezes) · Возобновлений: \(week.resumed) · Закрытий: \(week.closed)")
                if let seconds = week.averageDuration {
                    Note("Средняя длительность завершённой заморозки: \(Format.countdown(seconds))")
                }
                ForEach(week.reasons.keys.sorted { a, b in
                    week.reasons[a] == week.reasons[b] ? a < b : week.reasons[a, default: 0] > week.reasons[b, default: 0]
                }, id: \.self) { reason in
                    if let value = EventText.reason(reason) {
                        Note("\(Format.reason(value)) · \(week.reasons[reason, default: 0])")
                    }
                }
                Note("По сохранённым событиям. Очистка и ротация журнала уменьшают доступную историю.")
            }
            HStack(spacing: theme.smallGap) {
                Chip(title: "Все", selected: filter == nil) { filter = nil; reload(force: true) }
                ForEach(EventText.filters, id: \.title) { f in
                    Chip(title: f.title, selected: filter == f.kinds) { filter = f.kinds; reload(force: true) }
                }
            }
            Card {
                if events.isEmpty { Note(filter == nil ? "Событий пока нет" : "Нет событий этого типа") }
                ForEach(Array(events.enumerated()), id: \.element.id) { i, e in
                    if i > 0 { Rectangle().fill(p.hairline.swiftUIColor).frame(height: Metrics.hairlineWidth) }
                    HStack(alignment: .firstTextBaseline, spacing: theme.spacing - 4) {
                        Icon(EventText.symbol(e.kind)).foregroundColor(color(e.kind).swiftUIColor)
                            .frame(width: 16).accessibilityHidden(true)
                        Text(EventText.describe(e)).font(theme.font(12)).foregroundColor(p.text.swiftUIColor)
                            .fixedSize(horizontal: false, vertical: true)
                        Spacer(minLength: theme.smallGap)
                        Text(Format.dateTime(e.date))
                            .font(theme.font(10).monospacedDigit()).foregroundColor(p.muted.swiftUIColor).lineLimit(1)
                    }
                    .accessibilityElement(children: .combine)
                }
                if events.count >= JournalTab.limit { Note("Показаны последние \(JournalTab.limit) событий") }
            }
        }
        .onAppear { reload(force: true) }
        // New events arrive with status changes: reload then, but only when the files changed,
        // and read them off the main thread.
        .onReceive(model.$status) { _ in reload(force: false) }
    }

    private func reload(force: Bool) {
        guard let log = model.eventLog else { return }
        let stamp = log.changeStamp()
        if !force && stamp == loadedStamp { return }
        loadedStamp = stamp
        let kinds = filter
        DispatchQueue.global(qos: .userInitiated).async {
            let e = log.recent(limit: JournalTab.limit, kinds: kinds)
            let s = log.stats()
            let w = log.weeklyProtection()
            DispatchQueue.main.async {
                guard kinds == filter else { return }       // a newer filter is loading
                events = e; stats = s; week = w
            }
        }
    }

    private func color(_ k: EventKind) -> RGB {
        let p = theme.palette
        switch k {
        case .frozen: return p.frozen
        case .closed, .leak: return p.danger
        case .resumed: return p.ok
        default: return p.muted
        }
    }

    private func counter(_ value: String, _ title: String, _ symbol: String, _ c: RGB) -> some View {
        Card {
            HStack(spacing: theme.smallGap) {
                Icon(symbol, size: 16).foregroundColor(c.swiftUIColor)
                Text(value).font(theme.display(26)).foregroundColor(theme.palette.text.swiftUIColor)
                    .numericTransition().motion(Motion.spring, value: value)
            }
            Text(title).font(theme.font(11)).foregroundColor(theme.palette.muted.swiftUIColor).lineLimit(2)
        }
        .accessibilityElement(children: .combine)
    }
}
