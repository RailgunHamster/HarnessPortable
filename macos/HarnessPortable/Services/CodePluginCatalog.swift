import Foundation
import HarnessKernel

struct CodePlugin: Decodable, Identifiable {
    let id: String
    let name: String
    let platform: String
    let enabled: Bool
}

enum CodePluginCatalog {
    static let packaged = Result {
        guard let url = Bundle.main.url(forResource: "ui-plugins", withExtension: "json") else {
            throw CocoaError(.fileNoSuchFile)
        }
        return try read(Data(contentsOf: url))
    }

    static func read(_ manifest: Data) throws -> [CodePlugin] {
        let bytes = Array(manifest)
        let platform = Array("macos".utf8)
        let size = hp_plugin_catalog_v1(bytes, bytes.count, platform, platform.count, nil, 0)
        guard size > 0 else { throw CocoaError(.fileReadCorruptFile) }
        var json = [UInt8](repeating: 0, count: Int(size))
        guard hp_plugin_catalog_v1(bytes, bytes.count, platform, platform.count, &json, Int(size)) == size else {
            throw CocoaError(.fileReadCorruptFile)
        }
        return try JSONDecoder().decode([CodePlugin].self, from: Data(json))
    }
}
