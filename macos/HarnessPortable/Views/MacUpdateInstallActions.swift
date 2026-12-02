import SwiftUI
import AppKit

@MainActor
struct MacUpdateInstallActions: View {
    @ObservedObject var updater: UpdateService
    @Environment(\.colorScheme) private var colorScheme

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack {
                if updater.canInstallAutomatically {
                    Button("安装并重新打开") { updater.installAndRelaunch() }
                        .buttonStyle(DshPrimaryButtonStyle())
                        .accessibilityIdentifier("Updates.InstallAndRelaunch")
                }
                Button("打开安装镜像") { updater.openInstaller() }
                    .accessibilityIdentifier("Updates.OpenInstaller")
            }
            if let issue = updater.installIssue {
                Text(issue).font(.callout).foregroundStyle(Dsh.danger(colorScheme))
            }
        }
    }
}
