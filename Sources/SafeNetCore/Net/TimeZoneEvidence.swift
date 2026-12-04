import Foundation

/// Country membership from the installed IANA table. Offset comparison covers all of a country's
/// known zones at the observation time, including daylight saving.
public struct TimeZoneEvidence {
    private let zones: [String: Set<String>]

    public static let installed: TimeZoneEvidence = {
        let url = URL(fileURLWithPath: "/usr/share/zoneinfo/zone.tab")
        return TimeZoneEvidence(table: (try? String(contentsOf: url, encoding: .utf8)) ?? "")
    }()

    public init(table: String) {
        var index: [String: Set<String>] = [:]
        for line in table.split(whereSeparator: \.isNewline) where !line.hasPrefix("#") {
            let fields = line.split(separator: "\t")
            guard fields.count >= 3, TimeZone(identifier: String(fields[2])) != nil else { continue }
            for country in fields[0].split(separator: ",") {
                index[String(country), default: []].insert(String(fields[2]))
            }
        }
        zones = index
    }

    public func offsetMinutes(for country: String, at date: Date) -> [Int] {
        let offsets = (zones[country.uppercased()] ?? []).compactMap {
            TimeZone(identifier: $0).map { $0.secondsFromGMT(for: date) / 60 }
        }
        return Set(offsets).sorted()
    }
}
