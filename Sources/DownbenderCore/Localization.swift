import Foundation
import Synchronization

/// English and Spanish. Every text shown to the user goes through `L(_:)` with its English wording
/// as the key; the Spanish wording comes from `Localization/es-macos.json` and `es-desktop.json`
/// at the repository root (shared with the Windows and Linux app), copied into the app's
/// Resources. A text without a translation shows in English. Placeholders are `{0}`, `{1}`…
public enum Localization {
    public static let systemCode = "system", englishCode = "en", spanishCode = "es"
    /// UserDefaults key of the choice: "system" (default), "en" or "es".
    public static let preferenceKey = "language"

    private static let state = Mutex<(spanish: Bool, table: [String: String])>((false, [:]))

    /// True while texts show in Spanish.
    public static var isSpanish: Bool { state.withLock { $0.spanish } }

    /// "en" or "es" for a choice: "system", missing or unknown follows the first of the system's
    /// preferred languages, Spanish for any Spanish variant and English otherwise.
    public static func resolve(_ preference: String?, systemLanguages: [String]) -> String {
        if let preference, preference == englishCode || preference == spanishCode { return preference }
        return systemLanguages.first?.lowercased().hasPrefix(spanishCode) == true ? spanishCode : englishCode
    }

    /// The user's languages as set in System Settings, not the app's own AppleLanguages override.
    public static func systemLanguages() -> [String] {
        CFPreferencesCopyValue("AppleLanguages" as CFString, kCFPreferencesAnyApplication,
                               kCFPreferencesCurrentUser, kCFPreferencesAnyHost) as? [String] ?? Locale.preferredLanguages
    }

    /// Chooses the language for this run; once, at launch, before any view.
    public static func use(_ preference: String?, systemLanguages: [String] = systemLanguages(), resources: URL? = Bundle.main.resourceURL) {
        let spanish = resolve(preference, systemLanguages: systemLanguages) == spanishCode
        let table = spanish ? resources.map(translations(in:)) ?? [:] : [:]
        state.withLock { $0 = (spanish, table) }
    }

    /// es-macos.json, then es-desktop.json for what it lacks.
    public static func translations(in folder: URL) -> [String: String] {
        var all: [String: String] = [:]
        for name in ["es-macos.json", "es-desktop.json"] {
            guard let data = try? Data(contentsOf: folder.appendingPathComponent(name)),
                  let table = try? JSONDecoder().decode([String: String].self, from: data) else { continue }
            all.merge(table) { kept, _ in kept }
        }
        return all
    }

    /// The text in the chosen language with `{0}`, `{1}`… filled in.
    static func text(_ english: String, _ args: [Any], spanish: Bool, table: [String: String]) -> String {
        var text = spanish ? table[english] ?? english : english
        for (index, argument) in args.enumerated() {
            text = text.replacingOccurrences(of: "{\(index)}", with: String(describing: argument))
        }
        return text
    }

    fileprivate static func current(_ english: String, _ args: [Any]) -> String {
        let (spanish, table) = state.withLock { ($0.spanish, $0.table) }
        return text(english, args, spanish: spanish, table: table)
    }
}

/// A text shown to the user, in English or Spanish (see `Localization`).
public func L(_ english: String) -> String { Localization.current(english, []) }

/// A text with placeholders: `L("{0} of {1}", done, total)`.
public func L(_ english: String, _ args: Any...) -> String { Localization.current(english, args) }
