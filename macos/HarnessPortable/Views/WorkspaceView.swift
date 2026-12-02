import SwiftUI
import AppKit
import UniformTypeIdentifiers
import Combine

@MainActor
struct WorkspaceView: View {
    @ObservedObject var services: AppServices
    @StateObject private var workspace: WorkspaceStore
    @StateObject private var webSessions = WebSessionStore()
    @ObservedObject private var preferences: SettingsStore
    @State private var lastSnapshotRoot: Data?
    private let snapshots = WorkspaceSnapshotStore()

    @State private var isFullScreen = false
    @State private var passwordProfile: TunnelProfile?
    @State private var passwordRequestID = UUID()
    @State private var passwordReconnectID: String?
    @State private var keychainError: String?
    @State private var directPromptPresented = false
    @State private var directURLInput = ""
    @State private var saveLayoutPresented = false
    @State private var layoutName = ""
    @State private var selectedLayoutName: String?
    @State private var keyMonitor: Any?
    @State private var didStart = false
    @State private var resettingHostKey: TunnelProfile?

    @Environment(\.colorScheme) var colorScheme
    @Environment(\.openWindow) private var openWindow

    private var dsh: DshPalette { Dsh.palette(colorScheme) }

    init(services: AppServices) {
        self.services = services
        _preferences = ObservedObject(wrappedValue: services.settings)
        _workspace = StateObject(wrappedValue: WorkspaceStore())
    }

    var body: some View {
        VStack(spacing: 0) {
            if !isFullScreen {
                toolbar
                Divider()
            }

            HStack(spacing: 0) {
            if !isFullScreen && !preferences.value.connectionSidebarCollapsed {
                ConnectionSidebarView(profiles: services.profiles, tunnels: services.tunnels, settings: services.settings, workspace: workspace,
                    keychain: services.keychain, onConnect: connect, onReconnect: reconnect, onOpenDirect: openDirect,
                    onDelete: deleteProfile, onDeleteDirect: deleteDirect, onSettings: { openWindow(id: "settings") },
                    onResetHostKey: { resettingHostKey = $0 })
                Divider()
            }
            WorkspaceNodeView(
                workspace: workspace,
                node: workspace.root,
                services: services,
                webSessions: webSessions,
                onConnect: connect,
                onOpenTunnel: openTunnel,
                onStop: stop,
                onOpenDirect: openDirect,
                onSwitch: switchTab,
                onDelete: deleteProfile
            )
            .frame(maxWidth: .infinity, maxHeight: .infinity)
            }

            if !isFullScreen {
                Divider()
                statusBar
            }
        }
        .background(dsh.bgBase)
        .preferredColorScheme(preferences.value.appearance == "dark" ? .dark : preferences.value.appearance == "light" ? .light : nil)
        .frame(minWidth: 900, minHeight: 600)
        .onAppear {
            webSessions.directAuthMode = { url in
                services.settings.value.directAuthModes[url] ?? LocalDshAuth.modeNone
            }
            installKeyMonitor()
            DispatchQueue.main.async {
                startWorkspaceIfNeeded()
            }
        }
        .onDisappear { saveSnapshot(); removeKeyMonitor() }
        .onReceive(workspace.objectWillChange.debounce(for: .milliseconds(900), scheduler: RunLoop.main)) { _ in saveSnapshot() }
        .onReceive(NotificationCenter.default.publisher(for: NSApplication.willTerminateNotification)) { _ in saveSnapshot() }
        .onReceive(NotificationCenter.default.publisher(for: .openTunnelTabRequest)) { notification in
            guard let profileID = notification.object as? String,
                  let profile = services.profiles.findTunnel(id: profileID) else { return }
            openTunnel(profile)
        }
        .onReceive(NotificationCenter.default.publisher(for: .openDirectTabRequest)) { notification in
            guard let url = notification.object as? String else { return }
            openDirect(url)
        }
        .sheet(item: $passwordProfile, onDismiss: { passwordRequestID = UUID(); passwordReconnectID = nil }) { profile in
            let requestID = passwordRequestID
            PasswordPromptView(profile: profile) { password in
                guard passwordRequestID == requestID,
                      passwordProfile?.id == profile.id,
                      services.profiles.findTunnel(id: profile.id) != nil else { return false }
                do {
                    try services.keychain.setPassword(password, for: profile.id)
                    guard passwordRequestID == requestID,
                          passwordProfile?.id == profile.id else { return false }
                    if passwordReconnectID == profile.id { services.tunnels.stop(profile.id); passwordReconnectID = nil }
                    connect(profile)
                    return true
                } catch {
                    keychainError = error.localizedDescription
                    return false
                }
            }
        }
        .alert("保存布局", isPresented: $saveLayoutPresented) {
            TextField("布局名称", text: $layoutName)
            Button("取消", role: .cancel) {}
            Button("保存") { saveLayout() }
        }
        .alert("新建直连", isPresented: $directPromptPresented) {
            TextField("主机或 URL", text: $directURLInput)
            Button("取消", role: .cancel) {}
            Button("打开") { openDirectInput() }
        }
        .alert("重命名标签", isPresented: renameAlertPresented) {
            TextField("标签名称", text: $workspace.renameText)
            Button("取消", role: .cancel) { workspace.cancelRename() }
            Button("保存") { workspace.commitRename() }
        }
        .alert(
            (resettingHostKey.flatMap { profile in
                let state = services.tunnels.state(for: profile.id)
                return state.status == .failed && state.hostKeyMismatch != nil ? "重新信任主机密钥？" : nil
            }) ?? "重置主机密钥？",
            isPresented: Binding(get: { resettingHostKey != nil }, set: { if !$0 { resettingHostKey = nil } })
        ) {
            Button("取消", role: .cancel) { resettingHostKey = nil }
            let shouldReconnect = resettingHostKey.map { profile in
                let state = services.tunnels.state(for: profile.id)
                return state.status == .failed && state.hostKeyMismatch != nil
            } ?? false
            Button(shouldReconnect ? "清除并重连" : "清除", role: .destructive) {
                guard let profile = resettingHostKey else { return }
                resettingHostKey = nil
                services.knownHosts.remove(host: profile.sshHost, port: profile.sshPort)
                if shouldReconnect {
                    reconnect(profile)
                }
            }
        } message: {
            if let profile = resettingHostKey {
                let state = services.tunnels.state(for: profile.id)
                let mismatch = state.status == .failed ? state.hostKeyMismatch : nil
                Text(KnownHostsStore.formatResetPrompt(displayName: profile.displayName, host: profile.sshHost, port: profile.sshPort, mismatch: mismatch))
            }
        }
        .alert("无法保存 SSH 密码", isPresented: keychainErrorPresented) {
            Button("确定", role: .cancel) { keychainError = nil }
        } message: {
            Text(keychainError ?? "未知 Keychain 错误")
        }
    }

    private var toolbar: some View {
        HStack(spacing: 10) {
            Image(systemName: "square.stack.3d.up.fill").foregroundStyle(dsh.accent)
            Text("Harness Portable")
                .font(.system(size: 17, weight: .semibold))
                .foregroundStyle(dsh.textPrimary)
            Divider().frame(height: 18)
            Button {
                NSApp.activate(ignoringOtherApps: true)
                openWindow(id: "settings")
            } label: {
                Label("设置", systemImage: "slider.horizontal.3")
            }
            .buttonStyle(DshPrimaryButtonStyle())
            Button {
                services.settings.update { $0.connectionSidebarCollapsed.toggle() }
            } label: { Image(systemName: "sidebar.left") }
            .help("显示 / 收起连接库")
            Button {
                directURLInput = ""
                directPromptPresented = true
            } label: {
                Label("新建直连", systemImage: "plus")
            }
            Divider().frame(height: 18)
            Picker("布局", selection: layoutSelection) {
                Text("当前布局").tag(nil as String?)
                ForEach(services.layouts.layouts) { layout in
                    Text(layout.name).tag(Optional(layout.name))
                }
            }
            .labelsHidden()
            .frame(width: 170)
            Button {
                layoutName = selectedLayoutName ?? ""
                saveLayoutPresented = true
            } label: {
                Image(systemName: "square.and.arrow.down")
            }
            .help("保存预设")
            if selectedLayoutName != nil {
                Button {
                    deleteSelectedLayout()
                } label: {
                    Image(systemName: "trash")
                }
                .help("删除布局")
            }
            Spacer()
            Button {
                toggleFullScreen()
            } label: {
                Image(systemName: isFullScreen ? "arrow.down.right.and.arrow.up.left" : "arrow.up.left.and.arrow.down.right")
            }
            .help(isFullScreen ? "退出全屏" : "全屏")
        }
        .padding(.horizontal, 18)
        .padding(.vertical, 12)
        .buttonStyle(DshSecondaryButtonStyle())
        .background(dsh.bgLayer1)
    }

    private var statusBar: some View {
        HStack(spacing: 12) {
            if services.tunnels.activeStates.isEmpty {
                Label("就绪", systemImage: "circle")
                    .foregroundStyle(dsh.textSecondary)
            } else {
                ForEach(services.tunnels.activeStates) { state in
                    Label(statusLabel(state), systemImage: statusIcon(state.status))
                        .font(Dsh.mono(11))
                        .foregroundStyle(state.status == .connected ? dsh.success : dsh.warning)
                        .lineLimit(1)
                }
            }
            Spacer()
            Text("\(workspace.tabCount) 个标签")
                .foregroundStyle(dsh.textSecondary)
        }
        .font(.caption)
        .padding(.horizontal, 14)
        .padding(.vertical, 6)
        .background(dsh.bgBase)
    }

    private var layoutSelection: Binding<String?> {
        Binding(
            get: { selectedLayoutName },
            set: { name in
                selectedLayoutName = name
                guard let name, let layout = services.layouts.named(name) else { return }
                DispatchQueue.main.async {
                    apply(layout)
                }
            }
        )
    }

    private var renameAlertPresented: Binding<Bool> {
        Binding(
            get: { workspace.renameTarget != nil },
            set: { presented in if !presented { workspace.cancelRename() } }
        )
    }

    private var keychainErrorPresented: Binding<Bool> {
        Binding(
            get: { keychainError != nil },
            set: { isPresented in
                if !isPresented { keychainError = nil }
            }
        )
    }

    private func startWorkspaceIfNeeded() {
        guard !didStart else { return }
        didStart = true
        if services.settings.value.restoreLastLayoutOnStartup,
           let layout = snapshots.load() ?? services.layouts.named(services.settings.value.lastLayoutName) {
            selectedLayoutName = layout.name == "上次工作区" ? nil : layout.name
            for item in workspace.allTabs() {
                webSessions.remove(tabID: item.tab.id)
            }
            workspace.restore(
                layout,
                validProfileIDs: Set(services.profiles.tunnels.map(\.id)),
                validDirectURLs: Set(services.profiles.directs)
            )
            seedWebStates(from: layout.root)
            if services.settings.value.reconnectRestoredWorkspace { startTunnelsInWorkspace() }
        }
    }

    private func startTunnelsInWorkspace() {
        let restored = Dictionary(grouping: workspace.allTabs().map(\.tab).filter { $0.kind == .tunnel }, by: \.profileID)
        for (profileID, tabs) in restored {
            guard let profile = services.profiles.findTunnel(id: profileID) else { continue }
            let tabIDs = Set(tabs.map(\.id))
            services.tunnels.startRestored(profile) { [workspace, profiles = services.profiles] in
                profiles.findTunnel(id: profileID) == profile && workspace.allTabs().contains {
                    tabIDs.contains($0.tab.id) && $0.tab.kind == .tunnel && $0.tab.profileID == profileID
                }
            }
        }
    }

    private func requestPassword(for profile: TunnelProfile) {
        passwordRequestID = UUID()
        passwordProfile = profile
    }

    private func reconnect(_ profile: TunnelProfile) {
        if canStartWithoutPrompt(profile) { services.tunnels.stop(profile.id); connect(profile) }
        else { passwordReconnectID = profile.id; requestPassword(for: profile) }
    }

    private func canStartWithoutPrompt(_ profile: TunnelProfile) -> Bool {
        services.keychain.hasPassword(for: profile.id) ||
            SSHIdentity.hasUsableKey(identityFile: profile.identityFile)
    }

    private func connect(_ profile: TunnelProfile) {
        if canStartWithoutPrompt(profile) {
            let workspace = workspace
            let tunnels = services.tunnels
            DispatchQueue.main.async {
                workspace.ensureTunnelTab(profileID: profile.id)
                tunnels.start(profile)
            }
        } else {
            requestPassword(for: profile)
        }
    }

    private func openTunnel(_ profile: TunnelProfile) {
        if canStartWithoutPrompt(profile) {
            let workspace = workspace
            let tunnels = services.tunnels
            DispatchQueue.main.async {
                workspace.openTunnelTab(profileID: profile.id)
                tunnels.start(profile)
            }
        } else {
            requestPassword(for: profile)
        }
    }

    private func stop(_ profileID: String) {
        services.tunnels.stop(profileID)
    }

    private func closeProfileTabs(_ profileID: String) {
        let workspace = workspace
        let webSessions = webSessions
        DispatchQueue.main.async {
            let closed = workspace.closeTunnelTabs(profileID: profileID)
            closed.forEach { webSessions.remove(tabID: $0) }
        }
    }

    private func deleteProfile(_ profile: TunnelProfile) {
        stop(profile.id)
        closeProfileTabs(profile.id)
        services.keychain.deletePassword(for: profile.id)
        services.keychain.deleteAuthInput(for: profile.id)
        services.profiles.deleteTunnel(id: profile.id)
        services.knownHosts.removeIfUnused(host: profile.sshHost, port: profile.sshPort, remainingProfiles: services.profiles.tunnels)
    }

    private func openDirect(_ url: String) {
        if let existing = workspace.allTabs().first(where: { $0.tab.kind == .direct && $0.tab.url == url }) {
            workspace.selectTab(existing.tab.id, in: existing.paneID)
        } else { workspace.openDirect(url) }
    }

    private func deleteDirect(_ url: String) {
        for item in workspace.allTabs() where item.tab.kind == .direct && item.tab.url == url {
            workspace.closeTab(item.tab.id); webSessions.remove(tabID: item.tab.id)
        }
        services.profiles.deleteDirect(url)
        services.settings.update { $0.directAuthModes.removeValue(forKey: url) }
    }

    private func saveSnapshot() {
        guard didStart else { return }
        let root = workspace.captureLayout { webSessions.capturedWebState(forTabID: $0) }
        let encoder = JSONEncoder(); encoder.outputFormatting = [.sortedKeys]
        guard let data = try? encoder.encode(root), data != lastSnapshotRoot else { return }
        snapshots.save(WorkspaceLayout(name: "上次工作区", root: root)); lastSnapshotRoot = data
    }

    private func openDirectInput() {
        guard let url = services.profiles.addDirect(directURLInput) else { return }
        openDirect(url)
    }

    private func switchTab(_ tabID: UUID, target: WorkspaceTab) {
        if target.kind == .tunnel, let profile = services.profiles.findTunnel(id: target.profileID) {
            if canStartWithoutPrompt(profile) {
                workspace.replaceTab(tabID, with: target)
                webSessions.remove(tabID: tabID)
                services.tunnels.start(profile)
            } else {
                requestPassword(for: profile)
            }
        } else {
            workspace.replaceTab(tabID, with: target)
            webSessions.remove(tabID: tabID)
        }
    }

    private func saveLayout() {
        let name = layoutName.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !name.isEmpty else { return }
        let layout = WorkspaceLayout(
            name: name,
            root: workspace.captureLayout { tabID in
                ViewStateUrls.extract(webSessions.currentURL(forTabID: tabID))
            }
        )
        services.layouts.upsert(layout)
        selectedLayoutName = name
        services.settings.update { $0.lastLayoutName = name }
    }

    private func apply(_ layout: WorkspaceLayout) {
        // The restore swaps every tab id; drop the old web sessions and seed
        // the restored tabs with whatever view state the preset recorded.
        for item in workspace.allTabs() {
            webSessions.remove(tabID: item.tab.id)
        }
        workspace.restore(
            layout,
            validProfileIDs: Set(services.profiles.tunnels.map(\.id)),
            validDirectURLs: Set(services.profiles.directs)
        )
        seedWebStates(from: layout.root)
        services.settings.update { $0.lastLayoutName = layout.name }
        startTunnelsInWorkspace()
    }

    private func seedWebStates(from node: LayoutNode) {
        for tab in node.tabs {
            webSessions.setInitialWebState(tab.web, forTabID: tab.id)
        }
        for child in node.children {
            seedWebStates(from: child)
        }
    }

    private func deleteSelectedLayout() {
        guard let name = selectedLayoutName else { return }
        services.layouts.delete(name: name)
        selectedLayoutName = nil
    }

    private func toggleFullScreen() {
        isFullScreen.toggle()
        NSApp.keyWindow?.toggleFullScreen(nil)
    }

    private func installKeyMonitor() {
        guard keyMonitor == nil else { return }
        keyMonitor = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { event in
            if event.keyCode == 103 {
                toggleFullScreen()
                return nil
            }
            if isFullScreen && event.keyCode == 53 {
                toggleFullScreen()
                return nil
            }
            return event
        }
    }

    private func removeKeyMonitor() {
        if let keyMonitor { NSEvent.removeMonitor(keyMonitor) }
        keyMonitor = nil
    }

    private func statusLabel(_ state: TunnelInfo) -> String {
        let name = state.profileName ?? "隧道"
        if state.status == .connected, state.localPort > 0 { return "\(name) \(state.localPort)" }
        return name
    }

    private func statusIcon(_ status: TunnelStatus) -> String {
        switch status {
        case .connected: return "checkmark.circle.fill"
        case .connecting: return "ellipsis.circle"
        case .retrying: return "arrow.triangle.2.circlepath"
        case .failed: return "xmark.circle.fill"
        case .idle, .stopped: return "circle"
        }
    }
}

@MainActor
private struct WorkspaceNodeView: View {
    @ObservedObject var workspace: WorkspaceStore
    let node: LayoutNode
    @ObservedObject var services: AppServices
    @ObservedObject var webSessions: WebSessionStore
    let onConnect: (TunnelProfile) -> Void
    let onOpenTunnel: (TunnelProfile) -> Void
    let onStop: (String) -> Void
    let onOpenDirect: (String) -> Void
    let onSwitch: (UUID, WorkspaceTab) -> Void
    let onDelete: (TunnelProfile) -> Void
    var body: some View {
        if node.kind == .split, node.children.count >= 2 {
            ResizableWorkspaceSplit(
                workspace: workspace,
                node: node,
                first: node.children[0],
                second: node.children[1],
                services: services,
                webSessions: webSessions,
                onConnect: onConnect,
                onOpenTunnel: onOpenTunnel,
                onStop: onStop,
                onOpenDirect: onOpenDirect,
                onSwitch: onSwitch,
                onDelete: onDelete
            )
        } else {
            WorkspacePaneView(
                workspace: workspace,
                node: node,
                services: services,
                webSessions: webSessions,
                onConnect: onConnect,
                onOpenTunnel: onOpenTunnel,
                onStop: onStop,
                onOpenDirect: onOpenDirect,
                onSwitch: onSwitch,
                onDelete: onDelete
            )
        }
    }
}

@MainActor
private struct ResizableWorkspaceSplit: View {
    @ObservedObject var workspace: WorkspaceStore
    let node: LayoutNode
    let first: LayoutNode
    let second: LayoutNode
    @ObservedObject var services: AppServices
    @ObservedObject var webSessions: WebSessionStore
    let onConnect: (TunnelProfile) -> Void
    let onOpenTunnel: (TunnelProfile) -> Void
    let onStop: (String) -> Void
    let onOpenDirect: (String) -> Void
    let onSwitch: (UUID, WorkspaceTab) -> Void
    let onDelete: (TunnelProfile) -> Void
    @State private var dragStartRatio: Double?

    var body: some View {
        GeometryReader { geometry in
            let ratio = workspace.splitRatio(for: node)
            if node.orientation == .vertical {
                VStack(spacing: 0) {
                    childView(first)
                        .frame(height: max(80, geometry.size.height * ratio - 2))
                    Divider()
                        .frame(height: 5)
                        .contentShape(Rectangle())
                        .gesture(verticalDrag(geometry: geometry, ratio: ratio))
                    childView(second)
                        .frame(height: max(80, geometry.size.height * (1 - ratio) - 2))
                }
            } else {
                HStack(spacing: 0) {
                    childView(first)
                        .frame(width: max(120, geometry.size.width * ratio - 2))
                    Divider()
                        .frame(width: 5)
                        .contentShape(Rectangle())
                        .gesture(horizontalDrag(geometry: geometry, ratio: ratio))
                    childView(second)
                        .frame(width: max(120, geometry.size.width * (1 - ratio) - 2))
                }
            }
        }
    }

    private func childView(_ child: LayoutNode) -> some View {
        WorkspaceNodeView(
            workspace: workspace,
            node: child,
            services: services,
            webSessions: webSessions,
            onConnect: onConnect,
                     onOpenTunnel: onOpenTunnel,
            onStop: onStop,
            onOpenDirect: onOpenDirect,
            onSwitch: onSwitch,
            onDelete: onDelete
        )
    }

    private func horizontalDrag(geometry: GeometryProxy, ratio: Double) -> some Gesture {
        DragGesture(minimumDistance: 0)
            .onChanged { value in
                if dragStartRatio == nil { dragStartRatio = ratio }
                let base = dragStartRatio ?? ratio
                workspace.setSplitRatio(node.id, ratio: base + value.translation.width / max(1, geometry.size.width))
            }
            .onEnded { _ in dragStartRatio = nil }
    }

    private func verticalDrag(geometry: GeometryProxy, ratio: Double) -> some Gesture {
        DragGesture(minimumDistance: 0)
            .onChanged { value in
                if dragStartRatio == nil { dragStartRatio = ratio }
                let base = dragStartRatio ?? ratio
                workspace.setSplitRatio(node.id, ratio: base + value.translation.height / max(1, geometry.size.height))
            }
            .onEnded { _ in dragStartRatio = nil }
    }
}

@MainActor
private struct WorkspacePaneView: View {
    @ObservedObject var workspace: WorkspaceStore
    let node: LayoutNode
    @ObservedObject var services: AppServices
    @ObservedObject var webSessions: WebSessionStore
    let onConnect: (TunnelProfile) -> Void
    let onOpenTunnel: (TunnelProfile) -> Void
    let onStop: (String) -> Void
    let onOpenDirect: (String) -> Void
    let onSwitch: (UUID, WorkspaceTab) -> Void
    let onDelete: (TunnelProfile) -> Void
    @State private var activeDropDirection: SplitDirection?

    @Environment(\.colorScheme) var colorScheme

    private var dsh: DshPalette { Dsh.palette(colorScheme) }

    var body: some View {
        ZStack {
            HStack(spacing: 0) {
                edgeDrop(direction: .left)
                Spacer(minLength: 0)
                edgeDrop(direction: .right)
            }
            .padding(.top, 44)
            .padding(.bottom, 36)
            VStack(spacing: 0) {
                edgeDrop(direction: .up)
                Spacer(minLength: 0)
                edgeDrop(direction: .down)
            }
            .padding(.top, 44)
            .padding(.bottom, 36)

            VStack(spacing: 0) {
                tabStrip
                Divider()
                content
                    .id(selectedTab?.id)
            }
        }
        .background(dsh.bgBase)
    }

    private var paneID: UUID { node.id }

    private var tabs: [WorkspaceTab] { node.tabs }

    private var selectedTab: WorkspaceTab? {
        guard let selectedID = workspace.selectedTabID(in: paneID) else { return tabs.first }
        return tabs.first(where: { $0.id == selectedID }) ?? tabs.first
    }

    private var tabStrip: some View {
        ScrollView(.horizontal, showsIndicators: false) {
            HStack(spacing: 3) {
                ForEach(tabs) { tab in
                    tabItem(tab)
                }
                Spacer(minLength: 0)
            }
            .padding(.horizontal, 6)
            .padding(.vertical, 4)
        }
        .frame(minHeight: 42, maxHeight: 44)
        .background(dsh.bgLayer2)
        .contentShape(Rectangle())
        .zIndex(2)
    }

    @ViewBuilder
    private var content: some View {
        if let tab = selectedTab {
            SessionView(
                tab: tab,
                profiles: services.profiles,
                tunnels: services.tunnels,
                webSessions: webSessions,
                knownHosts: services.knownHosts,
                onClose: { closeTab(tab.id) }
            )
        } else {
            // Empty pane (e.g. a legacy preset that held only a management
            // tab): new tabs still land here.
            VStack(spacing: 10) {
                Image(systemName: "rectangle.split.2x1")
                    .font(.system(size: 26, weight: .medium))
                    .foregroundStyle(dsh.textTertiary)
                Text("此面板为空")
                    .font(.callout)
                    .foregroundStyle(dsh.textSecondary)
                Text("连接隧道或打开直连后，标签会在这里出现")
                    .font(.caption)
                    .foregroundStyle(dsh.textTertiary)
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity)
        }
    }

    private func tabItem(_ tab: WorkspaceTab) -> some View {
        let selected = selectedTab?.id == tab.id
        return HStack(spacing: 5) {
            Text(title(for: tab))
                .foregroundStyle(selected ? dsh.accent : dsh.textSecondary)
                .lineLimit(1)
                .truncationMode(.middle)
            if tab.kind != .management {
                Button {
                    closeTab(tab.id)
                } label: {
                    Image(systemName: "xmark")
                        .font(.system(size: 10, weight: .semibold))
                        .frame(width: 20, height: 20)
                }
                .buttonStyle(.plain)
                .help("关闭标签")
            }
        }
        .padding(.horizontal, 12)
        .padding(.vertical, 7)
        .background(selected ? dsh.accentSoft : Color.clear, in: RoundedRectangle(cornerRadius: Dsh.radiusControl))
        .overlay(RoundedRectangle(cornerRadius: Dsh.radiusControl).stroke(selected ? dsh.accent : Color.clear, lineWidth: Dsh.borderWidth))
        .contentShape(Rectangle())
        .onTapGesture { workspace.selectTab(tab.id, in: paneID) }
        .zIndex(3)
        .modifier(WorkspaceTabDragModifier(tab: tab))
        .contextMenu { contextMenu(for: tab) }
    }

    @ViewBuilder
    private func contextMenu(for tab: WorkspaceTab) -> some View {
        if tab.kind != .management {
            Button("复制标签", systemImage: "plus.square.on.square") {
                workspace.duplicateTab(tab.id, to: paneID)
            }
            Button("重命名", systemImage: "pencil") {
                workspace.requestRename(tab)
            }
            Menu("拆分到") {
                splitButton("左侧", direction: .left, tab: tab)
                splitButton("右侧", direction: .right, tab: tab)
                splitButton("上方", direction: .up, tab: tab)
                splitButton("下方", direction: .down, tab: tab)
            }
            Menu("切换为") {
                ForEach(services.profiles.tunnels) { profile in
                    if tab.profileID != profile.id || tab.kind != .tunnel {
                        Button("隧道：\(profile.displayName)") {
                            onSwitch(tab.id, WorkspaceTab(kind: .tunnel, profileID: profile.id))
                        }
                    }
                }
                ForEach(services.profiles.directs, id: \.self) { url in
                    if tab.url != url || tab.kind != .direct {
                        Button("直连：\(ProfileStore.host(of: url))") {
                            onSwitch(tab.id, WorkspaceTab(kind: .direct, url: url))
                        }
                    }
                }
            }
            Divider()
            Button("关闭", systemImage: "xmark") { closeTab(tab.id) }
        }
    }

    private func splitButton(_ title: String, direction: SplitDirection, tab: WorkspaceTab) -> some View {
        Button(title) { workspace.splitPane(paneID, direction: direction, duplicateTabID: tab.id) }
    }

    private func title(for tab: WorkspaceTab) -> String {
        if let label = tab.label, !label.isEmpty { return label }
        switch tab.kind {
        case .management: return "管理"
        case .direct: return tab.url.map(ProfileStore.host(of:)) ?? "直连"
        case .tunnel:
            let name = services.profiles.findTunnel(id: tab.profileID)?.displayName ?? "隧道"
            let state = tab.profileID.map { services.tunnels.state(for: $0).status }
            let prefix: String
            switch state {
            case .some(.connected): prefix = "● "
            case .some(.failed): prefix = "× "
            case .some(.retrying): prefix = "↻ "
            case .some(.connecting), .some(.idle): prefix = "… "
            case .some(.stopped): prefix = "○ "
            case .none: prefix = ""
            }
            return prefix + name
        }
    }

    private func edgeDrop(direction: SplitDirection) -> some View {
        let highlighted = activeDropDirection == direction
        return dsh.accent
            .opacity(highlighted ? 0.18 : 0.001)
            .frame(width: direction == .left || direction == .right ? 64 : nil,
                   height: direction == .up || direction == .down ? 64 : nil)
            .frame(maxWidth: direction == .up || direction == .down ? .infinity : nil,
                   maxHeight: direction == .left || direction == .right ? .infinity : nil)
            .onDrop(
                of: [UTType.plainText],
                isTargeted: Binding(
                    get: { activeDropDirection == direction },
                    set: { activeDropDirection = $0 ? direction : nil }
                )
            ) { providers, _ in
                activeDropDirection = nil
                return loadTabID(from: providers) { id in
                    workspace.moveTabToSplit(id, paneID: paneID, direction: direction)
                }
            }
    }

    private func closeTab(_ tabID: UUID) {
        workspace.closeTab(tabID)
        DispatchQueue.main.async {
            webSessions.remove(tabID: tabID)
        }
    }

    private func loadTabID(from providers: [NSItemProvider], action: @escaping (UUID) -> Void) -> Bool {
        guard let provider = providers.first else { return false }
        provider.loadDataRepresentation(forTypeIdentifier: UTType.plainText.identifier) { data, _ in
            guard let data,
                  let value = String(data: data, encoding: .utf8),
                  let id = UUID(uuidString: value.trimmingCharacters(in: .whitespacesAndNewlines)) else { return }
            DispatchQueue.main.async { action(id) }
        }
        return true
    }
}

private struct WorkspaceTabDragModifier: ViewModifier {
    let tab: WorkspaceTab

    func body(content: Content) -> some View {
        if tab.kind == .management {
            content
        } else {
            content.onDrag {
                let provider = NSItemProvider()
                provider.registerDataRepresentation(
                    forTypeIdentifier: UTType.plainText.identifier,
                    visibility: .all
                ) { completion in
                    completion(Data(tab.id.uuidString.utf8), nil)
                    return nil
                }
                return provider
            }
        }
    }
}
