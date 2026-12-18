import Foundation
import Testing
@testable import DownbenderCore

/// A fake ~/Library/Application Support with the given files, removed afterwards.
private func applicationSupport(with files: [String], _ check: (URL) throws -> Void) throws {
    let fm = FileManager.default
    let root = fm.temporaryDirectory.appendingPathComponent("cookie-store-\(UUID().uuidString)")
    defer { try? fm.removeItem(at: root) }
    for file in files {
        let url = root.appendingPathComponent(file)
        try fm.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
        #expect(fm.createFile(atPath: url.path, contents: Data()))
    }
    try fm.createDirectory(at: root, withIntermediateDirectories: true)
    try check(root)
}

@Test func chromiumCookiesAreFoundInAnyProfile() throws {
    try applicationSupport(with: [
        "Google/Chrome/Local State",
        "Google/Chrome/Profile 2/Cookies",
        "BraveSoftware/Brave-Browser/Default/Network/Cookies",
    ]) { support in
        #expect(BrowserCookieStore.hasCookies(.chrome, applicationSupport: support))
        #expect(BrowserCookieStore.hasCookies(.brave, applicationSupport: support))
    }
}

@Test func installedButUnusedChromiumBrowserHasNoCookies() throws {
    try applicationSupport(with: [
        "Google/Chrome/Local State",
        "Google/Chrome/Default/Preferences",
    ]) { support in
        #expect(!BrowserCookieStore.hasCookies(.chrome, applicationSupport: support))
        #expect(!BrowserCookieStore.hasCookies(.edge, applicationSupport: support))
        #expect(!BrowserCookieStore.hasCookies(.chromium, applicationSupport: support))
    }
}

@Test func firefoxCookiesAreFoundWhereYtdlpLooks() throws {
    try applicationSupport(with: ["Firefox/Profiles/abc.default-release/cookies.sqlite"]) { support in
        #expect(BrowserCookieStore.hasCookies(.firefox, applicationSupport: support))
    }
    try applicationSupport(with: ["Firefox/Profiles/abc.default-release/prefs.js"]) { support in
        #expect(!BrowserCookieStore.hasCookies(.firefox, applicationSupport: support))
    }
}

@Test func safariIsNeverCheckedBecauseItsCookiesAreProtected() throws {
    try applicationSupport(with: []) { support in
        #expect(BrowserCookieStore.hasCookies(.safari, applicationSupport: support))
    }
}
