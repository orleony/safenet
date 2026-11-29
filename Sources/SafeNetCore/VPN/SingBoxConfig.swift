import Foundation

/// What goes through the tunnel.
public enum VPNMode: String, Codable, Equatable, CaseIterable {
    /// Everything (local networks excepted). If the server is unreachable nothing gets out.
    case all
    /// Only the protected apps; the rest of the Mac goes directly.
    case apps
}

/// One routing rule: where matching traffic goes. A value is a domain ("youtube.com" also covers
/// its subdomains), "keyword:ads" (any domain containing it) or an IP / CIDR ("77.88.0.0/18").
public struct VPNRule: Codable, Equatable, Identifiable {
    public enum Action: String, Codable, CaseIterable { case proxy, direct, block }
    public var id: String
    public var action: Action
    public var values: [String]
    /// Shown instead of the values (presets).
    public var title: String?
    public init(id: String = UUID().uuidString, action: Action, values: [String], title: String? = nil) {
        self.id = id; self.action = action; self.values = values; self.title = title
    }

    /// Values sorted into sing-box matcher fields; invalid ones in `bad`.
    public func matchers() -> (suffix: [String], keyword: [String], cidr: [String], bad: [String]) {
        var s: [String] = [], k: [String] = [], c: [String] = [], bad: [String] = []
        for raw in values {
            let v = raw.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
            if v.isEmpty { continue }
            if v.hasPrefix("keyword:") {
                let w = String(v.dropFirst(8))
                VPNRule.isKeyword(w) ? k.append(w) : bad.append(raw)
            } else if v.contains("/") || HTTPIPService.isValidIP(v) {
                IPMatcher.isValidEntry(v) ? c.append(v) : bad.append(raw)
            } else {
                var d = v
                if d.hasPrefix("*.") { d.removeFirst(2) }
                if d.hasPrefix(".") { d.removeFirst() }
                VPNRule.isDomain(d) ? s.append(d) : bad.append(raw)
            }
        }
        return (s, k, c, bad)
    }

    static func isDomain(_ d: String) -> Bool {
        guard !d.isEmpty, d.utf8.count <= 253, !d.hasPrefix("-"), !d.hasSuffix("."), !d.contains("..") else { return false }
        return d.unicodeScalars.allSatisfy { CharacterSet.alphanumerics.contains($0) || $0 == "." || $0 == "-" || $0 == "_" }
    }
    static func isKeyword(_ w: String) -> Bool {
        !w.isEmpty && w.utf8.count <= 64 && w.unicodeScalars.allSatisfy { CharacterSet.alphanumerics.contains($0) || $0 == "." || $0 == "-" || $0 == "_" }
    }

    /// "Российские сайты напрямую": Russian TLDs and the big Russian services on other domains.
    public static let russiaDirect = VPNRule(id: "preset-ru-direct", action: .direct, values: [
        "ru", "su", "xn--p1ai", "xn--d1acj3b", "xn--80adxhks", "moscow",
        "yandex.net", "yandex.com", "yastatic.net", "yandexcloud.net", "yandex.cloud",
        "vk.com", "vk.me", "vkuser.net", "userapi.com", "vk-cdn.net", "mycdn.me", "vkvideo.ru",
        "sberbank.com", "avito.st", "2gis.com", "kaspersky.com",
    ], title: "Российские сайты напрямую")
}

/// AI services always go through the tunnel, whatever the user's rules say (a "direct" rule that
/// happened to match them would defeat SafeNet's purpose).
public enum VPNGuard {
    public static let aiDomains = ["anthropic.com", "claude.ai", "claude.com", "openai.com", "chatgpt.com",
                                   "oaistatic.com", "oaiusercontent.com", "perplexity.ai"]
}

/// What the app asks the root helper to run. The helper never takes a ready-made sing-box config:
/// it builds one from this (`SingBoxConfig.build`), after `validate`.
public struct VPNStartRequest: Codable, Equatable {
    public var outbound: JSONValue
    public var mode: VPNMode
    /// Executable path fragments of the protected apps ("/Claude.app/"), for `.apps`.
    public var appPaths: [String]
    /// Executable names ("node", "claude"), for `.apps`.
    public var appNames: [String]
    /// User routing rules, in order (first match wins).
    public var rules: [VPNRule]
    /// Fragment TLS handshakes (to the server, and on "direct" rules) against DPI.
    public var fragment: Bool
    public init(outbound: JSONValue, mode: VPNMode, appPaths: [String] = [], appNames: [String] = [],
                rules: [VPNRule] = [], fragment: Bool = false) {
        self.outbound = outbound; self.mode = mode; self.appPaths = appPaths; self.appNames = appNames
        self.rules = rules; self.fragment = fragment
    }

    enum CodingKeys: String, CodingKey { case outbound, mode, appPaths, appNames, rules, fragment }
    public init(from d: Decoder) throws {
        let c = try d.container(keyedBy: CodingKeys.self)
        outbound = try c.decode(JSONValue.self, forKey: .outbound)
        mode = try c.decode(VPNMode.self, forKey: .mode)
        appPaths = try c.decodeIfPresent([String].self, forKey: .appPaths) ?? []
        appNames = try c.decodeIfPresent([String].self, forKey: .appNames) ?? []
        rules = try c.decodeIfPresent([VPNRule].self, forKey: .rules) ?? []
        fragment = try c.decodeIfPresent(Bool.self, forKey: .fragment) ?? false
    }
}

public enum SingBoxConfig {
    public static let outboundTypes: Set<String> = ["vless", "vmess", "trojan", "shadowsocks", "hysteria2", "tuic"]
    /// Addresses of the tunnel interface (IPv6 too: otherwise IPv6 would go around the tunnel).
    public static let tunAddresses: [JSONValue] = ["172.19.0.1/30", "fdfe:dcba:9876::1/126"]
    public static let remoteDNS = "1.1.1.1"

    /// The helper runs sing-box as root, so the request must not be able to name files or chain
    /// outbounds: only the six proxy types, tag "proxy", no `*_path` / `path`-to-file keys, no
    /// `detour`, sane sizes. The transport's URL `path` is allowed.
    public static func validate(_ r: VPNStartRequest) throws {
        guard let o = r.outbound.object else { throw ProxyLinkError("сервер описан неверно") }
        guard let type = o["type"]?.string, outboundTypes.contains(type) else { throw ProxyLinkError("тип сервера не поддерживается") }
        guard o["tag"]?.string == "proxy" else { throw ProxyLinkError("сервер описан неверно (tag)") }
        guard let server = o["server"]?.string, !server.isEmpty, server.utf8.count <= 253 else { throw ProxyLinkError("нет адреса сервера") }
        try check(r.outbound, path: [])
        guard r.appPaths.count <= 200, r.appNames.count <= 200 else { throw ProxyLinkError("слишком много приложений") }
        for s in r.appPaths + r.appNames {
            guard !s.isEmpty, s.utf8.count <= 300, !s.contains("\0"), !s.contains("\n") else { throw ProxyLinkError("неверное имя приложения") }
        }
        if r.mode == .apps, r.appPaths.isEmpty, r.appNames.isEmpty {
            throw ProxyLinkError("режим «только защищаемые приложения», но приложения не выбраны")
        }
        guard r.outbound.encoded().count <= 16_384 else { throw ProxyLinkError("описание сервера слишком большое") }
        guard r.rules.count <= 200, r.rules.reduce(0, { $0 + $1.values.count }) <= 5000 else { throw ProxyLinkError("слишком много правил") }
        for rule in r.rules {
            let m = rule.matchers()
            if let b = m.bad.first { throw ProxyLinkError("правило: «\(b)» — не домен, не keyword: и не IP/подсеть") }
        }
    }

    private static func check(_ v: JSONValue, path: [String]) throws {
        switch v {
        case .object(let o):
            for (k, x) in o {
                let lower = k.lowercased()
                let inTransport = path.last == "transport"
                if lower.hasSuffix("_path") || lower == "detour" || lower == "domain_resolver" || lower == "dial_fields"
                    || (lower == "path" && !inTransport) || lower == "certificate" || lower == "key" && path.last == "tls" {
                    throw ProxyLinkError("поле \(k) в описании сервера не разрешено")
                }
                try check(x, path: path + [k])
            }
        case .array(let a): for x in a { try check(x, path: path) }
        case .string(let s): if s.contains("\0") || s.utf8.count > 4096 { throw ProxyLinkError("неверное значение в описании сервера") }
        default: break
        }
    }

    /// Go regexp for an executable path fragment ("/Claude.app/" -> "/Claude\.app/").
    public static func regex(forFragment f: String) -> String {
        var out = ""
        for ch in f {
            if "\\.^$|?*+()[]{}".contains(ch) { out.append("\\") }
            out.append(ch)
        }
        return out
    }

    /// The full sing-box config. Kill switch by construction: `strict_route` keeps everything on
    /// the tunnel, and in `.all` the final outbound is the proxy, so with the server down nothing
    /// leaks (connections fail). DNS goes through the proxy too (DNS over HTTPS to 1.1.1.1).
    public static func build(_ r: VPNStartRequest) -> JSONValue {
        let paths: [JSONValue] = r.appPaths.map { .string(regex(forFragment: $0)) }
        let names: [JSONValue] = r.appNames.map { .string($0) }
        var appRules: [JSONValue] = []
        if !paths.isEmpty { appRules.append(["process_path_regex": .array(paths), "outbound": "proxy"]) }
        if !names.isEmpty { appRules.append(["process_name": .array(names), "outbound": "proxy"]) }
        var dnsRules: [JSONValue] = []
        if r.mode == .apps {
            if !paths.isEmpty { dnsRules.append(["process_path_regex": .array(paths), "server": "remote"]) }
            if !names.isEmpty { dnsRules.append(["process_name": .array(names), "server": "remote"]) }
        }
        var userRules: [JSONValue] = []
        for rule in r.rules {
            let m = rule.matchers()
            var o: [String: JSONValue] = [:]
            if !m.suffix.isEmpty { o["domain_suffix"] = .array(m.suffix.map { .string($0) }) }
            if !m.keyword.isEmpty { o["domain_keyword"] = .array(m.keyword.map { .string($0) }) }
            if !m.cidr.isEmpty { o["ip_cidr"] = .array(m.cidr.map { .string($0) }) }
            guard !o.isEmpty else { continue }
            switch rule.action {
            case .proxy: o["outbound"] = "proxy"
            case .direct:
                o["action"] = "route"; o["outbound"] = "direct"
                if r.fragment { o["tls_fragment"] = true }
            case .block: o["action"] = "reject"
            }
            userRules.append(.object(o))
            // Split DNS: names that go direct are resolved by the system (domestic) resolver, the
            // others through the tunnel.
            let domains = m.suffix.map { JSONValue.string($0) }, kws = m.keyword.map { JSONValue.string($0) }
            if !domains.isEmpty || !kws.isEmpty, rule.action != .block {
                var d: [String: JSONValue] = ["server": rule.action == .direct ? "local" : "remote"]
                if !domains.isEmpty { d["domain_suffix"] = .array(domains) }
                if !kws.isEmpty { d["domain_keyword"] = .array(kws) }
                dnsRules.append(.object(d))
            }
        }
        let guardRule: JSONValue = ["domain_suffix": .array(VPNGuard.aiDomains.map { .string($0) }), "outbound": "proxy"]
        dnsRules.insert(["domain_suffix": .array(VPNGuard.aiDomains.map { .string($0) }), "server": "remote"], at: 0)
        let rules: [JSONValue] = [
            ["action": "sniff"],
            ["protocol": "dns", "action": "hijack-dns"],
            ["ip_is_private": true, "outbound": "direct"],
            guardRule,
        ] + (r.mode == .apps ? appRules : []) + userRules
        var dns: [String: JSONValue] = [
            "servers": [
                ["type": "https", "tag": "remote", "server": .string(remoteDNS), "detour": "proxy"],
                ["type": "local", "tag": "local"],
            ],
            "final": r.mode == .all ? "remote" : "local",
            "strategy": "ipv4_only",
        ]
        if !dnsRules.isEmpty { dns["rules"] = .array(dnsRules) }
        return [
            "log": ["level": "warn", "timestamp": true],
            "dns": .object(dns),
            "inbounds": [[
                "type": "tun", "tag": "tun-in", "address": .array(tunAddresses), "mtu": 1500,
                "auto_route": true, "strict_route": true, "stack": "mixed",
            ]],
            "outbounds": [outbound(r), ["type": "direct", "tag": "direct"]],
            "route": [
                "rules": .array(rules),
                "final": r.mode == .all ? "proxy" : "direct",
                "auto_detect_interface": true,
                "default_domain_resolver": "local",
            ],
        ]
    }

    /// The proxy outbound, with TLS handshake fragmentation when asked (TLS-based servers only).
    static func outbound(_ r: VPNStartRequest) -> JSONValue {
        guard r.fragment, var o = r.outbound.object, var tls = o["tls"]?.object, tls["enabled"] == true else { return r.outbound }
        tls["fragment"] = true
        o["tls"] = .object(tls)
        return .object(o)
    }

    /// Path fragments and names the tunnel uses for the protected apps (`.apps` mode), from the
    /// same matchers the freezer uses: "/X.app/" fragments; "node && …" -> node; "cmd:claude" ->
    /// claude. Other matcher kinds cannot be expressed as routing rules and are left out.
    public static func appSelectors(_ matches: [String]) -> (paths: [String], names: [String]) {
        var paths: [String] = [], names: [String] = []
        for m in matches {
            for part in m.components(separatedBy: "&&").map({ $0.trimmingCharacters(in: .whitespaces) }) {
                if part.hasPrefix("args:") { continue }
                if part.hasPrefix("cmd:") {
                    let n = String(part.dropFirst(4)); if !n.isEmpty, !names.contains(n) { names.append(n) }
                } else if part.contains("/") {
                    if !paths.contains(part) { paths.append(part) }
                } else if !part.isEmpty, !names.contains(part) {
                    names.append(part)
                }
            }
        }
        return (paths, names)
    }
}
