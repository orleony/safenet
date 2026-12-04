import Foundation
@testable import SafeNetUI
import SafeNetCore

func registerBrowserBridgeTests() {
    test("native messaging accepts only bounded little-endian lengths") {
        expectEqual(BrowserBridge.requestLength(Data([1, 0, 0, 0])), 1)
        expectEqual(BrowserBridge.requestLength(Data([0, 2, 0, 0])), 512)
        expectEqual(BrowserBridge.requestLength(Data([1, 2, 0, 0])), nil)
        expectEqual(BrowserBridge.requestLength(Data([0, 0, 0, 0])), nil)
        expectEqual(BrowserBridge.requestLength(Data([1])), nil)
    }

    test("native messaging socket command is a read-only request with no arguments") {
        let command = try decodeRequest(encodeMessage(IPCRequest(.browserStatus)))
        expectEqual(command, .browserStatus)
        do {
            _ = try decodeRequest(encodeMessage(IPCRequest(cmd: "browser-status", arg: "NL")))
            expect(false, "browser status must reject arguments")
        } catch { }
    }

    test("browser-only protection discards the old verdict on network change") {
        let dir = FileManager.default.temporaryDirectory.appendingPathComponent("browser-\(UUID().uuidString)")
        defer { try? FileManager.default.removeItem(at: dir) }
        let store = ConfigStore(url: dir.appendingPathComponent("config.yaml"))
        var config = Config.default
        config.allow = AllowList(countries: ["NL"])
        config.routeCheck = false
        try store.save(config)
        let clock = FakeClock(start: Date())
        let snapshot = NetSnapshot(online: true, hasTunnel: false, gatewayIP: nil, gatewayMAC: nil, proxy: nil)
        var pending: (([IPAnswer]) -> Void)?
        let engine = Engine(deps: EngineDeps(
            clock: clock, freezer: Freezer(table: SystemProcessTable(), signaler: KillSignaler(),
                                          journal: dir.appendingPathComponent("frozen.json")),
            log: EventLog(url: dir.appendingPathComponent("events.jsonl")), store: store,
            fetchAnswers: { _, _, done in pending = done }, probeRoutes: { _, done in done([]) },
            resolvers: { nil }, snapshotNow: { snapshot }, queue: nil
        ))
        engine.start(watchConfig: false)
        expectEqual(engine.browserProtectionStatus()["state"], "blocked")
        let allowed = IPAnswer(ip: "203.0.113.42", country: "NL")
        pending?([allowed, allowed])
        expectEqual(engine.browserProtectionStatus()["state"], "allowed")
        engine.networkChanged(snapshot)
        expectEqual(engine.browserProtectionStatus()["state"], "blocked")
        pending?([allowed, allowed])
        expectEqual(engine.browserProtectionStatus()["country"], "NL")
    }

    test("first run can stop and resume a disposable process") {
        expect(FreezeDemo.run())
    }
}
