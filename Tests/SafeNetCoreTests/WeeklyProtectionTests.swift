import Foundation
import SafeNetCore

func registerWeeklyProtectionTests() {
    test("weekly report matches events by app and keeps the original freeze") {
        let start = Date(timeIntervalSince1970: 1_800_000)
        let events = [
            Event(date: start, kind: .frozen, app: "a", detail: "networkChanged"),
            Event(date: start.addingTimeInterval(2), kind: .frozen, app: "b", detail: "ipNotAllowed"),
            Event(date: start.addingTimeInterval(4), kind: .frozen, app: "a", detail: "networkChanged"),
            Event(date: start.addingTimeInterval(9), kind: .closed, app: "b", detail: "timeout"),
            Event(date: start.addingTimeInterval(12), kind: .resumed, app: "a", detail: "checkPassed")
        ]
        let week = WeeklyProtection(events: events, now: start.addingTimeInterval(20))
        expectEqual(week.freezes, 2)
        expectEqual(week.closed, 1)
        expectEqual(week.resumed, 1)
        expectEqual(week.averageDuration, 9.5)
        expectEqual(week.reasons["networkChanged"], 1)
    }

    test("weekly report excludes expired freezes and discards pairs interrupted by pause") {
        let now = Date(timeIntervalSince1970: 1_800_000)
        let events = [
            Event(date: now.addingTimeInterval(-8 * 86400), kind: .frozen, app: "old", detail: "offline"),
            Event(date: now.addingTimeInterval(-5), kind: .frozen, app: "b", detail: "offline"),
            Event(date: now.addingTimeInterval(-4), kind: .paused, detail: "pause"),
            Event(date: now.addingTimeInterval(-2), kind: .resumed, app: "b", detail: "checkPassed")
        ]
        let week = WeeklyProtection(events: events, now: now)
        expectEqual(week.freezes, 1)
        expectEqual(week.averageDuration, nil)
    }
}
