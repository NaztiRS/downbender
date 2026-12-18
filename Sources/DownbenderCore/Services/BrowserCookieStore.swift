import Foundation

/// Whether yt-dlp's `--cookies-from-browser` would find a browser's cookie database on macOS.
/// Mirrors the places yt-dlp's cookies.py looks, below ~/Library/Application Support.
public enum BrowserCookieStore {
    public static func hasCookies(
        _ browser: BrowserKind,
        applicationSupport: URL,
        fileManager: FileManager = .default
    ) -> Bool {
        switch browser {
        // Safari keeps its cookies in a protected container: even looking could ask the user
        // for access, and Safari always has them, so it is never checked.
        case .safari:
            return true
        case .firefox:
            let profiles = applicationSupport.appendingPathComponent("Firefox/Profiles")
            return subfolders(of: profiles, fileManager).contains {
                fileManager.fileExists(atPath: $0.appendingPathComponent("cookies.sqlite").path)
            }
        case .chrome, .brave, .edge, .chromium:
            let root = applicationSupport.appendingPathComponent(chromiumFolder(browser))
            return subfolders(of: root, fileManager).contains { profile in
                ["Cookies", "Network/Cookies"].contains {
                    fileManager.fileExists(atPath: profile.appendingPathComponent($0).path)
                }
            }
        }
    }

    private static func chromiumFolder(_ browser: BrowserKind) -> String {
        switch browser {
        case .brave: "BraveSoftware/Brave-Browser"
        case .edge: "Microsoft Edge"
        case .chromium: "Chromium"
        default: "Google/Chrome"
        }
    }

    private static func subfolders(of folder: URL, _ fileManager: FileManager) -> [URL] {
        (try? fileManager.contentsOfDirectory(at: folder, includingPropertiesForKeys: nil)) ?? []
    }
}
