import Foundation
@testable import SafeNetCore

func registerExternalDiagnosticsTests() {
    test("ExternalDiagnostics reads only Akamai's resolver field") {
        expectEqual(ExternalDiagnostics.resolverAddress(txt("ns", "198.51.100.8")), "198.51.100.8")
        expectEqual(ExternalDiagnostics.resolverAddress(txt("ns", "2001:db8::8")), "2001:db8::8")
        expectEqual(ExternalDiagnostics.resolverAddress(txt("ecs", "198.51.100.0/24/0")), nil)
        expectEqual(ExternalDiagnostics.resolverAddress(txt("ip", "198.51.100.19")), nil)
    }

    test("ExternalDiagnostics rejects incomplete TXT and invalid resolver addresses") {
        for record in [Data(), Data([2, 110]), txt("ns"), txt("ns", "999.1.1.1"),
                       txt("ns", "::"), txt("ns", "0.0.0.0"), txt("ns", "198.51.100.8\0garbage"),
                       txt("ns", "198.51.100.8", "extra")] {
            expectEqual(ExternalDiagnostics.resolverAddress(record), nil)
        }
    }

    test("ExternalDiagnostics reports only a successful IPv4 response") {
        expectEqual(ExternalDiagnostics.ipv4Result(data(" 198.51.100.8\r\n\n200"), status: 0),
                    .addresses(["198.51.100.8"]))
        for output in ["198.51.100.8\n302", "198.51.100.8\n500", "198.51.100.8",
                       "2001:db8::8\n200", "0.0.0.0\n200", "198.51.100.8\0garbage\n200",
                       "198.51.100.8\n203.0.113.1\n200", "<html>198.51.100.8</html>\n200"] {
            expectEqual(ExternalDiagnostics.ipv4Result(data(output), status: 0), .unknown)
        }
    }

    test("ExternalDiagnostics discards partial and oversized direct results") {
        let response = data("198.51.100.8\n200")
        expectEqual(ExternalDiagnostics.ipv4Result(response, status: 28), .timedOut)
        expectEqual(ExternalDiagnostics.ipv4Result(response, status: 60), .unknown)
        expectEqual(ExternalDiagnostics.ipv4Result(response, status: 63), .unknown)
        let oversized = String(repeating: " ", count: 128) + "198.51.100.8\n200"
        expectEqual(ExternalDiagnostics.ipv4Result(data(oversized), status: 0), .unknown)
    }

    test("ExternalDiagnostics builds a direct IPv4 HTTPS request with an empty environment") {
        let process = ExternalDiagnostics.makeIPv4Process()
        expectEqual(process.executableURL?.path, "/usr/bin/curl")
        expectEqual(process.environment, [:])
        let args = process.arguments ?? []
        expectEqual(args.first, "--disable")
        expectEqual(args.last, "https://api.ipify.org/")
        expect(args.contains("--ipv4"))
        expect(args.contains("--max-time"))
        expect(args.windows(of: ["--noproxy", "*"]))
        expect(args.windows(of: ["--proxy", ""]))
        for flag in ["--interface", "--resolve", "--connect-to", "--location", "--insecure"] {
            expect(!args.contains(flag), flag)
        }
    }
}

private func txt(_ fields: String...) -> Data {
    Data(fields.flatMap { [UInt8($0.utf8.count)] + Array($0.utf8) })
}

private func data(_ text: String) -> Data { Data(text.utf8) }

private extension Array where Element == String {
    func windows(of pair: [String]) -> Bool {
        zip(self, dropFirst()).contains { [$0.0, $0.1] == pair }
    }
}
