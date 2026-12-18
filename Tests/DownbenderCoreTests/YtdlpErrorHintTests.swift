import Testing
@testable import DownbenderCore

@Test func friendlyMapsYouTubeBotGateToCookiesHint() {
    let raw = "ERROR: [youtube] jVRcI47Hhp0: Sign in to confirm you're not a bot. Use --cookies-from-browser or --cookies for the authentication."
    let hint = YtdlpErrorHint.friendly(raw)
    #expect(hint?.contains("Browser cookies") == true)
    #expect(hint?.contains("Open Settings") == false)
}

@Test func botGateHintCarriesAnOpenSettingsAction() {
    let raw = "ERROR: Sign in to confirm you're not a bot. Use --cookies-from-browser."
    let hint = YtdlpErrorHint.hint(for: raw)
    #expect(hint?.suggestedAction == .openSettings)
    #expect(hint?.message.contains("Browser cookies") == true)
}

@Test func friendlyReturnsNilForUnrelatedErrors() {
    #expect(YtdlpErrorHint.friendly("ERROR: Unsupported URL: https://example.com/") == nil)
    #expect(YtdlpErrorHint.friendly("") == nil)
    #expect(YtdlpErrorHint.hint(for: "ERROR: Unsupported URL: https://example.com/") == nil)
}

@Test func friendlyMapsDNSResolutionFailureToNetworkHint() {
    let raw = "ERROR: [download] Got error: HTTPSConnection(host='rr5---sn-hp57ynsl.googlevideo.com', port=443): Failed to resolve 'rr5---sn-hp57ynsl.googlevideo.com' ([Errno 8] nodename nor servname provided, or not known). Giving up after 10 retries"
    let hint = YtdlpErrorHint.friendly(raw)
    let lower = hint?.lowercased()
    #expect(lower?.contains("connection") == true)
    #expect(lower?.contains("network") == true)
    #expect(YtdlpErrorHint.hint(for: raw)?.suggestedAction == nil)
}

@Test func latestFixesAreOfferedOnlyForLikelyExtractorFailures() {
    #expect(YtdlpErrorHint.shouldOfferLatestFixes(
        for: "ERROR: [youtube] Unable to extract player response"
    ))
    #expect(!YtdlpErrorHint.shouldOfferLatestFixes(
        for: "ERROR: Sign in to confirm you're not a bot. Use --cookies-from-browser."
    ))
    #expect(!YtdlpErrorHint.shouldOfferLatestFixes(
        for: "ERROR: Failed to resolve googlevideo.com"
    ))
    #expect(!YtdlpErrorHint.shouldOfferLatestFixes(
        for: "ERROR: No space left on device"
    ))
}

@Test func blockedSafariCookiesPointToFullDiskAccess() {
    let raw = "ERROR: [Errno 1] Operation not permitted: "
        + "'/Users/someone/Library/Containers/com.apple.Safari/Data/Library/Cookies/Cookies.binarycookies'"
    let hint = YtdlpErrorHint.hint(for: raw)
    #expect(hint?.suggestedAction == .openFullDiskAccess)
    #expect(hint?.message.contains("Full Disk Access") == true)
    #expect(!YtdlpErrorHint.shouldOfferLatestFixes(for: raw))
}

@Test func redactedPrivacyBlockStillPointsToFullDiskAccess() {
    let hint = YtdlpErrorHint.hint(for: "Summary: ERROR: [Errno 1] Operation not permitted: <path>")
    #expect(hint?.suggestedAction == .openFullDiskAccess)
}

@Test func missingBrowserCookieDatabasePointsToCookieSettings() {
    let raw = "ERROR: could not find chrome cookies database in <path>"
    let hint = YtdlpErrorHint.hint(for: raw)
    #expect(hint?.suggestedAction == .openSettings)
    #expect(hint?.message.contains("couldn't find this browser's cookies") == true)
    #expect(hint?.message.contains("Browser cookies") == true)
    #expect(!YtdlpErrorHint.shouldOfferLatestFixes(for: raw))
}

@Test func missingCookieDatabaseWinsOverTheCookieOptionInDebugOutput() {
    let raw = """
    [debug] Command-line config: ['--cookies-from-browser', 'firefox']
    ERROR: could not find firefox cookies database in '/Users/someone/Library/Application Support/Firefox/Profiles'
    """
    #expect(YtdlpErrorHint.hint(for: raw)?.message.contains("couldn't find this browser's cookies") == true)
}
