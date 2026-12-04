import Foundation
import dnssd

/// Observations for the Check tab. Each call makes one on-demand probe and holds no history.
public enum ExternalDiagnostics {
    public enum Result: Equatable, Sendable {
        case addresses([String])
        case timedOut
        case unknown
    }

    public static let resolverHost = "whoami.ds.akahelp.net"
    public static let ipv4Host = "api.ipify.org"
    fileprivate static let timeout = 6
    private static let maxOutput = 128

    public static func outwardResolver() async -> Result {
        await withCheckedContinuation { continuation in
            ResolverQuery(continuation).start()
        }
    }

    public static func directIPv4() async -> Result {
        await withCheckedContinuation { continuation in
            DispatchQueue.global(qos: .userInitiated).async {
                continuation.resume(returning: runIPv4Request())
            }
        }
    }

    /// Akamai encodes each TXT record as separate length-prefixed key and value strings.
    /// Only "ns" identifies the egress resolver. The optional "ecs" and "ip" are client data.
    static func resolverAddress(_ record: Data) -> String? {
        let bytes = Array(record)
        guard bytes.count >= 4, bytes.starts(with: [2, 110, 115]),
              bytes.count == 4 + Int(bytes[3]),
              let address = String(bytes: bytes.dropFirst(4), encoding: .ascii),
              isUsableAddress(address) else { return nil }
        return address
    }

    static func makeIPv4Process(output: Pipe = Pipe()) -> Process {
        let process = Process()
        process.executableURL = URL(fileURLWithPath: "/usr/bin/curl")
        // --disable must come first to skip curlrc. No proxy or PAC is consulted,
        // and no interface or address is forced. macOS still selects the route.
        process.arguments = [
            "--disable", "--proxy", "", "--noproxy", "*", "--ipv4", "--proto", "=https",
            "--silent", "--max-time", String(timeout), "--max-filesize", String(maxOutput),
            "--header", "Cache-Control: no-cache", "--write-out", "\n%{http_code}",
            "https://\(ipv4Host)/"
        ]
        process.environment = [:]
        process.standardInput = FileHandle.nullDevice
        process.standardError = FileHandle.nullDevice
        process.standardOutput = output
        return process
    }

    static func ipv4Result(_ output: Data, status: Int32) -> Result {
        if status == 28 { return .timedOut }  // CURLE_OPERATION_TIMEDOUT
        let successSuffix = Data("\n200".utf8)
        guard status == 0, output.count <= maxOutput,
              output.suffix(successSuffix.count) == successSuffix,
              let body = String(data: output.dropLast(successSuffix.count), encoding: .ascii) else {
            return .unknown
        }
        let address = body.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !address.contains(":"), isUsableAddress(address) else { return .unknown }
        return .addresses([address])
    }

    private static func isUsableAddress(_ address: String) -> Bool {
        guard !address.utf8.contains(0), isPublicAddress(address),
              let bytes = IPMatcher.parse(address), let first = bytes.first else { return false }
        return bytes.count == 4 ? first < 224 : first != 0xff
    }

    private static func runIPv4Request() -> Result {
        let pipe = Pipe()
        let process = makeIPv4Process(output: pipe)
        do { try process.run() } catch { return .unknown }
        let reader = pipe.fileHandleForReading
        var output = Data()
        var readFailed = false
        do {
            // Older curl versions only enforce --max-filesize when Content-Length is known.
            while output.count <= maxOutput,
                  let chunk = try reader.read(upToCount: maxOutput + 1 - output.count), !chunk.isEmpty {
                output.append(chunk)
            }
        } catch {
            readFailed = true
        }
        try? reader.close()
        process.waitUntilExit()
        guard !readFailed, process.terminationReason == .exit else { return .unknown }
        return ipv4Result(output, status: process.terminationStatus)
    }
}

private final class ResolverQuery {
    private let queue = DispatchQueue(label: "SafeNet.externalResolver")
    private var continuation: CheckedContinuation<ExternalDiagnostics.Result, Never>?
    private var service: DNSServiceRef?
    private var addresses = Set<String>()

    init(_ continuation: CheckedContinuation<ExternalDiagnostics.Result, Never>) {
        self.continuation = continuation
    }

    func start() {
        queue.async {
            let deadline = DispatchTime.now() + .seconds(ExternalDiagnostics.timeout)
            // Interface index 0 lets the system resolver select the scope for this name.
            let error = DNSServiceQueryRecord(
                &self.service, DNSServiceFlags(kDNSServiceFlagsTimeout), 0,
                ExternalDiagnostics.resolverHost + ".", UInt16(kDNSServiceType_TXT), UInt16(kDNSServiceClass_IN),
                { _, flags, _, error, _, type, _, length, data, _, context in
                    guard let context else { return }
                    let query = Unmanaged<ResolverQuery>.fromOpaque(context).takeUnretainedValue()
                    query.receive(flags: flags, error: error, type: type, length: length, data: data)
                },
                Unmanaged.passUnretained(self).toOpaque()
            )
            guard error == kDNSServiceErr_NoError, let service = self.service,
                  DNSServiceSetDispatchQueue(service, self.queue) == kDNSServiceErr_NoError else {
                self.finish(.unknown)
                return
            }
            // Retain the callback context through completion or the deadline.
            self.queue.asyncAfter(deadline: deadline) { self.finish(.timedOut) }
        }
    }

    private func receive(flags: DNSServiceFlags, error: DNSServiceErrorType,
                         type: UInt16, length: UInt16, data: UnsafeRawPointer?) {
        guard error == kDNSServiceErr_NoError else {
            finish(error == kDNSServiceErr_Timeout ? .timedOut : .unknown)
            return
        }
        if flags & DNSServiceFlags(kDNSServiceFlagsAdd) != 0, type == kDNSServiceType_TXT,
           let data, let address = ExternalDiagnostics.resolverAddress(Data(bytes: data, count: Int(length))) {
            addresses.insert(address)
        }
        if flags & DNSServiceFlags(kDNSServiceFlagsMoreComing) == 0 {
            finish(addresses.isEmpty ? .unknown : .addresses(addresses.sorted()))
        }
    }

    private func finish(_ result: ExternalDiagnostics.Result) {
        guard let continuation else { return }
        self.continuation = nil
        if let service { DNSServiceRefDeallocate(service) }
        service = nil
        addresses.removeAll()
        continuation.resume(returning: result)
    }
}
