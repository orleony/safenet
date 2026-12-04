import SwiftUI
import AppKit

struct BrowserSettings: View {
    @EnvironmentObject var theme: Theme
    @State private var client: BrowserBridge.Client = .chrome
    @State private var message: String?

    private var resources: URL? { Bundle.main.resourceURL }
    private var executable: URL? { resources?.appendingPathComponent("safenet-browser-host") }

    var body: some View {
        Card {
            CardTitle("Защита вкладок")
            Note("Загрузите расширение SafeNet из папки ниже через страницу расширений браузера. Затем подключите этот браузер и включите защиту сайтов в расширении.")
            HStack {
                Button("Показать папку расширения") {
                    guard let folder = resources?.appendingPathComponent("BrowserExtension") else { return }
                    NSWorkspace.shared.activateFileViewerSelecting([folder])
                }
                .buttonStyle(SNButtonStyle(kind: .secondary, theme: theme))
                .disabled(executable.map { !FileManager.default.isExecutableFile(atPath: $0.path) } ?? true)
                Picker("Браузер", selection: $client) {
                    ForEach(BrowserBridge.Client.allCases, id: \.self) { Text($0.rawValue).tag($0) }
                }
                .labelsHidden()
                .frame(maxWidth: 130)
                Button("Подключить") { connect() }
                    .buttonStyle(SNButtonStyle(kind: .primary, theme: theme))
                    .disabled(executable.map { !FileManager.default.isExecutableFile(atPath: $0.path) } ?? true)
            }
            if let message { Note(message) }
        }
    }

    private func connect() {
        guard let executable else { return }
        do {
            try BrowserBridge.install(for: client, executable: executable)
            message = "\(client.rawValue) подключён к этой копии SafeNet. Если расширение уже открыто, перезагрузите его."
        } catch {
            message = "Не удалось подключить браузер. Проверьте права на папку настроек браузера."
        }
    }
}
