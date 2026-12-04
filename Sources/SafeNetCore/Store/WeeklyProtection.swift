import Foundation

/// A seven-day view of retained local events. Durations use complete per-app pairs only.
public struct WeeklyProtection: Equatable {
    public private(set) var freezes = 0
    public private(set) var resumed = 0
    public private(set) var closed = 0
    public private(set) var reasons: [String: Int] = [:]
    public private(set) var averageDuration: TimeInterval?

    public init(events: [Event] = [], now: Date = Date()) {
        let start = now.addingTimeInterval(-7 * 86400)
        var pending: [String: Date] = [:]
        var total: TimeInterval = 0
        var paired = 0
        for event in events where event.date >= start && event.date <= now {
            if event.kind == .paused, event.app == nil {
                if event.detail == "pause" { pending.removeAll() }
                continue
            }
            guard let app = event.app else { continue }
            switch event.kind {
            case .frozen:
                guard pending[app] == nil else { continue }
                freezes += 1
                reasons[event.detail, default: 0] += 1
                pending[app] = event.date
            case .resumed, .closed:
                if event.kind == .resumed { resumed += 1 } else { closed += 1 }
                guard let since = pending.removeValue(forKey: app), event.date >= since else { continue }
                total += event.date.timeIntervalSince(since)
                paired += 1
            case .paused:
                pending.removeValue(forKey: app)
            default:
                break
            }
        }
        averageDuration = paired > 0 ? total / Double(paired) : nil
    }
}
