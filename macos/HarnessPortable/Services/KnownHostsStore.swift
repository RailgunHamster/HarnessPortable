import Foundation
import CryptoKit

struct HostKeyMismatch: Equatable {
    let host: String
    let port: Int
    let expectedType: String?
    let expectedFingerprint: String?
    let presentedType: String
    let presentedFingerprint: String
}

final class KnownHostsStore {
    enum Decision: Equatable {
        case trustedNew
        case trustedMatch
        case changed
        case unavailable
    }

    struct CheckResult: Equatable {
        let decision: Decision
        let mismatch: HostKeyMismatch?
    }

    private struct Entry: Codable {
        var type: String
        var keyBase64: String
    }

    private struct FileFormat: Codable {
        var version: Int = 1
        var hosts: [String: Entry] = [:]
    }

    private let lock = NSLock()
    private let path: URL

    init(path: URL = AppPaths.knownHostsFile) { self.path = path }

    static func hostKeyID(host: String, port: Int) -> String {
        "\(host):\(port)"
    }

    static func fingerprint(keyBase64: String?) -> String? {
        guard let raw = keyBase64?.trimmingCharacters(in: .whitespacesAndNewlines),
              !raw.isEmpty,
              let data = Data(base64Encoded: raw, options: .ignoreUnknownCharacters) else {
            return nil
        }
        return fingerprint(rawKey: data)
    }

    static func fingerprint(rawKey: Data) -> String {
        let encoded = Data(SHA256.hash(data: rawKey))
            .base64EncodedString()
            .trimmingCharacters(in: CharacterSet(charactersIn: "="))
        return "SHA256:\(encoded)"
    }

    static func formatMismatchDetails(_ mismatch: HostKeyMismatch) -> String {
        "主机：\(mismatch.host):\(mismatch.port)\n" +
            "已记录指纹（\(mismatch.expectedType ?? "未知")）：\(mismatch.expectedFingerprint ?? "无法解析")\n" +
            "当前新指纹（\(mismatch.presentedType)）：\(mismatch.presentedFingerprint)"
    }

    static func formatResetPrompt(displayName: String, host: String, port: Int, mismatch: HostKeyMismatch?) -> String {
        if let mismatch {
            return "确认清除旧的主机密钥并重新信任当前服务器？\n\n" +
                formatMismatchDetails(mismatch) +
                "\n\n仅在确认服务器已重装或手动更换过 SSH 密钥，且已核对上方新指纹后继续。"
        }
        return "清除“\(displayName)”（\(host):\(port)）已保存的 SSH 主机密钥？\n\n下次连接时将自动记录服务器当前提供的主机密钥。若有其他连接共用同一主机和端口，也会一同清除。"
    }

    func verify(host: String, port: Int, keyType: String, keyBase64: String) -> CheckResult {
        let id = Self.hostKeyID(host: host, port: port)
        lock.lock()
        defer { lock.unlock() }

        guard var file = try? load() else { return CheckResult(decision: .unavailable, mismatch: nil) }
        if let stored = file.hosts[id] {
            if stored.type.caseInsensitiveCompare(keyType) == .orderedSame && stored.keyBase64 == keyBase64 {
                return CheckResult(decision: .trustedMatch, mismatch: nil)
            }
            let mismatch = HostKeyMismatch(
                host: host,
                port: port,
                expectedType: stored.type,
                expectedFingerprint: Self.fingerprint(keyBase64: stored.keyBase64),
                presentedType: keyType,
                presentedFingerprint: Self.fingerprint(keyBase64: keyBase64) ?? "无法解析"
            )
            return CheckResult(decision: .changed, mismatch: mismatch)
        }

        file.hosts[id] = Entry(type: keyType, keyBase64: keyBase64)
        do { try save(file) } catch { return CheckResult(decision: .unavailable, mismatch: nil) }
        return CheckResult(decision: .trustedNew, mismatch: nil)
    }

    func check(host: String, port: Int, keyType: String, keyBase64: String) -> Decision {
        verify(host: host, port: port, keyType: keyType, keyBase64: keyBase64).decision
    }

    func remove(host: String, port: Int) {
        let trimmed = host.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return }
        let rawID = Self.hostKeyID(host: host, port: port)
        let trimmedID = Self.hostKeyID(host: trimmed, port: port)
        lock.lock()
        defer { lock.unlock() }
        guard var file = try? load() else { return }
        let matchingKeys = file.hosts.keys.filter {
            $0.caseInsensitiveCompare(rawID) == .orderedSame ||
                $0.caseInsensitiveCompare(trimmedID) == .orderedSame
        }
        guard !matchingKeys.isEmpty else { return }
        for key in matchingKeys {
            file.hosts.removeValue(forKey: key)
        }
        try? save(file)
    }

    @discardableResult
    func removeIfUnused(host: String, port: Int, remainingProfiles: [TunnelProfile]) -> Bool {
        let trimmed = host.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return false }
        let stillUsed = remainingProfiles.contains {
            $0.sshHost.trimmingCharacters(in: .whitespacesAndNewlines).caseInsensitiveCompare(trimmed) == .orderedSame &&
                $0.sshPort == port
        }
        guard !stillUsed else { return false }

        let rawID = Self.hostKeyID(host: host, port: port)
        let trimmedID = Self.hostKeyID(host: trimmed, port: port)
        lock.lock()
        defer { lock.unlock() }
        guard var file = try? load() else { return false }
        let matchingKeys = file.hosts.keys.filter {
            $0.caseInsensitiveCompare(rawID) == .orderedSame ||
                $0.caseInsensitiveCompare(trimmedID) == .orderedSame
        }
        guard !matchingKeys.isEmpty else { return false }
        for key in matchingKeys {
            file.hosts.removeValue(forKey: key)
        }
        do {
            try save(file)
            return true
        } catch {
            return false
        }
    }

    private func load() throws -> FileFormat {
        guard FileManager.default.fileExists(atPath: path.path) else { return FileFormat() }
        return try decodeJSON(FileFormat.self, from: Data(contentsOf: path))
    }

    private func save(_ file: FileFormat) throws {
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        try writeAtomically(encoder.encode(file), to: path)
    }
}
