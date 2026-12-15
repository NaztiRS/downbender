import AppKit
import SwiftUI
import DownbenderCore

/// Error panel with selectable text: native macOS alerts don't allow selecting the message.
struct ErrorDetailSheet: View {
    let title: String
    let message: String
    var onClose: () -> Void
    var engineRecoveryTitle: String?
    var onEngineRecovery: (() -> Void)?
    var diagnosticsReport: String?
    var onRetryWithDiagnostics: (() -> Void)?

    @Environment(\.openSettings) private var openSettings
    @State private var copied = false

    init(
        title: String,
        message: String,
        onClose: @escaping () -> Void,
        engineRecoveryTitle: String? = nil,
        onEngineRecovery: (() -> Void)? = nil,
        diagnosticsReport: String? = nil,
        onRetryWithDiagnostics: (() -> Void)? = nil
    ) {
        self.title = title
        self.message = message
        self.onClose = onClose
        self.engineRecoveryTitle = engineRecoveryTitle
        self.onEngineRecovery = onEngineRecovery
        self.diagnosticsReport = diagnosticsReport
        self.onRetryWithDiagnostics = onRetryWithDiagnostics
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text(title).font(.headline)
            if let hint {
                Label(hint.message, systemImage: "lightbulb.fill")
                    .font(.callout)
                    .foregroundStyle(.secondary)
                    .accessibilityLabel(L("Suggestion: {0}", hint.message))
            }
            if diagnosticsReport != nil {
                Label(
                    L("Full URLs, local paths, and cookie details are removed. Nothing is sent automatically."),
                    systemImage: "hand.raised.fill"
                )
                .font(.caption)
                .foregroundStyle(.secondary)
                .accessibilityLabel(
                    L("Privacy: Full URLs, local paths, and cookie details are removed. Nothing is sent automatically.")
                )
            }
            ScrollView {
                Text(diagnosticsReport ?? message)
                    .font(.caption.monospaced())
                    .textSelection(.enabled)
                    .frame(maxWidth: .infinity, alignment: .leading)
            }
            .frame(minHeight: 120, maxHeight: 260)
            if hint?.suggestedAction != nil || engineRecoveryTitle != nil {
                HStack {
                    if hint?.suggestedAction == .openSettings {
                        Button {
                            openSettings()
                        } label: {
                            Label(L("Open Settings…"), systemImage: "gearshape")
                        }
                        .accessibilityHint(L("Choose a browser under Browser cookies, then try the download again"))
                    }
                    if hint?.suggestedAction == .openFullDiskAccess {
                        Button {
                            NSWorkspace.shared.open(FullDiskAccess.settingsURL)
                        } label: {
                            Label(L("Open Full Disk Access…"), systemImage: "lock.open")
                        }
                        .accessibilityHint(L("Turn on Downbender in Full Disk Access, then reopen it"))
                    }

                    if let engineRecoveryTitle, let onEngineRecovery {
                        Button {
                            onEngineRecovery()
                        } label: {
                            Label(engineRecoveryTitle, systemImage: "sparkles")
                        }
                        .accessibilityHint(L("Retries this item with a different yt-dlp engine"))
                    }
                    Spacer()
                }
            }
            HStack {
                Button(action: copyError) {
                    Label(copyButtonTitle, systemImage: copied ? "checkmark" : "doc.on.doc")
                }
                .accessibilityLabel(copyAccessibilityLabel)
                .accessibilityValue(copied ? L("Copied") : "")
                .accessibilityHint(copyAccessibilityHint)

                if let onRetryWithDiagnostics {
                    Button {
                        onRetryWithDiagnostics()
                    } label: {
                        Label(L("Retry with diagnostics"), systemImage: "doc.text.magnifyingglass")
                    }
                    .accessibilityHint(
                        L("Retries this item with detailed logging. Nothing is sent automatically.")
                    )
                }

                Spacer()
                Button(L("Close"), action: onClose)
                    .keyboardShortcut(.cancelAction)
            }
        }
        .padding(18)
        .frame(width: 480)
        .background(Theme.wash)
    }

    private var hint: YtdlpErrorHint.Hint? {
        YtdlpErrorHint.hint(for: diagnosticsReport ?? message)
    }

    private var copyButtonTitle: String {
        if diagnosticsReport != nil {
            return copied ? L("Diagnostics copied") : L("Copy diagnostics")
        }
        return copied ? L("Copied") : L("Copy")
    }

    private var copyAccessibilityLabel: String {
        if diagnosticsReport != nil {
            return L("Copy diagnostics")
        }
        return L("Copy error")
    }

    private var copyAccessibilityHint: String {
        if diagnosticsReport != nil {
            return L("Copies a privacy-safe diagnostics report to the clipboard")
        }
        return L("Copies the full error message to the clipboard")
    }

    private func copyError() {
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(diagnosticsReport ?? message, forType: .string)
        copied = true
    }
}

enum FullDiskAccess {
    // swiftlint:disable:next force_unwrapping
    static let settingsURL = URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_AllFiles")!
}
