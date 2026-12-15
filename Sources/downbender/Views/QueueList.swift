import SwiftUI
import DownbenderCore

struct QueueList: View {
    @Bindable var model: AppModel
    @State private var confirmingCancelAll = false
    @State private var selectedFilters: Set<QueueFilter> = []
    @State private var retryingAllChannel: YtdlpEngineChannel?
    @State private var bulkRetryError: String?

    var body: some View {
        Group {
            if model.queue.items.isEmpty {
                emptyState
            } else {
                GeometryReader { proxy in
                    if proxy.size.width >= 780 {
                        HStack(spacing: 0) {
                            summaryRail
                                .frame(width: 164)
                            Rectangle()
                                .fill(Theme.border)
                                .frame(width: 1)
                            queueColumn(showsCompactSummary: false)
                        }
                    } else {
                        queueColumn(showsCompactSummary: true)
                    }
                }
            }
        }
        .confirmationDialog(
            cancelAllTitle,
            isPresented: $confirmingCancelAll,
            titleVisibility: .visible
        ) {
            Button(cancelAllButtonTitle, role: .destructive) {
                model.queue.cancelAll()
            }
            .disabled(model.queue.cancellableCount == 0)
            Button(L("Keep downloads"), role: .cancel) {}
        } message: {
            Text(L("Queued, downloading, finalizing, and paused downloads will be marked Cancelled. Partial progress may be lost. Finished files won’t be deleted."))
        }
        .alert(
            L("Couldn’t retry failed downloads"),
            isPresented: Binding(
                get: { bulkRetryError != nil },
                set: { if !$0 { bulkRetryError = nil } }
            )
        ) {
            Button(L("OK")) { bulkRetryError = nil }
        } message: {
            Text(bulkRetryError ?? L("Unknown error"))
        }
    }

    private func queueColumn(showsCompactSummary: Bool) -> some View {
        VStack(spacing: 0) {
            if showsCompactSummary {
                compactSummaryBar
                Rectangle().fill(Theme.border).frame(height: 1)
            }
            if showsQueueBar {
                queueActionsBar
                Rectangle().fill(Theme.border).frame(height: 1)
            }
            queueHeader
            Rectangle().fill(Theme.border).frame(height: 1)
            if visibleItems.isEmpty, !selectedFilters.isEmpty {
                filteredEmptyState
            } else {
                List {
                    ForEach(visibleItems) { item in
                        QueueRow(item: item, model: model)
                            .moveDisabled(!selectedFilters.isEmpty || !model.queue.canReorder(item))
                            .listRowInsets(EdgeInsets(top: 3, leading: 12, bottom: 3, trailing: 12))
                            .listRowSeparator(.hidden)
                            .listRowBackground(Color.clear)
                    }
                    .onMove { source, destination in
                        guard selectedFilters.isEmpty else { return }
                        model.queue.move(fromOffsets: source, toOffset: destination)
                    }
                }
                .listStyle(.plain)
                .scrollContentBackground(.hidden)
            }
        }
    }

    private var queueHeader: some View {
        HStack {
            Text(L("ITEM / STATUS / TRANSFER"))
            Spacer()
            Text(L("ACTIONS"))
        }
        .font(.system(size: 9, weight: .medium, design: .monospaced))
        .tracking(0.8)
        .foregroundStyle(Theme.muted)
        .padding(.horizontal, 16)
        .padding(.vertical, 9)
        .background(Theme.canvas)
        .accessibilityHidden(true)
    }

    private var compactSummaryBar: some View {
        VStack(alignment: .leading, spacing: 7) {
            filterHeader
            HStack(spacing: 8) {
                Text(L("QUEUE {0}", twoDigit(summary.totalCount)))
                    .foregroundStyle(Theme.textPrimary)
                Spacer(minLength: 4)
                compactFilter(L("ACTIVE"), value: summary.activeCount, color: Theme.accent, filter: .active)
                compactFilter(L("PAUSED"), value: summary.pausedCount, color: Theme.warning, filter: .paused)
                compactFilter(L("DONE"), value: summary.completedCount, color: Theme.success, filter: .complete)
                compactFilter(L("FAILED"), value: summary.failedCount, color: Theme.danger, filter: .failed)
            }
        }
        .font(.system(size: 9, weight: .medium, design: .monospaced))
        .tracking(0.5)
        .padding(.horizontal, 16)
        .padding(.vertical, 9)
        .background(Theme.surface)
    }

    private func compactFilter(
        _ label: String,
        value: Int,
        color: Color,
        filter: QueueFilter
    ) -> some View {
        QueueFilterButton(
            label: label,
            value: value,
            color: color,
            selected: selectedFilters.contains(filter),
            layout: .compact,
            action: { toggle(filter) }
        )
    }

    private var summaryRail: some View {
        VStack(alignment: .leading, spacing: 0) {
            Text(L("TRANSFER STATE"))
                .font(.system(size: 9, weight: .medium, design: .monospaced))
                .tracking(0.8)
                .foregroundStyle(Theme.muted)

            Text(twoDigit(summary.totalCount))
                .font(.system(size: 48, weight: .light, design: .monospaced))
                .monospacedDigit()
                .foregroundStyle(Theme.textPrimary)
                .padding(.top, 18)

            Text(summary.totalCount == 1 ? L("job total") : L("jobs total"))
                .font(.system(size: 9, design: .monospaced))
                .foregroundStyle(Theme.muted)
                .padding(.top, 2)

            filterHeader
                .padding(.top, 24)

            VStack(spacing: 0) {
                railFilter(L("ACTIVE"), value: summary.activeCount, color: Theme.accent, filter: .active)
                railFilter(L("PAUSED"), value: summary.pausedCount, color: Theme.warning, filter: .paused)
                railFilter(L("COMPLETE"), value: summary.completedCount, color: Theme.success, filter: .complete)
                railFilter(L("FAILED"), value: summary.failedCount, color: Theme.danger, filter: .failed)
            }
            .padding(.top, 7)

            Spacer(minLength: 18)

            Text(L("OUTPUT"))
                .font(.system(size: 9, weight: .medium, design: .monospaced))
                .tracking(0.8)
                .foregroundStyle(Theme.muted)
            Text(outputLabel)
                .font(.system(size: 10, weight: .semibold, design: .monospaced))
                .foregroundStyle(Theme.accent)
                .lineLimit(2)
                .truncationMode(.middle)
                .padding(.top, 7)
        }
        .padding(.horizontal, 16)
        .padding(.vertical, 18)
        .frame(maxHeight: .infinity, alignment: .topLeading)
        .background(Theme.canvas)
    }

    private func railFilter(
        _ label: String,
        value: Int,
        color: Color,
        filter: QueueFilter
    ) -> some View {
        QueueFilterButton(
            label: label,
            value: value,
            color: color,
            selected: selectedFilters.contains(filter),
            layout: .rail,
            action: { toggle(filter) }
        )
    }

    private var filterHeader: some View {
        HStack {
            Text(L("FILTERS"))
                .font(.system(size: 9, weight: .medium, design: .monospaced))
                .tracking(0.8)
                .foregroundStyle(Theme.muted)
            Spacer()
            if !selectedFilters.isEmpty {
                Button(L("RESET")) { selectedFilters.removeAll() }
                    .buttonStyle(.plain)
                    .font(.system(size: 8, weight: .bold, design: .monospaced))
                    .foregroundStyle(Theme.accent)
                    .accessibilityLabel(L("Clear queue filters"))
            }
        }
    }

    private var summary: QueueActivitySummary {
        QueueActivitySummary(items: model.queue.items)
    }

    private var visibleItems: [DownloadItem] {
        filteredQueueItems(model.queue.items, filters: selectedFilters)
    }

    private var outputLabel: String {
        let path = model.destination.path
        let home = FileManager.default.homeDirectoryForCurrentUser.path
        guard path.hasPrefix(home) else { return path }
        return "~" + path.dropFirst(home.count)
    }

    private func twoDigit(_ value: Int) -> String {
        String(format: "%02d", value)
    }

    private var showsQueueBar: Bool {
        model.hasVisibleQueueActions
    }

    private var queueActionsBar: some View {
        VStack(spacing: 8) {
            if model.queue.cancellableCount > 0 {
                HStack(spacing: 14) {
                    Button {
                        model.queue.pauseAllActive()
                    } label: {
                        Label(L("Pause all"), systemImage: "pause.circle.fill")
                    }
                    .disabled(model.queue.pausableCount == 0)
                    .opacity(model.queue.pausableCount == 0 ? 0.45 : 1)
                    .help(batchHelp(.pause, count: model.queue.pausableCount))
                    .accessibilityLabel(L("Pause all downloads"))
                    .accessibilityHint(batchHelp(.pause, count: model.queue.pausableCount))

                    Button {
                        model.queue.resumeAllPaused()
                    } label: {
                        Label(L("Resume all"), systemImage: "play.circle.fill")
                    }
                    .disabled(model.queue.resumableCount == 0)
                    .opacity(model.queue.resumableCount == 0 ? 0.45 : 1)
                    .help(batchHelp(.resume, count: model.queue.resumableCount))
                    .accessibilityLabel(L("Resume all downloads"))
                    .accessibilityHint(batchHelp(.resume, count: model.queue.resumableCount))

                    Button {
                        confirmingCancelAll = true
                    } label: {
                        Label(L("Cancel all…"), systemImage: "xmark.circle.fill")
                    }
                    .foregroundStyle(Theme.danger)
                    .help(batchHelp(.cancel, count: model.queue.cancellableCount))
                    .accessibilityLabel(L("Cancel all downloads"))
                    .accessibilityHint(batchHelp(.cancel, count: model.queue.cancellableCount))

                    Spacer()
                }
            }

            if model.retryableFailedCount > 0 || model.queue.hasSettledItems {
                HStack(spacing: 8) {
                    Spacer()
                    if model.retryableFailedCount > 0 {
                        retryAllButton(channel: .stable)
                        retryAllButton(channel: .nightly)
                    }
                    if model.queue.hasSettledItems {
                        Button {
                            model.queue.clearSettled()
                        } label: {
                            Label(L("Clear finished"), systemImage: "trash")
                        }
                        .buttonStyle(QueueBatchActionButtonStyle(color: Theme.warning))
                        .disabled(retryingAllChannel != nil)
                        .help(L("Remove finished, failed and cancelled downloads from the list; downloaded files are kept"))
                    }
                }
            }
        }
        .buttonStyle(.plain)
        .font(.system(size: 10, weight: .semibold, design: .monospaced))
        .foregroundStyle(Theme.textPrimary)
        .padding(.horizontal, 16)
        .padding(.vertical, 9)
        .background(Theme.surface)
    }

    private func retryAllButton(channel: YtdlpEngineChannel) -> some View {
        let isWorking = retryingAllChannel == channel
        let color = channel == .stable ? Theme.accent : Theme.nightly
        let symbol = channel == .stable ? "arrow.clockwise" : "sparkles"
        return Button {
            retryAllFailed(using: channel)
        } label: {
            HStack(spacing: 6) {
                if isWorking {
                    ProgressView().controlSize(.small).tint(color)
                } else {
                    Image(systemName: symbol)
                }
                Text(L("Retry failed · {0}", channel.displayName))
            }
        }
        .buttonStyle(QueueBatchActionButtonStyle(color: color))
        .disabled(retryingAllChannel != nil)
        .help(model.retryableFailedCount == 1
            ? L("Retry 1 failed yt-dlp operation with {0}", channel.displayName)
            : L("Retry {0} failed yt-dlp operations with {1}", model.retryableFailedCount, channel.displayName))
    }

    private func retryAllFailed(using channel: YtdlpEngineChannel) {
        guard retryingAllChannel == nil else { return }
        retryingAllChannel = channel
        Task { @MainActor in
            defer { retryingAllChannel = nil }
            do {
                try await model.retryAllFailed(using: channel)
            } catch {
                bulkRetryError = error.localizedDescription
            }
        }
    }

    private func toggle(_ filter: QueueFilter) {
        if selectedFilters.contains(filter) {
            selectedFilters.remove(filter)
        } else {
            selectedFilters.insert(filter)
        }
    }

    private var cancelAllTitle: String {
        let count = model.queue.cancellableCount
        return count == 1 ? L("Cancel 1 download?") : L("Cancel {0} downloads?", count)
    }

    private var cancelAllButtonTitle: String {
        model.queue.cancellableCount == 1 ? L("Cancel download") : L("Cancel downloads")
    }

    private enum BatchAction { case pause, resume, cancel }

    private func batchHelp(_ action: BatchAction, count: Int) -> String {
        switch (action, count) {
        case (.pause, 0): L("No downloads to pause")
        case (.pause, 1): L("Pause 1 download")
        case (.pause, _): L("Pause {0} downloads", count)
        case (.resume, 0): L("No downloads to resume")
        case (.resume, 1): L("Resume 1 download")
        case (.resume, _): L("Resume {0} downloads", count)
        case (.cancel, 0): L("No downloads to cancel")
        case (.cancel, 1): L("Cancel 1 download")
        case (.cancel, _): L("Cancel {0} downloads", count)
        }
    }

    private var emptyState: some View {
        VStack(spacing: 20) {
            BendingMark()
            VStack(spacing: 6) {
                Text(L("QUEUE_EMPTY"))
                    .font(.system(size: 9, weight: .medium, design: .monospaced))
                    .tracking(1)
                    .foregroundStyle(Theme.accent)
                Text(L("Nothing here yet"))
                    .font(.title3.weight(.semibold))
                    .foregroundStyle(Theme.textPrimary)
                Text(L("Paste a video link to download it."))
                    .font(.callout)
                    .foregroundStyle(Theme.muted)
            }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
    }

    private var filteredEmptyState: some View {
        VStack(spacing: 10) {
            Image(systemName: "line.3.horizontal.decrease.circle")
                .font(.system(size: 24, weight: .light))
                .foregroundStyle(Theme.muted)
            Text(L("No items match these filters"))
                .font(.system(size: 11, weight: .semibold, design: .monospaced))
                .foregroundStyle(Theme.textPrimary)
            Button(L("Reset filters")) { selectedFilters.removeAll() }
                .buttonStyle(.plain)
                .font(.system(size: 10, weight: .semibold, design: .monospaced))
                .foregroundStyle(Theme.accent)
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
    }
}

struct QueueFilterButton: View {
    enum Layout {
        case compact
        case rail
    }

    let label: String
    let value: Int
    let color: Color
    let selected: Bool
    let layout: Layout
    let action: () -> Void

    var body: some View {
        Button(action: action) {
            switch layout {
            case .compact:
                compactLabel
            case .rail:
                railLabel
            }
        }
        .buttonStyle(.plain)
        .accessibilityElement(children: .ignore)
        .accessibilityLabel(label.capitalized + ": " + String(value))
        .accessibilityValue(selected ? L("Selected") : L("Not selected"))
        .accessibilityHint(L("Toggle this queue filter"))
    }

    private var compactLabel: some View {
        HStack(spacing: 4) {
            Image(systemName: selected ? "checkmark.circle.fill" : "circle.fill")
                .font(.system(size: selected ? 8 : 5, weight: .bold))
                .foregroundStyle(color)
                .frame(width: 8)
            Text(verbatim: "\(label) \(twoDigitValue)")
                .foregroundStyle(selected ? Theme.textPrimary : Theme.muted)
        }
        .padding(.horizontal, 6)
        .padding(.vertical, 5)
        .frame(minHeight: 24)
        .contentShape(Rectangle())
        .background(selected ? color.opacity(0.16) : Color.clear)
        .overlay { border }
    }

    private var railLabel: some View {
        HStack {
            HStack(spacing: 6) {
                Image(systemName: selected ? "checkmark.circle.fill" : "circle.fill")
                    .font(.system(size: selected ? 9 : 5, weight: .bold))
                    .foregroundStyle(color)
                    .frame(width: 9)
                Text(label)
            }
            Spacer()
            Text(twoDigitValue)
                .foregroundStyle(selected ? Theme.textPrimary : Theme.muted)
        }
        .font(.system(size: 9, weight: .medium, design: .monospaced))
        .foregroundStyle(selected ? color : Theme.muted)
        .padding(.horizontal, 7)
        .padding(.vertical, 9)
        .frame(maxWidth: .infinity, minHeight: 32)
        .contentShape(Rectangle())
        .background(selected ? color.opacity(0.14) : Color.clear)
        .overlay { border }
    }

    private var border: some View {
        RoundedRectangle(cornerRadius: 4)
            .strokeBorder(selected ? color.opacity(0.85) : Theme.border)
            .allowsHitTesting(false)
    }

    private var twoDigitValue: String {
        String(format: "%02d", value)
    }
}

private struct QueueBatchActionButtonStyle: ButtonStyle {
    let color: Color
    @Environment(\.isEnabled) private var isEnabled

    func makeBody(configuration: Configuration) -> some View {
        configuration.label
            .font(.system(size: 9, weight: .bold, design: .monospaced))
            .foregroundStyle(color)
            .padding(.horizontal, 9)
            .padding(.vertical, 6)
            .background(color.opacity(configuration.isPressed ? 0.22 : 0.11))
            .overlay {
                RoundedRectangle(cornerRadius: 4)
                    .strokeBorder(color.opacity(configuration.isPressed ? 1 : 0.7))
            }
            .opacity(isEnabled ? 1 : 0.38)
    }
}

private struct BendingMark: View {
    var body: some View {
        AnimatedBendingMark()
    }
}

/// The original empty-state animation and all of its original visual constants.
private struct AnimatedBendingMark: View {
    @State private var animate = false

    var body: some View {
        ZStack {
            // Soft halo pooled under the icon.
            Circle()
                .fill(Theme.avatarGlow.opacity(0.16))
                .frame(width: 190, height: 190)
                .blur(radius: 40)

            // Emanating currents: blurred, low-opacity rings that expand and fade.
            ForEach(0..<4, id: \.self) { i in
                Circle()
                    .strokeBorder(Theme.avatarGlow.opacity(0.28), lineWidth: 2)
                    .frame(width: 150, height: 150)
                    .blur(radius: 2.5)
                    .scaleEffect(animate ? 2.1 : 0.8)
                    .opacity(animate ? 0 : 0.5)
                    .animation(
                        .easeOut(duration: 4.4).repeatForever(autoreverses: false).delay(Double(i) * 1.1),
                        value: animate
                    )
            }
            iconOrb
                .frame(width: 146, height: 146)
                .shadow(color: Theme.avatarGlow.opacity(0.4), radius: 24)
                .offset(y: animate ? -5 : 5)
                .animation(
                    .easeInOut(duration: 3.2).repeatForever(autoreverses: true),
                    value: animate
                )
        }
        .frame(height: 210)
        .onAppear { animate = true }
    }

    /// Falls back to a drawn orb when the bundled PNG is missing (e.g. plain `swift run`).
    @ViewBuilder private var iconOrb: some View {
        if let url = Bundle.main.url(forResource: "AppIcon", withExtension: "png"),
           let img = NSImage(contentsOf: url) {
            Image(nsImage: img).resizable()
        } else {
            ZStack {
                Circle().fill(RadialGradient(
                    colors: [Color(hex: 0x18446F), Color(hex: 0x060E1A)],
                    center: .init(x: 0.4, y: 0.35), startRadius: 4, endRadius: 70))
                Image(systemName: "arrow.down")
                    .font(.system(size: 40, weight: .bold))
                    .foregroundStyle(Theme.avatarWave)
            }
        }
    }
}
