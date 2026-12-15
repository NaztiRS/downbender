import DownbenderCore
import SwiftUI

struct ConfirmPrompt: View {
    let url: String
    var onAccept: () -> Void
    var onDismiss: () -> Void

    private var isFile: Bool { DetectionService.classify(url) == .directFile }

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            Label(isFile ? L("File link detected") : L("Video link detected"),
                  systemImage: isFile ? "arrow.down.doc" : "link.badge.plus")
                .font(.headline)
                .foregroundStyle(Theme.accent)
            Text(url).font(.caption).foregroundStyle(.secondary).lineLimit(1)
            HStack {
                Spacer()
                Button(L("Ignore"), action: onDismiss)
                    .keyboardShortcut(.cancelAction)
                Button(L("Download"), action: onAccept)
                    .buttonStyle(WaveButtonStyle())
                    .keyboardShortcut(.defaultAction)
            }
        }
        .padding(18).frame(width: 360)
        .background(Theme.wash)
    }
}
