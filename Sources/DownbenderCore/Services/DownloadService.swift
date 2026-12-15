import Foundation

public enum DownloadError: Error, Equatable {
    case ytdlpFailed(YtdlpFailureDetails)
    case stalled
}

extension DownloadError: LocalizedError {
    public var errorDescription: String? {
        switch self {
        case .ytdlpFailed(let details):
            return details.summary
        case .stalled:
            return L("The download stalled — no data arrived for a while.")
        }
    }
}

public struct DownloadService: Sendable {
    let runner: ProcessRunning
    let ytdlpURL: URL
    let ffmpegDirectory: URL
    let denoURL: URL?

    public init(
        runner: ProcessRunning,
        ytdlpURL: URL,
        ffmpegDirectory: URL,
        denoURL: URL? = nil
    ) {
        self.runner = runner
        self.ytdlpURL = ytdlpURL
        self.ffmpegDirectory = ffmpegDirectory
        self.denoURL = denoURL
    }

    private static let deliveredPathPrefix = "DBPATH "
    /// Emitted once per file yt-dlp starts; delimits the unified-progress phases (video → audio).
    private static let destinationMarker = "[download] Destination:"
    /// Local FFmpeg work may be silent for minutes and must never trip the network watchdog.
    private static let postprocessingMarkers = [
        "[Merger]",
        "[VideoRemuxer]",
        "[ExtractAudio]",
        "[EmbedSubtitle]",
    ]

    @discardableResult
    public func download(
        url: String,
        format: DownloadFormat,
        destination: URL,
        tmpDirectory: URL,
        useTVClient: Bool = false,
        cookiesBrowser: String? = nil,
        fileNameTemplate: String = FileNameTemplate.defaultValue,
        includeSubtitles: Bool = false,
        detailedDiagnostics: Bool = false,
        useOriginalCodecMKV: Bool = false,
        expectedTotalBytes: Int64? = nil,
        stallTimeout: Duration = .seconds(120),
        onProgress: @Sendable @escaping (DownloadProgress) -> Void,
        onMerging: @Sendable @escaping () -> Void = {}
    ) async throws -> URL? {
        let args = DownloadArgsBuilder.arguments(
            url: url, format: format, destination: destination,
            tmpDirectory: tmpDirectory, ffmpegDirectory: ffmpegDirectory,
            denoURL: denoURL, cookiesBrowser: cookiesBrowser,
            fileNameTemplate: fileNameTemplate,
            includeSubtitles: includeSubtitles,
            detailedDiagnostics: detailedDiagnostics,
            useTVClient: useTVClient,
            useOriginalCodecMKV: useOriginalCodecMKV
        )
        // bv*+ba downloads 2 files, audio-only 1; the tracker fuses the phases into one monotonic bar.
        let tracker = UnifiedProgressTracker(
            expectedTotalBytes: expectedTotalBytes,
            expectedPhases: format.isAudio ? 1 : 2
        )
        let deliveredPath = Accumulator()
        let monitor = ActivityMonitor()
        let result = try await withThrowingTaskGroup(of: ProcessResult?.self) { group in
            group.addTask { [runner, ytdlpURL] in
                try await runner.run(executableURL: ytdlpURL, arguments: args) { line in
                    monitor.touch()
                    if let plan = DownloadProgressPlanParser.parse(line: line) {
                        tracker.configure(with: plan)
                    } else if let p = ProgressParser.parse(line: line) {
                        monitor.arm()
                        onProgress(tracker.unified(p))
                    } else if line.contains(Self.destinationMarker) {
                        monitor.arm()
                        tracker.beginPhase()
                    }
                    // Coupled to yt-dlp's postprocessor labels. Remuxing is especially important:
                    // a large progressive fallback can be silent long enough to trip the watchdog.
                    else if Self.isPostprocessing(line) {
                        monitor.disarm()
                        onMerging()
                    } else if line.hasPrefix(Self.deliveredPathPrefix) {
                        deliveredPath.append(String(line.dropFirst(Self.deliveredPathPrefix.count)))
                    }
                }
            }
            group.addTask {
                let tick = min(stallTimeout / 4, .seconds(5))
                while true {
                    try await Task.sleep(for: tick)
                    if monitor.isStalled(after: stallTimeout) { return nil }
                }
            }
            defer { group.cancelAll() }
            // First child to finish wins: the runner returns a result, the watchdog returns nil.
            guard let result = try await group.next()! else { throw DownloadError.stalled }
            return result
        }
        guard result.exitCode == 0 else {
            throw DownloadError.ytdlpFailed(YtdlpFailureDetails(result: result))
        }
        let path = deliveredPath.text.trimmingCharacters(in: .whitespacesAndNewlines)
        return path.isEmpty ? nil : URL(fileURLWithPath: path)
    }

    private static func isPostprocessing(_ line: String) -> Bool {
        postprocessingMarkers.contains(where: line.contains)
            || line.contains("Merging formats")
            || line.contains("Remuxing video")
    }
}

/// Tracks stdout liveness for the stall watchdog. Armed only during download phases —
/// merge/postprocessing is local CPU work that may be legitimately silent.
final class ActivityMonitor: @unchecked Sendable {
    private let lock = NSLock()
    private var lastActivity = ContinuousClock.now
    private var armed = false

    func touch() { lock.lock(); lastActivity = .now; lock.unlock() }
    func arm() { lock.lock(); armed = true; lastActivity = .now; lock.unlock() }
    func disarm() { lock.lock(); armed = false; lock.unlock() }
    func isStalled(after timeout: Duration) -> Bool {
        lock.lock(); defer { lock.unlock() }
        return armed && ContinuousClock.now - lastActivity > timeout
    }
}
