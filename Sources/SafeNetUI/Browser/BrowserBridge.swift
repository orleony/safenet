import Foundation
import SafeNetCore

public enum BrowserBridge {
    static let name = "local.safenet.browser"
    static let origin = "chrome-extension://cmgooibagepnodhololmoiihmhnfjkme/"

    enum Client: String, CaseIterable {
        case chrome = "Chrome", edge = "Edge", brave = "Brave"

        var supportPath: String {
            switch self {
            case .chrome: return "Google/Chrome"
            case .edge: return "Microsoft Edge"
            case .brave: return "BraveSoftware/Brave-Browser"
            }
        }
    }

    private struct Manifest: Encodable {
        let name: String
        let description: String
        let path: String
        let type = "stdio"
        let allowed_origins: [String]
    }

    static func install(for client: Client, executable: URL) throws {
        guard FileManager.default.isExecutableFile(atPath: executable.path) else {
            throw CocoaError(.fileNoSuchFile)
        }
        let dir = FileManager.default.homeDirectoryForCurrentUser
            .appendingPathComponent("Library/Application Support")
            .appendingPathComponent(client.supportPath)
            .appendingPathComponent("NativeMessagingHosts")
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        let manifest = Manifest(name: name, description: "SafeNet browser protection status",
                                path: executable.path, allowed_origins: [origin])
        try JSONEncoder().encode(manifest).write(to: dir.appendingPathComponent(name + ".json"), options: .atomic)
    }

    private struct Request: Decodable { let command: String }
    struct Status: Codable, Equatable {
        let state: String
        let country: String?
        let zoneOffsets: [Int]?
    }

    private static func read(_ count: Int, from handle: FileHandle) throws -> Data? {
        var data = Data()
        while data.count < count {
            guard let next = try handle.read(upToCount: count - data.count), !next.isEmpty else { return nil }
            data.append(next)
        }
        return data
    }

    static func requestLength(_ header: Data) -> Int? {
        let bytes = Array(header)
        guard bytes.count == 4 else { return nil }
        let count = Int(bytes[0]) | Int(bytes[1]) << 8 | Int(bytes[2]) << 16 | Int(bytes[3]) << 24
        return (1...512).contains(count) ? count : nil
    }

    /// The browser can read only the protection state and country. Incoming messages cannot
    /// contain an IPC command, select a socket, or modify any setting.
    public static func run(arguments: [String]) -> Int32 {
        guard arguments.first == origin else { return 2 }
        let socket = AppPaths.from(environment: ProcessInfo.processInfo.environment).socketPath
        let input = FileHandle.standardInput
        let output = FileHandle.standardOutput
        do {
            while let header = try read(4, from: input) {
                guard let count = requestLength(header), let body = try read(count, from: input),
                      (try? JSONDecoder().decode(Request.self, from: body))?.command == "status" else { return 2 }
                var status = Status(state: "unavailable", country: nil, zoneOffsets: nil)
                if case .success(let response) = IPCClient.send(.browserStatus, path: socket, timeout: 1),
                   response.ok, let state = response.data?["state"] {
                    let country = response.data?["country"]
                    let offsets = country.map { TimeZoneEvidence.installed.offsetMinutes(for: $0, at: Date()) }
                    status = Status(state: state, country: country, zoneOffsets: offsets)
                }
                let data = try JSONEncoder().encode(status)
                var size = UInt32(data.count).littleEndian
                try output.write(contentsOf: withUnsafeBytes(of: &size) { Data($0) } + data)
            }
            return 0
        } catch {
            return 1
        }
    }
}
