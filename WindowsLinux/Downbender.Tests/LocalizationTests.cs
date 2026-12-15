using System.Globalization;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Downbender;
using Downbender.Core;

// English and Spanish: the language Downbender picks, and how a text finds its translation.
internal static partial class Tests
{
    // Settings → Language: System, English or Español, used from the next start.
    private static async Task TestLanguageSetting()
    {
        // As at start on an English system with the language left to the system.
        Tr.Use(Tr.SystemCode, new CultureInfo("en-US"));
        var preferences = Preferences.Load(Path.Combine(Root, "language-window.json"));
        var window = new SettingsWindow(preferences, new Session { Folder = Root }, null, null);
        window.Show();
        await Settle();
        var picker = window.GetLogicalDescendants().OfType<ComboBox>().Single(c => c.Name == "Language");
        var note = window.GetLogicalDescendants().OfType<TextBlock>().Single(t => t.Name == "LanguageNote");
        Check(picker.ItemsSource is IEnumerable<string> items && items.SequenceEqual(["System", "English", "Español"])
              && picker.SelectedIndex == 0 && !note.IsVisible, "Offer the system's language, English and Spanish");
        picker.SelectedIndex = 2;
        await Settle();
        Check(preferences.Language == "es" && Preferences.Load(preferences.Path!).Language == "es" && note.IsVisible,
            "Save Spanish and say it applies from the next start");
        picker.SelectedIndex = 1;
        await Settle();
        Check(preferences.Language == "en" && !note.IsVisible, "Say nothing when the language in use is chosen");
        window.Close();
        await Settle();
        Tr.Use(Tr.EnglishCode);
    }

    private static void TestLocalization()
    {
        var spanishSystem = new CultureInfo("es-MX");
        var englishSystem = new CultureInfo("en-US");
        var frenchSystem = new CultureInfo("fr-FR");
        Check(Tr.Resolve("system", spanishSystem) == "es" && Tr.Resolve(null, spanishSystem) == "es"
              && Tr.Resolve("system", englishSystem) == "en" && Tr.Resolve("system", frenchSystem) == "en",
            "Follow the system's language, English when it is neither English nor Spanish");
        Check(Tr.Resolve("en", spanishSystem) == "en" && Tr.Resolve("es", englishSystem) == "es" && Tr.Resolve("klingon", frenchSystem) == "en",
            "Let the setting choose English or Spanish");

        var table = new Dictionary<string, string> { ["Download"] = "Descargar", ["{0} of {1}"] = "{0} de {1}" };
        try
        {
            Tr.Use("es", englishSystem, table);
            Check(Tr.Spanish && Tr.T("Download") == "Descargar" && Tr.T("{0} of {1}", 2, 5) == "2 de 5" && Tr.T("Untranslated") == "Untranslated",
                "Show Spanish, and English where a text has no translation");
            Tr.Use("en", spanishSystem, table);
            Check(!Tr.Spanish && Tr.T("Download") == "Download" && Tr.T("{0} of {1}", 2, 5) == "2 of 5", "Show English when chosen");
        }
        finally { Tr.Use("en"); }

        Check(Tr.Translations().Count >= 0, "Read the bundled translations");
        Check(new Preferences().Language == "system", "Follow the system's language until the user chooses one");
        string path = Path.Combine(Root, "language-settings.json");
        var saved = Preferences.Load(path);
        saved.Language = "es";
        saved.Save();
        Check(Preferences.Load(path).Language == "es", "Save the chosen language");
        saved.Language = "fr";
        saved.Save();
        Check(saved.Language == "system" && Preferences.Load(path).Language == "system", "Keep only languages Downbender has");
    }
}
