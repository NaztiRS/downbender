import SwiftUI
import DownbenderCore

struct QueueRow: View {
    let item: DownloadItem
    @Bindable var model: AppModel
    @State private var showingError = false
    @State private var choosing = false
    @State private var confirmingDelete = false
    @State private var deleteError: String?
    @State private var fileMissing = false
    @State private var tryingLatestFixes = false
    @State private var latestFixesError: String?

    var body: some View {
        HStack(spacing: 12) {
            primaryArea
            trailingButtons
        }
        .padding(.horizontal, 10)
        .padding(.vertical, 9)
        .background(
            RoundedRectangle(cornerRadius: 6, style: .continuous)
                .fill(Theme.surface)
        )
        .overlay(
            RoundedRectangle(cornerRadius: 6, style: .continuous)
                .strokeBorder(
                    isActive ? Theme.accent.opacity(0.72) : Theme.border,
                    lineWidth: 1
                )
        )
        .overlay(alignment: .leading) {
            Rectangle()
                .fill(stateColor)
                .frame(width: 2)
                .padding(.vertical, 5)
        }
        .contentShape(Rectangle())
        .sheet(isPresented: $choosing) {
            chooserSheet
        }
        .confirmationDialog(
            L("Delete “{0}” permanently?", item.title),
            isPresented: $confirmingDelete,
            titleVisibility: .visible
        ) {
            Button(L("Delete file"), role: .destructive) { deleteFile() }
            Button(L("Cancel"), role: .cancel) {}
        } message: {
            Text(L("The file will be removed from disk, bypassing the Trash."))
        }
        .alert(L("File not found"), isPresented: $fileMissing) {
            Button(L("Remove from list")) { model.remove(item) }
            Button(L("OK"), role: .cancel) {}
        } message: {
            Text(L("“{0}” is no longer on disk. It may have been moved or deleted.", item.title))
        }
        .alert(L("Couldn't change download engine"), isPresented: Binding(
            get: { latestFixesError != nil },
            set: { if !$0 { latestFixesError = nil } }
        )) {
            Button(L("OK"), role: .cancel) { latestFixesError = nil }
        } message: {
            Text(latestFixesError ?? L("Stable remains available."))
        }
        .contextMenu { contextMenuItems }
    }

    @ViewBuilder private var primaryArea: some View {
        Group {
            if hasPrimaryAction {
                Button(action: primaryAction) {
                    rowSummary
                }
                .buttonStyle(.plain)
                .help(primaryActionLabel)
                .accessibilityLabel(item.title)
                .accessibilityValue(accessibleStatusAndEngine)
                .accessibilityHint(primaryActionHint)
            } else {
                rowSummary
                    .accessibilityElement(children: .ignore)
                    .accessibilityLabel(item.title)
                    .accessibilityValue(accessibleStatusAndEngine)
            }
        }
        .modifier(DeliveredFileDragModifier(fileURL: draggableFileURL))
    }

    private var rowSummary: some View {
        HStack(spacing: 12) {
            thumbnail
                // Sheets on separate nodes (project pattern) avoid collisions with the row's other sheets.
                .sheet(isPresented: Binding(
                    get: { deleteError != nil },
                    set: { if !$0 { deleteError = nil } }
                )) {
                    ErrorDetailSheet(title: L("Couldn't delete"), message: deleteError ?? "", onClose: { deleteError = nil })
                }
            VStack(alignment: .leading, spacing: 5) {
                HStack(spacing: 8) {
                    Text(item.title)
                        .lineLimit(1)
                        .font(.body.weight(.semibold))
                        .foregroundStyle(Theme.textPrimary)
                    Spacer(minLength: 0)
                    if let format = item.format { formatChip(format) }
                }
                HStack(spacing: 6) {
                    Circle()
                        .fill(stateColor)
                        .frame(width: 6, height: 6)
                    Text(stateLabel)
                        .foregroundStyle(stateColor)
                    Spacer(minLength: 8)
                    Text(sourceLabel)
                        .foregroundStyle(Theme.muted)
                        .lineLimit(1)
                }
                .font(.system(size: 9, weight: .semibold, design: .monospaced))
                .tracking(0.35)
                if showsBar {
                    WaveProgress(
                        fraction: item.state == .probing || (item.state == .downloading && item.indeterminateProgress)
                            ? nil : barFraction,
                        pulsing: item.state == .merging,
                        dimmed: item.state == .paused,
                        updatesFrequently: item.state == .probing || item.state == .downloading
                    )
                }
                Text(statusLine)
                    .font(.system(size: 10, design: .monospaced))
                    .monospacedDigit()
                    .foregroundStyle(captionColor)
                    .textSelection(.enabled)
                    .lineLimit(1)
            }
            .frame(maxWidth: .infinity, alignment: .leading)
        }
        .contentShape(Rectangle())
    }

    @ViewBuilder private var chooserSheet: some View {
        switch item.source {
        case .media:
            if let probe = item.probe {
                FormatPanel(
                    probe: probe,
                    preferred: model.defaultQuality,
                    destination: $model.destination,
                    onConfirm: { format, includeSubtitles in
                        model.choose(format, includeSubtitles: includeSubtitles, for: item)
                        choosing = false
                    },
                    onCancel: { choosing = false },
                    onRemove: removeFromChooser
                )
            }
        case .directFile(let info):
            DirectConfirmPanel(
                title: item.title, info: info, isInsecureHTTP: model.isInsecureHTTP(item), destination: $model.destination,
                onDownload: {
                    if model.isInsecureHTTP(item) { model.confirmInsecureHTTP(item) }
                    model.confirmDirect(item); choosing = false
                },
                onCancel: { choosing = false }
            )
        case .ambiguous(let info):
            DetectionPanel(
                title: item.title, info: info, probe: item.probe, isInsecureHTTP: model.isInsecureHTTP(item),
                destination: $model.destination,
                onProcessMedia: { model.processAmbiguousAsMedia(item); choosing = false },
                onChooseFormat: { fmt in model.choose(fmt, for: item); choosing = false },
                onDownloadAsFile: {
                    if model.isInsecureHTTP(item) { model.confirmInsecureHTTP(item) }
                    model.downloadAmbiguousAsFile(item); choosing = false
                },
                onCancel: { choosing = false },
                onRemove: removeFromChooser
            )
        }
    }

    private func removeFromChooser() {
        choosing = false
        model.remove(item)
    }

    // MARK: - Thumbnail

    private var thumbnail: some View {
        Group {
            if let url = item.thumbnailURL {
                AsyncImage(url: url) { image in
                    image.resizable().scaledToFill()
                } placeholder: {
                    fallbackIcon
                }
                .frame(width: 76, height: 46)
                .clipShape(.rect(cornerRadius: 5))
            } else {
                fallbackIcon
            }
        }
        .overlay(RoundedRectangle(cornerRadius: 5, style: .continuous).strokeBorder(Theme.border))
        .overlay(alignment: .bottomTrailing) {
            if let seconds = item.probe?.durationSeconds, item.format?.isAudio != true {
                Text(durationLabel(seconds))
                    .font(.system(size: 9, weight: .semibold, design: .monospaced).monospacedDigit())
                    .foregroundStyle(.white)
                    .padding(.horizontal, 4).padding(.vertical, 1)
                    .background(Theme.canvas.opacity(0.88), in: .rect(cornerRadius: 3))
                    .padding(3)
            }
        }
    }

    private var fallbackIcon: some View {
        Image(systemName: fallbackSymbol)
            .font(.title3)
            .foregroundStyle(Theme.accent.opacity(0.82))
            .frame(width: 76, height: 46)
            .background(Theme.raised, in: .rect(cornerRadius: 5))
    }

    private var fallbackSymbol: String {
        switch item.source {
        case .media: item.format?.isAudio == true ? "music.note" : "film"
        case .directFile, .ambiguous: FileIcon.symbol(for: item.title)
        }
    }

    private func formatChip(_ format: DownloadFormat) -> some View {
        Text(format.label)
            .font(.system(size: 9, weight: .semibold, design: .monospaced))
            .foregroundStyle(Theme.textPrimary)
            .padding(.horizontal, 6).padding(.vertical, 2)
            .background(Theme.raised, in: .rect(cornerRadius: 4))
            .overlay(RoundedRectangle(cornerRadius: 4).strokeBorder(Theme.border))
    }

    // MARK: - Per-state buttons

    @ViewBuilder private var trailingButtons: some View {
        switch item.state {
        case .probing:
            iconButton("xmark.circle.fill", .tertiary, L("Discard")) { model.remove(item) }
        case .probeFailed(let msg):
            iconButton("arrow.clockwise.circle.fill", .secondary, L("Retry analysis")) { model.retryProbe(item) }
            engineRecoveryButton
            infoButton(message: msg, title: L("Analysis error"))
            iconButton("xmark.circle.fill", .tertiary, L("Remove from list")) { model.remove(item) }
        case .readyToChoose:
            Image(systemName: "chevron.right").foregroundStyle(.tertiary)
            iconButton("xmark.circle.fill", .tertiary, L("Remove from list")) { model.remove(item) }
        case .queued, .downloading:
            iconButton("pause.circle.fill", .secondary, L("Pause")) { model.queue.pause(item) }
            iconButton("xmark.circle.fill", .tertiary, L("Cancel")) { model.queue.cancel(item) }
        case .merging:
            iconButton("pause.circle.fill", .secondary, L("Pause")) { model.queue.pause(item) }
            iconButton("xmark.circle.fill", .tertiary, L("Cancel")) { model.queue.cancel(item) }
        case .paused:
            iconButton("play.circle.fill", .tint, L("Resume")) { model.queue.resume(item) }
            iconButton("xmark.circle.fill", .tertiary, L("Cancel")) { model.queue.cancel(item) }
        case .done:
            iconButton("xmark.circle.fill", .tertiary, L("Remove from list")) { model.remove(item) }
        case .failed(let msg):
            iconButton("arrow.clockwise.circle.fill", .secondary, L("Retry")) { model.queue.retry(item) }
            engineRecoveryButton
            infoButton(message: msg, title: L("Download error"))
            iconButton("xmark.circle.fill", .tertiary, L("Remove from list")) { model.remove(item) }
        case .cancelled:
            iconButton("arrow.clockwise.circle.fill", .secondary, L("Retry")) { model.queue.retry(item) }
            iconButton("xmark.circle.fill", .tertiary, L("Remove from list")) { model.remove(item) }
        }
    }

    private func iconButton<S: ShapeStyle>(_ symbol: String, _ style: S, _ help: String, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            Image(systemName: symbol)
                .font(.system(size: 13, weight: .semibold))
                .frame(width: 26, height: 26)
                .background(Theme.raised, in: .rect(cornerRadius: 4))
                .overlay {
                    RoundedRectangle(cornerRadius: 4)
                        .strokeBorder(Theme.border)
                }
        }
        .buttonStyle(.plain)
        .foregroundStyle(style)
        .help(help)
        .accessibilityLabel(help)
    }

    /// Shows the privacy-safe diagnostic report, selectable and copyable.
    private func infoButton(message: String, title: String) -> some View {
        Button { showingError = true } label: { Image(systemName: "info.circle").font(.title3) }
            .buttonStyle(.plain).foregroundStyle(.secondary)
            .help(L("Show error diagnostics"))
            .accessibilityLabel(L("Show error diagnostics"))
            .sheet(isPresented: $showingError) {
                ErrorDetailSheet(
                    title: title,
                    message: message,
                    onClose: { showingError = false },
                    engineRecoveryTitle: engineRecoveryTitle,
                    onEngineRecovery: engineRecoveryTitle == nil ? nil : {
                        showingError = false
                        performEngineRecovery()
                    },
                    diagnosticsReport: model.diagnosticsReport(for: item),
                    onRetryWithDiagnostics: model.canRetryWithDiagnostics(item) ? {
                        showingError = false
                        model.retryWithDiagnostics(item)
                    } : nil
                )
            }
    }

    @ViewBuilder private var engineRecoveryButton: some View {
        if tryingLatestFixes {
            ProgressView()
                .controlSize(.small)
                .frame(width: 26, height: 26)
                .accessibilityLabel(L("Installing latest fixes"))
        } else if model.canTryLatestFixes(for: item) {
            iconButton("sparkles", Theme.accent, L("Try latest fixes")) {
                performEngineRecovery()
            }
        } else if model.canRetryWithStable(item) {
            iconButton("arrow.uturn.backward.circle.fill", Theme.accent, L("Retry with stable")) {
                performEngineRecovery()
            }
        }
    }

    private var engineRecoveryTitle: String? {
        if model.canTryLatestFixes(for: item) { return L("Try latest fixes") }
        if model.canRetryWithStable(item) { return L("Retry with stable") }
        return nil
    }

    private func performEngineRecovery() {
        if model.canRetryWithStable(item) {
            model.retryWithStable(item)
            return
        }
        guard model.canTryLatestFixes(for: item), !tryingLatestFixes else { return }
        tryingLatestFixes = true
        Task { @MainActor in
            defer { tryingLatestFixes = false }
            do {
                try await model.retryWithLatestFixes(item)
            } catch {
                latestFixesError = error.localizedDescription
            }
        }
    }

    // MARK: - Context menu

    @ViewBuilder private var contextMenuItems: some View {
        switch item.state {
        case .probing:
            Button(L("Remove from list")) { model.remove(item) }
        case .probeFailed:
            Button(L("Retry analysis")) { model.retryProbe(item) }
            if let engineRecoveryTitle {
                Button(engineRecoveryTitle) { performEngineRecovery() }
            }
            Divider()
            Button(L("Copy diagnostics")) { copyDiagnostics() }
            if model.canRetryWithDiagnostics(item) {
                Button(L("Retry with diagnostics")) { performDiagnosticsRetry() }
            }
            Divider()
            Button(L("Remove from list")) { model.remove(item) }
        case .readyToChoose:
            Button(L("Choose quality…")) { choosing = true }
            Button(L("Remove from list")) { model.remove(item) }
        case .queued, .downloading:
            Button(L("Pause")) { model.queue.pause(item) }
            Button(L("Cancel")) { model.queue.cancel(item) }
        case .merging:
            Button(L("Pause")) { model.queue.pause(item) }
            Button(L("Cancel")) { model.queue.cancel(item) }
        case .paused:
            Button(L("Resume")) { model.queue.resume(item) }
            Button(L("Cancel")) { model.queue.cancel(item) }
        case .done:
            Button(L("Show in Finder")) { revealInFinder() }
            Button(L("Remove from list")) { model.remove(item) }
            Button(L("Delete file…"), role: .destructive) { confirmingDelete = true }
        case .failed:
            Button(L("Retry")) { model.queue.retry(item) }
            if let engineRecoveryTitle {
                Button(engineRecoveryTitle) { performEngineRecovery() }
            }
            Divider()
            Button(L("Copy diagnostics")) { copyDiagnostics() }
            if model.canRetryWithDiagnostics(item) {
                Button(L("Retry with diagnostics")) { performDiagnosticsRetry() }
            }
            Divider()
            Button(L("Remove from list")) { model.remove(item) }
        case .cancelled:
            Button(L("Retry")) { model.queue.retry(item) }
            Button(L("Remove from list")) { model.remove(item) }
        }
    }

    // MARK: - Actions

    private func primaryAction() {
        switch item.state {
        case .readyToChoose: choosing = true
        case .done: revealInFinder()
        default: break
        }
    }

    private func revealInFinder() {
        switch model.revealOutcome(for: item) {
        case .reveal(let url): NSWorkspace.shared.activateFileViewerSelecting([url])
        case .openFolder(let folder): NSWorkspace.shared.open(folder)
        case .missing: fileMissing = true
        }
    }

    private func deleteFile() {
        do { try model.deleteFile(of: item) }
        catch { deleteError = error.localizedDescription }
    }

    private func copyDiagnostics() {
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(model.diagnosticsReport(for: item), forType: .string)
    }

    private func performDiagnosticsRetry() {
        model.retryWithDiagnostics(item)
    }

    // MARK: - Presentation

    private var showsBar: Bool {
        switch item.state {
        case .probing, .queued, .downloading, .merging, .paused, .done: return true
        case .readyToChoose, .probeFailed, .failed, .cancelled: return false
        }
    }

    private var isActive: Bool {
        item.state == .downloading || item.state == .merging
    }

    private var stateLabel: String {
        switch item.state {
        case .probing: L("ANALYZING")
        case .probeFailed: L("ANALYSIS_ERROR")
        case .readyToChoose: L("AWAITING_INPUT")
        case .queued: L("QUEUED")
        case .downloading: L("ACTIVE")
        case .merging: L("FINALIZING")
        case .paused: L("PAUSED")
        case .done: L("DONE")
        case .failed: L("FAILED")
        case .cancelled: L("CANCELLED")
        }
    }

    private var stateColor: Color {
        switch item.state {
        case .probeFailed, .failed: Theme.danger
        case .paused: Theme.warning
        case .done: Theme.success
        case .cancelled: Theme.muted
        case .probing, .readyToChoose, .queued, .downloading, .merging: Theme.accent
        }
    }

    private var sourceLabel: String {
        let host = URL(string: item.url)?.host?
            .replacingOccurrences(of: "www.", with: "")
            .uppercased()
        let kind = switch item.source {
        case .media: L("MEDIA")
        case .directFile: L("DIRECT")
        case .ambiguous: L("DETECT")
        }
        let engine: String? = switch item.source {
        case .media: item.lastEngineChannel?.displayName.uppercased()
        case .directFile, .ambiguous: nil
        }
        return [host, kind, engine].compactMap { $0 }.joined(separator: " / ")
    }

    private var hasPrimaryAction: Bool {
        item.state == .readyToChoose || item.state == .done
    }

    private var primaryActionLabel: String {
        switch item.state {
        case .readyToChoose:
            switch item.source {
            case .media: L("Choose quality")
            case .directFile: L("Review download")
            case .ambiguous: L("Choose download method")
            }
        case .done: L("Show in Finder")
        default: ""
        }
    }

    private var primaryActionHint: String {
        switch item.state {
        case .readyToChoose: L("Opens the download options")
        case .done: L("Reveals the downloaded file in Finder")
        default: ""
        }
    }

    private var accessibilityStatus: String {
        switch item.state {
        case .readyToChoose:
            switch item.source {
            case .media: return L("Awaiting quality selection")
            case .directFile: return L("Awaiting download review")
            case .ambiguous: return L("Awaiting download method")
            }
        case .downloading where item.indeterminateProgress:
            return L("Downloading, progress unknown")
        default:
            return statusLine
        }
    }

    private var accessibleStatusAndEngine: String {
        guard item.source == .media, let channel = item.lastEngineChannel else {
            return accessibilityStatus
        }
        return L("{0}. Engine: {1}", accessibilityStatus, channel.displayName)
    }

    private var draggableFileURL: URL? {
        guard item.state == .done, let url = item.deliveredFileURL,
              FileManager.default.fileExists(atPath: url.path)
        else { return nil }
        return url
    }

    private var barFraction: Double? {
        switch item.state {
        case .done: return 1
        default: return item.fraction
        }
    }

    /// yt-dlp prepends walls of WARNINGs to the real error: surface the definitive "ERROR:" line.
    private func compactError(_ message: String) -> String {
        if let hint = YtdlpErrorHint.friendly(message) { return hint }
        let lines = message.split(separator: "\n")
            .map { $0.trimmingCharacters(in: .whitespaces) }
            .filter { !$0.isEmpty }
        return lines.last(where: { $0.hasPrefix("ERROR") }) ?? lines.first ?? message
    }

    private func durationLabel(_ seconds: Double) -> String {
        let s = Int(seconds.rounded())
        let (h, m, sec) = (s / 3600, (s % 3600) / 60, s % 60)
        return h > 0 ? String(format: "%d:%02d:%02d", h, m, sec) : String(format: "%d:%02d", m, sec)
    }

    private var statusLine: String {
        switch item.state {
        case .probing: return L("Analyzing…")
        case .probeFailed(let m): return L("Analysis error: {0}", compactError(m))
        case .readyToChoose:
            switch item.source {
            case .media: return L("Click to choose quality")
            case .directFile: return L("Click to review and download")
            case .ambiguous: return L("Click to choose how to download")
            }
        case .queued: return L("Queued")
        case .downloading:
            let pct = "\(Int(item.fraction * 100))%"
            return ([pct] + [item.speedText, item.etaText].filter { !$0.isEmpty }).joined(separator: " · ")
        case .merging: return L("Finalizing…")
        case .paused: return L("Paused · {0}%", Int(item.fraction * 100))
        case .done:
            if item.deliveredMismatch { return item.deliveredNote }
            return L("Done") + (item.deliveredNote.isEmpty ? "" : " · \(item.deliveredNote)")
        case .failed(let m): return L("Error: {0}", compactError(m))
        case .cancelled: return L("Cancelled")
        }
    }

    private var captionColor: Color {
        switch item.state {
        case .probeFailed, .failed: return Theme.danger
        case .readyToChoose: return Theme.accent
        case .paused: return Theme.warning
        case .done where item.deliveredMismatch: return Theme.warning
        case .done: return Theme.success
        default: return Theme.muted
        }
    }

}

private struct DeliveredFileDragModifier: ViewModifier {
    let fileURL: URL?

    @ViewBuilder
    func body(content: Content) -> some View {
        if let fileURL {
            content.draggable(fileURL)
        } else {
            content
        }
    }
}
