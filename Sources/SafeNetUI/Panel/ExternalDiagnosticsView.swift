import SwiftUI
import SafeNetCore

struct ExternalDiagnosticsView: View {
    var body: some View {
        Card {
            CardTitle("Внешняя диагностика")
            ExternalDiagnosticRow(
                title: "Узнать внешний DNS-резолвер",
                disclosure: "Системный DNS запросит \(ExternalDiagnostics.resolverHost). Akamai сообщает адрес резолвера, который обратился к нему. Ответ может быть из кэша DNS.",
                probe: ExternalDiagnostics.outwardResolver
            )
            ExternalDiagnosticRow(
                title: "Узнать IPv4 без прокси",
                disclosure: "HTTPS-запрос к \(ExternalDiagnostics.ipv4Host) идёт без HTTP(S), SOCKS и PAC-прокси. Маршрут выбирает macOS с учётом VPN/TUN. Сервис может увидеть ваш публичный IPv4.",
                probe: ExternalDiagnostics.directIPv4
            )
        }
    }
}

private struct ExternalDiagnosticRow: View {
    @EnvironmentObject private var theme: Theme
    @State private var running = false
    @State private var result: ExternalDiagnostics.Result?

    let title: String
    let disclosure: String
    let probe: () async -> ExternalDiagnostics.Result

    var body: some View {
        VStack(alignment: .leading, spacing: theme.smallGap) {
            Note(disclosure)
            Button(title, action: run)
                .buttonStyle(SNButtonStyle(kind: .secondary, theme: theme))
                .disabled(running)
            if running {
                ProgressView().controlSize(.small).accessibilityLabel("Идёт проверка")
            } else if let result {
                Text(summary(result))
                    .font(theme.font(12))
                    .foregroundColor(theme.palette.text.swiftUIColor)
                    .fixedSize(horizontal: false, vertical: true)
                    .textSelection(.enabled)
            }
        }
    }

    private func run() {
        guard !running else { return }
        running = true
        result = nil
        Task { @MainActor in
            result = await probe()
            running = false
        }
    }

    private func summary(_ result: ExternalDiagnostics.Result) -> String {
        switch result {
        case .addresses(let addresses): return addresses.joined(separator: ", ")
        case .timedOut: return "Не проверено. Время ожидания истекло."
        case .unknown: return "Не проверено. Подходящий ответ не получен."
        }
    }
}
