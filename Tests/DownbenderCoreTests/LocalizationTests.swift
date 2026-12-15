import Foundation
import Testing
@testable import DownbenderCore

// Pure functions only: other suites run in parallel and read L() in English.
@Test func followsTheSystemLanguageWithEnglishOtherwise() {
    #expect(Localization.resolve("system", systemLanguages: ["es-MX", "en-US"]) == "es")
    #expect(Localization.resolve(nil, systemLanguages: ["es"]) == "es")
    #expect(Localization.resolve("system", systemLanguages: ["en-GB", "es-ES"]) == "en")
    #expect(Localization.resolve("system", systemLanguages: ["fr-FR"]) == "en")
    #expect(Localization.resolve("system", systemLanguages: []) == "en")
}

@Test func theSettingChoosesEnglishOrSpanish() {
    #expect(Localization.resolve("en", systemLanguages: ["es-ES"]) == "en")
    #expect(Localization.resolve("es", systemLanguages: ["en-US"]) == "es")
    #expect(Localization.resolve("klingon", systemLanguages: ["fr-FR"]) == "en")
}

@Test func spanishShowsWhereATranslationExists() {
    let table = ["Download": "Descargar", "{0} of {1}": "{0} de {1}"]
    #expect(Localization.text("Download", [], spanish: true, table: table) == "Descargar")
    #expect(Localization.text("{0} of {1}", [2, 5], spanish: true, table: table) == "2 de 5")
    #expect(Localization.text("Untranslated", [], spanish: true, table: table) == "Untranslated")
    #expect(Localization.text("Download", [], spanish: false, table: table) == "Download")
    #expect(Localization.text("{0} of {1}", [2, "5"], spanish: false, table: table) == "2 of 5")
}

@Test func translationsMergeTheMacOSFileFirst() throws {
    let folder = FileManager.default.temporaryDirectory.appendingPathComponent("loc-\(UUID().uuidString)")
    try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
    defer { try? FileManager.default.removeItem(at: folder) }
    try Data(#"{"Download": "Descargar", "Queue": "Cola"}"#.utf8).write(to: folder.appendingPathComponent("es-macos.json"))
    try Data(#"{"Download": "Bajar", "Settings": "Ajustes"}"#.utf8).write(to: folder.appendingPathComponent("es-desktop.json"))
    let table = Localization.translations(in: folder)
    #expect(table == ["Download": "Descargar", "Queue": "Cola", "Settings": "Ajustes"])
}
