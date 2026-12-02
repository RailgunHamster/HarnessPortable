import XCTest
import SwiftUI
import AppKit
@testable import HarnessPortableUi

final class UIPreviewTests: XCTestCase {
    @MainActor
    func testUpdateTransitionRendersInBothAppearances() throws {
        guard let output = ProcessInfo.processInfo.environment["HP_UI_PREVIEW_DIR"] else {
            throw XCTSkip("Set HP_UI_PREVIEW_DIR to export the update window.")
        }
        let directory = URL(fileURLWithPath: output, isDirectory: true)
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        let presentation = MacUpdatePresentation()
        presentation.stage = .installing
        let icon = NSWorkspace.shared.icon(forFile: Bundle.main.bundlePath)
        for scheme in [ColorScheme.light, .dark] {
            let host = NSHostingView(rootView: MacUpdateSplashView(presentation: presentation,
                from: "2.8.7", to: "2.8.8", icon: icon).environment(\.colorScheme, scheme))
            let bounds = NSRect(x: 0, y: 0, width: 470, height: 184)
            let window = NSWindow(contentRect: bounds, styleMask: [.borderless], backing: .buffered, defer: false)
            window.isReleasedWhenClosed = false
            window.contentView = host
            window.orderFrontRegardless()
            defer { window.close() }
            host.layoutSubtreeIfNeeded()
            RunLoop.main.run(until: Date().addingTimeInterval(0.15))
            let bitmap = try XCTUnwrap(host.bitmapImageRepForCachingDisplay(in: host.bounds))
            host.cacheDisplay(in: host.bounds, to: bitmap)
            let data = try XCTUnwrap(bitmap.representation(using: .png, properties: [:]))
            XCTAssertGreaterThan(data.count, 4_000)
            try data.write(to: directory.appendingPathComponent(scheme == .dark ? "macos-update-dark.png" : "macos-update-light.png"))
        }
    }

    @MainActor
    func testNativeViewsRenderInBothAppearances() throws {
        guard ProcessInfo.processInfo.environment["CI"] == "true",
              let output = ProcessInfo.processInfo.environment["HP_UI_PREVIEW_DIR"] else {
            throw XCTSkip("Visual export runs only on the isolated CI Mac.")
        }
        let directory = URL(fileURLWithPath: output, isDirectory: true)
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        AppPaths.ensure()
        let previous = try? Data(contentsOf: AppPaths.profilesFile)
        let previousSettings = try? Data(contentsOf: AppPaths.settingsFile)
        defer {
            if let previous { try? previous.write(to: AppPaths.profilesFile) }
            else { try? FileManager.default.removeItem(at: AppPaths.profilesFile) }
            if let previousSettings { try? previousSettings.write(to: AppPaths.settingsFile) }
            else { try? FileManager.default.removeItem(at: AppPaths.settingsFile) }
        }
        let config = ProfileConfig(version: 1, tunnels: [
            TunnelProfile(id: "ui-dev", name: "开发工作站", sshHost: "workstation.local", user: "dev"),
            TunnelProfile(id: "ui-home", name: "家庭服务器", sshHost: "server.home", user: "admin", localPort: 4096)
        ], directs: ["http://localhost:3080", "https://docs.example.test/workspace"])
        try JSONEncoder().encode(config).write(to: AppPaths.profilesFile)
        let profiles = ProfileStore()
        let settings = SettingsStore()
        let keychain = KeychainStore()
        let knownHosts = KnownHostsStore()
        let tunnels = TunnelManager(keychain: keychain, knownHosts: knownHosts)
        let updater = UpdateService(settings: settings)
        settings.update { value in
            var favorite = ConnectionPreference(); favorite.favorite = true; favorite.group = "家庭"
            value.connections["tunnel:ui-home"] = favorite
        }
        for scheme in [ColorScheme.light, .dark] {
            let view = ManagementView(profiles: profiles, tunnels: tunnels, settings: settings,
                updater: updater, keychain: keychain, knownHosts: knownHosts,
                onConnect: { _ in }, onOpenTunnel: { _ in }, onStop: { _ in },
                onOpenDirect: { _ in }, onDelete: { _ in })
                .environment(\.colorScheme, scheme)
                .frame(width: 940, height: 690)
            let host = NSHostingView(rootView: view)
            let window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 940, height: 690),
                                  styleMask: [.borderless], backing: .buffered, defer: false)
            window.isReleasedWhenClosed = false
            window.contentView = host
            window.orderFrontRegardless()
            host.layoutSubtreeIfNeeded()
            RunLoop.main.run(until: Date().addingTimeInterval(0.3))
            let bitmap = try XCTUnwrap(host.bitmapImageRepForCachingDisplay(in: host.bounds))
            host.cacheDisplay(in: host.bounds, to: bitmap)
            let data = try XCTUnwrap(bitmap.representation(using: .png, properties: [:]))
            XCTAssertGreaterThan(data.count, 10_000, "The preview must contain rendered UI, not an empty surface.")
            try data.write(to: directory.appendingPathComponent(scheme == .dark ? "macos-dark.png" : "macos-light.png"))
            window.close()
            let sidebar = ConnectionSidebarView(profiles: profiles, tunnels: tunnels, settings: settings, workspace: WorkspaceStore(),
                keychain: keychain, onConnect: { _ in }, onReconnect: { _ in }, onOpenDirect: { _ in },
                onDelete: { _ in }, onDeleteDirect: { _ in }, onSettings: {})
                .environment(\.colorScheme, scheme).frame(width: 260, height: 650)
            let sidebarHost = NSHostingView(rootView: sidebar)
            let sidebarWindow = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 260, height: 650),
                styleMask: [.borderless], backing: .buffered, defer: false)
            sidebarWindow.isReleasedWhenClosed = false; sidebarWindow.contentView = sidebarHost; sidebarWindow.orderFrontRegardless()
            sidebarHost.layoutSubtreeIfNeeded(); RunLoop.main.run(until: Date().addingTimeInterval(0.3))
            let sidebarBitmap = try XCTUnwrap(sidebarHost.bitmapImageRepForCachingDisplay(in: sidebarHost.bounds))
            sidebarHost.cacheDisplay(in: sidebarHost.bounds, to: sidebarBitmap)
            let sidebarData = try XCTUnwrap(sidebarBitmap.representation(using: .png, properties: [:]))
            XCTAssertGreaterThan(sidebarData.count, 5_000)
            try sidebarData.write(to: directory.appendingPathComponent(scheme == .dark ? "macos-sidebar-dark.png" : "macos-sidebar-light.png"))
            sidebarWindow.close()
        }
    }
}
