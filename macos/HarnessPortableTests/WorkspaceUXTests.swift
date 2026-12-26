import XCTest
@testable import HarnessPortableUi

@MainActor
final class WorkspaceUXTests: XCTestCase {
    func testPackagedPluginCatalogIncludesOtherPlatforms() throws {
        let catalog = try CodePluginCatalog.packaged.get()
        XCTAssertEqual(catalog.first?.id, "ui.macos.swiftui")
        XCTAssertEqual(catalog.filter(\.enabled).map(\.name), ["SwiftUI"])
        XCTAssertTrue(catalog.contains { $0.platform == "android" && !$0.enabled })
    }
    func testLegacySettingsKeepDefaultsAndReconnectOnStartup() throws {
        let settings = try JSONDecoder().decode(AppSettings.self, from: Data(#"{"closeBehavior":"tray","updateSourceSelected":"home"}"#.utf8))
        XCTAssertEqual(settings.closeBehavior, "tray")
        XCTAssertEqual(settings.updateSourceSelected, "cnb")
        XCTAssertTrue(settings.reconnectRestoredWorkspace)
        XCTAssertTrue(settings.connections.isEmpty)
    }
    func testExplicitPauseOnStartupIsPreserved() throws {
        let settings = try JSONDecoder().decode(AppSettings.self, from: Data(#"{"reconnectRestoredWorkspace":false,"startupReconnectPreference":false}"#.utf8))
        XCTAssertFalse(settings.reconnectRestoredWorkspace)
    }
    func testVersion271SavedDefaultMigratesToReconnect() throws {
        let settings = try JSONDecoder().decode(AppSettings.self, from: Data(#"{"reconnectRestoredWorkspace":false,"lastLayoutName":"Work"}"#.utf8))
        XCTAssertTrue(settings.reconnectRestoredWorkspace)
        let restored = try JSONDecoder().decode(AppSettings.self, from: JSONEncoder().encode(settings))
        XCTAssertTrue(restored.reconnectRestoredWorkspace)
        XCTAssertEqual(restored.lastLayoutName, "Work")
    }
    func testConnectionOrderMovesAcrossKindsAndKeepsHiddenEntries() throws {
        let keys = ["tunnel:a", "direct:b", "tunnel:c", "direct:d"]
        let moved = try XCTUnwrap(ConnectionOrdering.moving("direct:d", to: "direct:b", after: false, keys: keys, saved: ["deleted", "tunnel:a", "tunnel:a"]))
        XCTAssertEqual(moved, ["tunnel:a", "direct:d", "direct:b", "tunnel:c"])
        var settings = AppSettings(); settings.connectionOrder = moved
        let restored = try JSONDecoder().decode(AppSettings.self, from: JSONEncoder().encode(settings))
        XCTAssertEqual(restored.connectionOrder, moved)
        XCTAssertNil(ConnectionOrdering.moving("external", to: "tunnel:a", after: true, keys: keys, saved: moved))
    }
    func testConnectionPreferencesRoundTrip() throws {
        var settings = AppSettings()
        var preference = ConnectionPreference(); preference.favorite = true; preference.group = "家庭"; preference.lastOpened = "2026-10-12T12:00:00Z"
        settings.connections["tunnel:one"] = preference
        let restored = try JSONDecoder().decode(AppSettings.self, from: JSONEncoder().encode(settings))
        XCTAssertEqual(restored.connections["tunnel:one"]?.group, "家庭")
        XCTAssertEqual(restored.connections["tunnel:one"]?.favorite, true)
    }
    func testSnapshotRestoresSelectedTabAndActivePane() throws {
        let workspace = WorkspaceStore()
        workspace.openDirect("https://one.test")
        workspace.openDirect("https://two.test")
        let selected = try XCTUnwrap(workspace.selectedTab(in: workspace.activePaneID))
        XCTAssertEqual(selected.url, "https://two.test")
        let layout = WorkspaceLayout(name: "上次工作区", root: workspace.captureLayout())
        let roundTrip = try JSONDecoder().decode(WorkspaceLayout.self, from: JSONEncoder().encode(layout))
        let restored = WorkspaceStore(); restored.restore(roundTrip)
        XCTAssertEqual(restored.selectedTab(in: restored.activePaneID)?.url, "https://two.test")
    }

    func testRestoringSplitWithMissingConnectionKeepsTheOtherPane() throws {
        let direct = WorkspaceTab(kind: .direct, url: "http://127.0.0.1:1")
        let tunnel = WorkspaceTab(kind: .tunnel, profileID: "gone")
        let layout = WorkspaceLayout(name: "上次工作区", root: .split(.horizontal, [
            .pane([direct]), .pane([tunnel])
        ]))
        let data = try JSONEncoder().encode(layout)
        let saved = try decodeJSON(WorkspaceLayout.self, from: data)
        let workspace = WorkspaceStore()
        workspace.restore(saved, validProfileIDs: [], validDirectURLs: ["http://127.0.0.1:1"])

        XCTAssertEqual(workspace.root.id, saved.root.children[0].id)
        XCTAssertEqual(workspace.activePaneID, workspace.root.id)
        XCTAssertEqual(workspace.tabCount, 1)
        XCTAssertEqual(workspace.selectedTab(in: workspace.activePaneID)?.url, direct.url)
        XCTAssertTrue(try XCTUnwrap(workspace.captureLayout().tabs.first).active)
    }

    func testCloseSplitAndLastTabThenReopenEmptySnapshot() throws {
        let workspace = WorkspaceStore()
        workspace.openTunnelTab(profileID: "one")
        let original = try XCTUnwrap(workspace.selectedTab(in: workspace.activePaneID))
        let second = try XCTUnwrap(workspace.splitPane(workspace.root.id, direction: .right, duplicateTabID: original.id))
        let duplicate = try XCTUnwrap(workspace.selectedTab(in: second))

        workspace.closeTab(original.id)
        XCTAssertEqual(workspace.root.id, second)
        XCTAssertEqual(workspace.selectedTabID(in: second), duplicate.id)
        workspace.closeTab(duplicate.id)
        XCTAssertNil(workspace.selectedTabID(in: second))
        XCTAssertEqual(workspace.tabCount, 0)

        let directory = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: directory) }
        let snapshot = WorkspaceSnapshotStore(url: directory.appendingPathComponent("workspace.json"))
        snapshot.save(WorkspaceLayout(name: "上次工作区", root: workspace.captureLayout()))
        let restarted = WorkspaceStore()
        restarted.restore(try XCTUnwrap(snapshot.load()))
        XCTAssertEqual(restarted.root.kind, .pane)
        XCTAssertEqual(restarted.activePaneID, restarted.root.id)
        XCTAssertEqual(restarted.tabCount, 0)
        restarted.openTunnelTab(profileID: "new")
        XCTAssertEqual(restarted.selectedTab(in: restarted.activePaneID)?.profileID, "new")
    }

    func testClosingSelectedTabMarksItsReplacementInSnapshot() throws {
        let workspace = WorkspaceStore()
        workspace.openTunnelTab(profileID: "keep")
        workspace.openTunnelTab(profileID: "close")
        workspace.closeTunnelTabs(profileID: "close")
        let remaining = try XCTUnwrap(workspace.captureLayout().tabs.first)
        XCTAssertEqual(remaining.profileID, "keep")
        XCTAssertTrue(remaining.selected)
        XCTAssertTrue(remaining.active)
    }

    func testSnapshotFileDoesNotReplaceNamedPresets() throws {
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: directory) }
        let snapshot = WorkspaceSnapshotStore(url: directory.appendingPathComponent("workspace.json"))
        snapshot.save(WorkspaceLayout(name: "上次工作区", root: .pane([WorkspaceTab(kind: .direct, url: "https://one.test")])) )
        XCTAssertEqual(snapshot.load()?.name, "上次工作区")
        XCTAssertEqual(snapshot.load()?.root.tabs.first?.url, "https://one.test")
    }
}
