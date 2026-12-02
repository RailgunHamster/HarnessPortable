import Darwin
import Foundation

@main
@MainActor
enum HarnessPortableEntry {
    static func main() {
        // The updater runs a standalone copy of this executable while the app is closed.
        if let request = MacUpdateTransition.helperRequest(CommandLine.arguments) {
            MacUpdateTransition.runHelper(request)
            return
        }
        do {
            exit(try runUI())
        } catch {
            NSLog("Harness Portable UI failed to start: %@", error.localizedDescription)
            exit(EXIT_FAILURE)
        }
    }

    private static func runUI() throws -> Int32 {
        guard let url = Bundle.main.url(forResource: "ui-plugins", withExtension: "json"),
              let frameworks = Bundle.main.privateFrameworksURL else { throw failure("UI resources missing") }
        let profile = [UInt8](try Data(contentsOf: url))
        let platform = Array("macos".utf8)
        let service = Array("ui".utf8)
        let size = hp_resolve_v1(profile, profile.count, platform, platform.count, service, service.count, 1, nil, 0)
        guard size > 0 else { throw failure("Invalid UI profile (\(size))") }
        var bytes = [UInt8](repeating: 0, count: Int(size))
        guard hp_resolve_v1(profile, profile.count, platform, platform.count, service, service.count, 1, &bytes, Int(size)) == size,
              let name = String(bytes: bytes, encoding: .utf8),
              name.range(of: #"^[A-Za-z_][A-Za-z0-9_.-]*\.framework$"#, options: .regularExpression) != nil,
              let plugin = Bundle(url: frameworks.appendingPathComponent(name)),
              let executable = plugin.executableURL else { throw failure("UI framework missing or invalid") }
        guard let handle = dlopen(executable.path, RTLD_NOW | RTLD_LOCAL) else {
            throw failure(String(cString: dlerror()))
        }
        // Swift and Objective-C class metadata outlive the event loop. Keep the image loaded until exit.
        guard let address = dlsym(handle, "hp_ui_run_v1") else { throw failure("Missing hp_ui_run_v1 in \(name)") }
        return unsafeBitCast(address, to: (@convention(c) () -> Int32).self)()
    }

    private static func failure(_ message: String) -> NSError {
        NSError(domain: "com.harness.portable.ui", code: 1, userInfo: [NSLocalizedDescriptionKey: message])
    }
}
