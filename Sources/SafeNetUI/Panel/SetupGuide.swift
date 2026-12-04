import SwiftUI
import SafeNetCore

struct SetupGuide: View {
    @ObservedObject var model: AppState
    @Binding var tab: PanelTab
    @Binding var complete: Bool
    @EnvironmentObject var theme: Theme
    @State private var offer: IPAnswer?
    @State private var confirming = false
    @State private var testing = false
    @State private var result: Bool?

    private var hasRule: Bool {
        !model.config.allow.ips.isEmpty || !model.config.allow.countries.isEmpty ||
            AppCatalog.appIDs(in: model.config).contains { id in
                let list = effectiveAllow(for: id, in: model.config)
                return !list.ips.isEmpty || !list.countries.isEmpty
            }
    }

    var body: some View {
        Card {
            CardTitle("Первая настройка")
            if !hasRule || model.needsAllowSetup {
                Note("Включите VPN и добавьте разрешённый адрес или страну. Сначала убедитесь, что показанный адрес принадлежит VPN.")
                if let ip = model.lastIP {
                    Button("Разрешить \(ip.ip)…") { offer = ip; confirming = true }
                        .buttonStyle(SNButtonStyle(kind: .primary, theme: theme))
                }
                HStack {
                    Button("Проверить адрес") { model.checkNow() }
                        .buttonStyle(SNButtonStyle(kind: .secondary, theme: theme))
                    Button("Открыть правила") { tab = .allowed }
                        .buttonStyle(SNButtonStyle(kind: .secondary, theme: theme))
                }
            } else if !model.hasProtectedApps {
                Note("Правило настроено. Выберите приложения, которые SafeNet будет приостанавливать.")
                Button("Выбрать приложения") { tab = .apps }
                    .buttonStyle(SNButtonStyle(kind: .primary, theme: theme))
            } else {
                Note("Проверьте остановку и возобновление на отдельном тестовом процессе. Рабочие программы в этом тесте не участвуют.")
                if let result {
                    Note(result ? "Тестовый процесс остановился и продолжил работу."
                                : "Тест не подтвердил остановку и возобновление процесса.",
                         symbol: result ? "checkmark.circle" : "exclamationmark.triangle")
                }
                HStack {
                    Button(testing ? "Проверяю…" : "Проверить заморозку") {
                        testing = true
                        DispatchQueue.global(qos: .userInitiated).async {
                            let passed = FreezeDemo.run()
                            DispatchQueue.main.async { result = passed; testing = false }
                        }
                    }
                    .buttonStyle(SNButtonStyle(kind: .primary, theme: theme))
                    .disabled(testing)
                    if result == true {
                        Button("Готово") { complete = true }
                            .buttonStyle(SNButtonStyle(kind: .secondary, theme: theme))
                    }
                }
            }
            Button("Скрыть мастер") { complete = true }
                .buttonStyle(SNButtonStyle(kind: .secondary, theme: theme))
        }
        .confirmationDialog("Добавить разрешение для VPN?", isPresented: $confirming, presenting: offer) { candidate in
            Button("Разрешить этот IP") { model.confirmSetupAddress(candidate, country: false) }
            if !candidate.country.isEmpty {
                Button("Разрешить \(Format.countryName(candidate.country))") {
                    model.confirmSetupAddress(candidate, country: true)
                }
            }
            Button("Отмена", role: .cancel) {}
        } message: { candidate in
            Text("Текущий внешний адрес \(candidate.ip)")
        }
    }
}

/// A short-lived controller owns and cleans up its own child, including if the GUI exits during
/// the demo. This exercises the OS stop/continue mechanism with no application rules or network.
enum FreezeDemo {
    static func run() -> Bool {
        let p = Process()
        p.executableURL = URL(fileURLWithPath: "/bin/sh")
        p.arguments = ["-c", """
        /bin/sleep 5 &
        child=$!
        cleanup() {
            if [ "$(/bin/ps -o ppid= -p "$child" | /usr/bin/tr -d ' ')" = "$$" ]; then
                kill -CONT "$child" 2>/dev/null || :
                kill -TERM "$child" 2>/dev/null || :
            fi
            wait "$child" 2>/dev/null || :
        }
        trap cleanup EXIT
        trap 'exit 1' HUP TERM INT
        kill -STOP "$child" || exit 1
        stopped() { /bin/ps -o state= -p "$child"; }
        n=0
        while [ "$n" -lt 20 ]; do
            case "$(stopped)" in *T*) break ;; esac
            n=$((n + 1))
            /bin/sleep 0.05
        done
        [ "$n" -lt 20 ] && kill -CONT "$child" || exit 1
        n=0
        while [ "$n" -lt 20 ]; do
            case "$(stopped)" in *T*|'') ;; *) exit 0 ;; esac
            n=$((n + 1))
            /bin/sleep 0.05
        done
        exit 1
        """]
        p.standardOutput = FileHandle.nullDevice
        p.standardError = FileHandle.nullDevice
        do {
            try p.run()
            p.waitUntilExit()
            return p.terminationStatus == 0
        } catch { return false }
    }
}
