import SwiftUI
import SafeNetCore

struct SystemTimeZoneSettings: View {
    @ObservedObject var model: AppState
    @EnvironmentObject var theme: Theme
    @State private var zone = TimeZone.current.identifier
    @State private var confirm = false
    @State private var changing = false
    @State private var message: String?

    private static let zones = TimeZone.knownTimeZoneIdentifiers.sorted()

    var body: some View {
        let system = TimeZone.autoupdatingCurrent
        let now = Date()
        let country = model.lastIP?.country.isEmpty == false ? model.lastIP?.country : model.status.sharedCountry
        let offsets = country.map { TimeZoneEvidence.installed.offsetMinutes(for: $0, at: now) } ?? []
        Card {
            CardTitle("Системный часовой пояс")
            Note("macOS: \(system.identifier)")
            if let country, !offsets.isEmpty {
                let matches = offsets.contains(system.secondsFromGMT(for: now) / 60)
                Note(matches ? "Время macOS совпадает с одним из поясов страны \(Format.countryName(country))."
                             : "Время macOS отличается от поясов страны \(Format.countryName(country)).",
                     symbol: matches ? "checkmark.circle" : "clock")
            }
            HStack {
                Picker("Новый системный пояс", selection: $zone) {
                    if !Self.zones.contains(zone) { Text(zone).tag(zone) }
                    ForEach(Self.zones, id: \.self) { Text($0).tag($0) }
                }
                .labelsHidden()
                .frame(maxWidth: 250)
                Button("Сменить в macOS") { confirm = true }
                    .buttonStyle(SNButtonStyle(kind: .secondary, theme: theme))
                    .disabled(changing || !model.canDeepCheck || model.testMode != nil || zone == system.identifier)
            }
            if let message { Note(message) }
        }
        .confirmationDialog("Сменить системный часовой пояс?", isPresented: $confirm) {
            Button("Установить \(zone)") { apply() }
            Button("Отмена", role: .cancel) {}
        } message: {
            Text("Изменение применяется ко всему Mac. macOS может запросить пароль администратора.")
        }
    }

    private func apply() {
        let selected = zone
        guard Self.zones.contains(selected) else { return }
        changing = true
        message = nil
        DispatchQueue.global(qos: .userInitiated).async {
            let failure = VPNInstaller.runAsAdmin("/usr/sbin/systemsetup -settimezone " + VPNInstaller.q(selected),
                                                  prompt: "SafeNet меняет системный часовой пояс")
            DispatchQueue.main.async {
                changing = false
                if let failure {
                    message = "Часовой пояс не изменён. \(failure)"
                } else {
                    NSTimeZone.resetSystemTimeZone()
                    message = TimeZone.autoupdatingCurrent.identifier == selected
                        ? "Системный пояс изменён."
                        : "macOS может переопределять пояс автоматически. Проверьте раздел «Дата и время»."
                }
            }
        }
    }
}
