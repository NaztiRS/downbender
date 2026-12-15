"""Every text the apps show has a Spanish translation. Run: python3 -m unittest discover -s scripts -p "*_test.py".

The macOS app wraps its texts in L("English"), the Windows and Linux app in Tr.T("English") or, in .axaml,
{l:Tr English}; the English wording is the key in Localization/es-macos.json and es-desktop.json. These checks
find every such key in the source, and the user-facing literals left unwrapped.
"""

import json
import re
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
LOCALIZATION = ROOT / "Localization"
SWIFT = sorted((ROOT / "Sources").rglob("*.swift"))
CSHARP = sorted(p for p in (ROOT / "WindowsLinux").rglob("*.cs")
                if "/bin/" not in p.as_posix() and "/obj/" not in p.as_posix() and "Downbender.Tests" not in p.parts)
AXAML = sorted(p for p in (ROOT / "WindowsLinux").rglob("*.axaml") if "/bin/" not in p.as_posix() and "/obj/" not in p.as_posix())

# A line with this marker is left in English on purpose (a brand, a command, a file name).
KEEP = "i18n: keep"

PLACEHOLDER = re.compile(r"\{\d+\}")
STRING = r'"((?:[^"\\\n]|\\.)*)"'
SWIFT_KEY = re.compile(r"\bL\(\s*" + STRING)
CSHARP_KEY = re.compile(r"\bTr\.T\(\s*" + STRING)
AXAML_KEY = re.compile(r"\{l:Tr\s+(?:'([^']*)'|([^}']+))\}")
SWIFT_INTERPOLATED = re.compile(r'\bL\(\s*"(?:[^"\\\n]|\\.)*\\\(')
CSHARP_INTERPOLATED = re.compile(r'\bTr\.T\(\s*[$@]')
# User-facing literals that should go through L() / Tr.T().
SWIFT_UNWRAPPED = re.compile(
    r'\b(Text|Button|Label|Toggle|Picker|Section|Menu|Link|TextField|SecureField|LabeledContent|GroupBox)\(\s*"[^"]*[A-Za-z]'
    r'|\.(navigationTitle|help|accessibilityLabel|accessibilityHint|accessibilityValue|alert|confirmationDialog)\(\s*"[^"]*[A-Za-z]')
AXAML_UNWRAPPED = re.compile(r'\b(Text|Content|Title|Watermark|ToolTip\.Tip|AutomationProperties\.Name|Header)="(?!\{)[^"]*[A-Za-z]')
CSHARP_UNWRAPPED = re.compile(
    r'\b(Text|Content|Title|Watermark|Header|ToolTipText)\s*=\s*\$?"[^"]*[A-Za-z]'
    r'|\b(ShowNotice|Fail|Paragraph|Caption|Heading|SetTip|ActionButton|SetTextAsync)\(\s*\$?"[^"]*[A-Za-z]')


def unescape(text):
    return re.sub(r'\\(.)', lambda m: {"n": "\n", "t": "\t"}.get(m.group(1), m.group(1)), text)


def translations():
    tables = {}
    for path in sorted(LOCALIZATION.glob("es-*.json")):
        tables[path.name] = json.loads(path.read_text(encoding="utf-8"))
    return tables


def keys(paths, pattern):
    found = {}
    for path in paths:
        for number, line in enumerate(path.read_text(encoding="utf-8").splitlines(), 1):
            if line.strip().startswith(("//", "///", "*")):
                continue
            for match in pattern.finditer(line):
                text = next(group for group in match.groups() if group is not None)
                found.setdefault(unescape(text) if pattern is not AXAML_KEY else text.strip(), f"{path.relative_to(ROOT)}:{number}")
    return found


def unwrapped(paths, pattern):
    lines = []
    for path in paths:
        for number, line in enumerate(path.read_text(encoding="utf-8").splitlines(), 1):
            stripped = line.strip()
            if stripped.startswith(("//", "///", "<!--", "*")) or KEEP in line or "verbatim:" in line:
                continue
            if pattern.search(line):
                lines.append(f"{path.relative_to(ROOT)}:{number}: {stripped[:110]}")
    return lines


class LocalizationTests(unittest.TestCase):
    def setUp(self):
        self.tables = translations()
        self.spanish = {}
        for table in self.tables.values():
            for key, value in table.items():
                self.spanish.setdefault(key, value)

    def test_translation_files_are_string_tables(self):
        self.assertEqual(sorted(self.tables), ["es-desktop.json", "es-macos.json"])
        for name, table in self.tables.items():
            for key, value in table.items():
                self.assertIsInstance(value, str, f"{name}: {key}")
                self.assertTrue(value.strip(), f"{name}: empty translation for {key!r}")

    def test_placeholders_survive_translation(self):
        for name, table in self.tables.items():
            for key, value in table.items():
                self.assertEqual(sorted(PLACEHOLDER.findall(key)), sorted(PLACEHOLDER.findall(value)), f"{name}: {key!r}")

    def test_a_text_has_one_translation(self):
        mac, desktop = self.tables["es-macos.json"], self.tables["es-desktop.json"]
        differing = [key for key in mac.keys() & desktop.keys() if mac[key] != desktop[key]]
        self.assertEqual(differing, [], "translated differently in the two files")

    def test_every_wrapped_text_is_translated(self):
        used = {**keys(SWIFT, SWIFT_KEY), **keys(CSHARP, CSHARP_KEY), **keys(AXAML, AXAML_KEY)}
        missing = sorted(f"{where}: {key!r}" for key, where in used.items() if key not in self.spanish)
        self.assertEqual(missing, [], f"{len(missing)} texts without a Spanish translation")

    def test_wrapped_texts_use_placeholders_not_interpolation(self):
        found = unwrapped(SWIFT, SWIFT_INTERPOLATED) + unwrapped(CSHARP, CSHARP_INTERPOLATED)
        self.assertEqual(found, [], "use {0}, {1}… instead of interpolation inside L() / Tr.T()")

    def test_no_user_facing_text_is_left_unwrapped(self):
        found = unwrapped(SWIFT, SWIFT_UNWRAPPED) + unwrapped(AXAML, AXAML_UNWRAPPED) + unwrapped(CSHARP, CSHARP_UNWRAPPED)
        self.assertEqual(found, [], f"{len(found)} user-facing texts not wrapped in L() / Tr.T() / {{l:Tr}}")


if __name__ == "__main__":
    unittest.main()
