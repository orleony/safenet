import Foundation
import SafeNetCore

func registerTimeZoneEvidenceTests() {
    test("time zone evidence covers every returned offset in the exit country") {
        let table = "# sample\nUS\t+404251-0740023\tAmerica/New_York\nUS\t+340308-1181434\tAmerica/Los_Angeles\nNL\t+5222+00454\tEurope/Amsterdam\n"
        let january = Date(timeIntervalSince1970: 1_767_225_600)
        let zones = TimeZoneEvidence(table: table)
        expectEqual(zones.offsetMinutes(for: "US", at: january), [-480, -300])
        expectEqual(zones.offsetMinutes(for: "nl", at: january), [60])
        expectEqual(zones.offsetMinutes(for: "ZZ", at: january), [])
    }
}
