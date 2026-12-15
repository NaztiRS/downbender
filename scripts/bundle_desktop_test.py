"""Tests for scripts/bundle-desktop.py. Run: python3 -m unittest discover -s scripts -p "*_test.py"."""

import hashlib
import importlib.util
import io
import json
import os
import re
import stat
import tarfile
import tempfile
import unittest
import urllib.error
import zipfile
from pathlib import Path

SCRIPT = Path(__file__).with_name("bundle-desktop.py")
spec = importlib.util.spec_from_file_location("bundle_desktop", SCRIPT)
bundle = importlib.util.module_from_spec(spec)
spec.loader.exec_module(bundle)


def digest(data):
    return hashlib.sha256(data).hexdigest()


class FakeWeb:
    """Serves bytes or HTTP errors per URL, in order, and records every request."""

    def __init__(self, responses):
        self.responses = {url: list(items) for url, items in responses.items()}
        self.requests = []

    def __call__(self, url):
        self.requests.append(url)
        item = self.responses[url].pop(0) if len(self.responses[url]) > 1 else self.responses[url][0]
        if isinstance(item, int):
            raise urllib.error.HTTPError(url, item, "error", {}, None)
        if isinstance(item, Exception):
            raise item
        return io.BytesIO(item)


class FetchTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.cache = Path(self.temp.name)
        self.sleeps = []

    def tearDown(self):
        self.temp.cleanup()

    def fetch(self, pin, web):
        return bundle.fetch(pin, cache=self.cache, opener=web, sleep=self.sleeps.append)

    def test_cache_path_contains_the_digest_so_a_new_pin_never_reuses_an_old_file(self):
        old, new = b"yt-dlp 2026.12.12", b"yt-dlp 2027.01.01"
        url = "https://example.org/yt-dlp_win.zip"
        first = self.fetch(bundle.Pin("yt-dlp_win.zip", digest(old), (url,)), FakeWeb({url: [old]}))
        web = FakeWeb({url: [new]})
        second = self.fetch(bundle.Pin("yt-dlp_win.zip", digest(new), (url,)), web)
        self.assertNotEqual(first, second)
        self.assertEqual(second.read_bytes(), new)
        self.assertEqual(web.requests, [url])

    def test_valid_cache_entry_is_used_without_network(self):
        data = b"cached"
        pin = bundle.Pin("tool.zip", digest(data), ("https://example.org/tool.zip",))
        self.fetch(pin, FakeWeb({pin.urls[0]: [data]}))
        web = FakeWeb({pin.urls[0]: [500]})
        self.assertEqual(self.fetch(pin, web).read_bytes(), data)
        self.assertEqual(web.requests, [])

    def test_damaged_cache_entry_is_downloaded_again(self):
        data = b"good"
        pin = bundle.Pin("tool.zip", digest(data), ("https://example.org/tool.zip",))
        path = self.cache / pin.sha256[:16] / pin.name
        path.parent.mkdir(parents=True)
        path.write_bytes(b"truncated")
        self.assertEqual(self.fetch(pin, FakeWeb({pin.urls[0]: [data]})).read_bytes(), data)

    def test_transient_errors_are_retried_with_growing_pauses(self):
        data = b"ffmpeg"
        url = "https://www.gyan.dev/ffmpeg.zip"
        pin = bundle.Pin("ffmpeg.zip", digest(data), (url,))
        web = FakeWeb({url: [503, urllib.error.URLError("reset"), data]})
        self.assertEqual(self.fetch(pin, web).read_bytes(), data)
        self.assertEqual(len(web.requests), 3)
        self.assertEqual(self.sleeps, [2, 4])

    def test_missing_file_moves_to_the_next_mirror_at_once(self):
        data = b"ffmpeg"
        first, second = "https://github.com/mirror/ffmpeg.zip", "https://www.gyan.dev/ffmpeg.zip"
        pin = bundle.Pin("ffmpeg.zip", digest(data), (first, second))
        web = FakeWeb({first: [404], second: [data]})
        self.assertEqual(self.fetch(pin, web).read_bytes(), data)
        self.assertEqual(web.requests, [first, second])
        self.assertEqual(self.sleeps, [])

    def test_wrong_bytes_fail_with_every_mirror_reported_and_leave_nothing_cached(self):
        first, second = "https://a.example/f.zip", "https://b.example/f.zip"
        pin = bundle.Pin("f.zip", digest(b"expected"), (first, second))
        with self.assertRaises(RuntimeError) as failure:
            self.fetch(pin, FakeWeb({first: [b"tampered"], second: [503]}))
        message = str(failure.exception)
        self.assertIn(digest(b"tampered"), message)
        self.assertIn(first, message)
        self.assertIn(f"{second}: HTTP 503", message)
        self.assertEqual(list((self.cache / pin.sha256[:16]).iterdir()), [])


class ArchiveTests(unittest.TestCase):
    def archive(self, entries):
        buffer = io.BytesIO()
        with zipfile.ZipFile(buffer, "w") as archive:
            for name, data in entries.items():
                archive.writestr(name, data)
        buffer.seek(0)
        return zipfile.ZipFile(buffer)

    def test_extract_tree_keeps_the_directory_build_layout(self):
        with tempfile.TemporaryDirectory() as temp:
            target = Path(temp)
            bundle.extract_tree(self.archive({"yt-dlp.exe": b"exe", "_internal/python314.dll": b"dll"}), target)
            self.assertEqual((target / "yt-dlp.exe").read_bytes(), b"exe")
            self.assertEqual((target / "_internal" / "python314.dll").read_bytes(), b"dll")

    def test_extract_tree_refuses_paths_outside_the_destination(self):
        for name in ["../evil.exe", "_internal/../../evil.exe", "/evil.exe", "C:/evil.exe", "C:evil.exe"]:
            with self.subTest(name=name), tempfile.TemporaryDirectory() as temp:
                with self.assertRaises(ValueError):
                    bundle.extract_tree(self.archive({name: b"x"}), Path(temp))

    def test_extract_member_finds_a_file_inside_the_versioned_folder(self):
        archive = self.archive({"ffmpeg-9.1-essentials_build/bin/ffmpeg.exe": b"ff",
                                "ffmpeg-9.1-essentials_build/LICENSE": b"gpl"})
        with tempfile.TemporaryDirectory() as temp:
            bundle.extract_member(archive, "bin/ffmpeg.exe", Path(temp) / "ffmpeg.exe")
            self.assertEqual((Path(temp) / "ffmpeg.exe").read_bytes(), b"ff")
            with self.assertRaises(ValueError):
                bundle.extract_member(archive, "bin/ffprobe.exe", Path(temp) / "ffprobe.exe")


class ReleaseTests(unittest.TestCase):
    ASSETS = [
        {"RelativeFileName": "NaztiRS.Downbender-1.10.0-delta.nupkg", "Type": "Delta"},
        {"RelativeFileName": "NaztiRS.Downbender-win-Setup.exe", "Type": "Installer"},
        {"RelativeFileName": "NaztiRS.Downbender-win-Portable.zip", "Type": "Portable"},
        {"RelativeFileName": "NaztiRS.Downbender-1.10.0-full.nupkg", "Type": "Full"},
    ]

    def test_installer_and_portable_get_the_published_names(self):
        names = bundle.distribution_names(self.ASSETS)
        self.assertEqual(names["NaztiRS.Downbender-win-Setup.exe"], "Downbender-win-Setup.exe")
        self.assertEqual(names["NaztiRS.Downbender-win-Portable.zip"], "Downbender-win-Portable.zip")
        self.assertEqual(names["NaztiRS.Downbender-1.10.0-full.nupkg"], "NaztiRS.Downbender-1.10.0-full.nupkg")

    def test_a_build_without_installer_or_full_package_is_rejected(self):
        with self.assertRaises(RuntimeError):
            bundle.distribution_names([a for a in self.ASSETS if a["Type"] != "Full"])

    def test_release_feed_lists_only_this_builds_packages(self):
        # vpk's local feed also lists the previous full package that `vpk download github` fetched;
        # on GitHub that file lives in the previous release, so it must not appear in this one.
        feed = {"Assets": [
            {"PackageId": "NaztiRS.Downbender", "Version": "1.10.0", "Type": "Full",
             "FileName": "NaztiRS.Downbender-1.10.0-full.nupkg"},
            {"PackageId": "NaztiRS.Downbender", "Version": "1.10.0", "Type": "Delta",
             "FileName": "NaztiRS.Downbender-1.10.0-delta.nupkg"},
            {"PackageId": "NaztiRS.Downbender", "Version": "1.9.1", "Type": "Full",
             "FileName": "NaztiRS.Downbender-1.9.1-full.nupkg"},
        ]}
        files = {"NaztiRS.Downbender-1.10.0-full.nupkg", "NaztiRS.Downbender-1.10.0-delta.nupkg"}
        kept = bundle.release_feed(feed, files)["Assets"]
        self.assertEqual([entry["Version"] for entry in kept], ["1.10.0", "1.10.0"])


class CollectTests(unittest.TestCase):
    def test_collect_publishes_the_new_build_under_the_release_names(self):
        with tempfile.TemporaryDirectory() as temp:
            temp = Path(temp)
            releases, dist = temp / "Releases", temp / "dist"
            releases.mkdir()
            new_full = "NaztiRS.Downbender-1.10.0-full.nupkg"
            new_delta = "NaztiRS.Downbender-1.10.0-delta.nupkg"
            old_full = "NaztiRS.Downbender-1.9.1-full.nupkg"
            for name in [new_full, new_delta, old_full, "NaztiRS.Downbender-win-Setup.exe",
                         "NaztiRS.Downbender-win-Portable.zip"]:
                (releases / name).write_bytes(name.encode())
            (releases / "assets.win.json").write_text(json.dumps(
                [{"RelativeFileName": a["RelativeFileName"], "Type": a["Type"]} for a in ReleaseTests.ASSETS]))
            (releases / "releases.win.json").write_text("\ufeff" + json.dumps({"Assets": [
                {"Version": "1.10.0", "Type": "Full", "FileName": new_full},
                {"Version": "1.10.0", "Type": "Delta", "FileName": new_delta},
                {"Version": "1.9.1", "Type": "Full", "FileName": old_full}]}), encoding="utf-8")
            source = temp / "ffmpeg-9.1.tar.xz"
            source.write_bytes(b"source")
            saved = bundle.RELEASES, bundle.DIST, bundle.fetch
            bundle.RELEASES, bundle.DIST, bundle.fetch = releases, dist, lambda pin: source
            try:
                bundle.collect("win")
            finally:
                bundle.RELEASES, bundle.DIST, bundle.fetch = saved
            self.assertEqual(sorted(p.name for p in dist.iterdir()), sorted([
                "Downbender-win-Setup.exe", "Downbender-win-Portable.zip", new_full, new_delta,
                "releases.win.json", bundle.FFMPEG_SOURCE.name]))
            feed = json.loads((dist / "releases.win.json").read_text(encoding="utf-8"))
            self.assertEqual({entry["FileName"] for entry in feed["Assets"]}, {new_full, new_delta})


class ConfigurationTests(unittest.TestCase):
    def test_version_comes_from_version_swift_with_an_optional_prerelease(self):
        version = bundle.app_version()
        self.assertRegex(version, r"^\d+\.\d+\.\d+$")
        self.assertEqual(bundle.app_version("ci.42"), version + "-ci.42")
        with self.assertRaises(ValueError):
            bundle.app_version("ci 42")

    def test_pins_are_well_formed_and_versioned(self):
        pins = [bundle.YTDLP, bundle.DENO, bundle.FFMPEG, bundle.FFMPEG_SOURCE, *bundle.LICENSE_TEXTS]
        for pin in pins:
            self.assertRegex(pin.sha256, r"^[0-9a-f]{64}$", pin.name)
            self.assertTrue(pin.urls and all(url.startswith("https://") for url in pin.urls), pin.name)
        self.assertIn(bundle.YTDLP_VERSION, bundle.YTDLP.name)
        self.assertIn(bundle.FFMPEG_VERSION, bundle.FFMPEG.name)
        self.assertTrue(bundle.YTDLP.urls[0].endswith("/yt-dlp_win.zip"))
        self.assertTrue(bundle.FFMPEG.urls[0].startswith("https://github.com/"))

    def test_vpk_tool_matches_the_pinned_velopack_version(self):
        manifest = json.loads((bundle.DESKTOP / ".config" / "dotnet-tools.json").read_text())
        self.assertEqual(manifest["tools"]["vpk"]["version"], bundle.VELOPACK_VERSION)
        project = (bundle.PROJECT / "Downbender.csproj").read_text()
        reference = re.search(r'Include="Velopack"\s+Version="([^"]+)"', project)
        if reference:
            self.assertEqual(reference.group(1), bundle.VELOPACK_VERSION)

    def test_install_folder_is_not_the_data_folder(self):
        # Velopack deletes %LOCALAPPDATA%\<packId> on uninstall and reinstall; the app keeps its
        # queue and yt-dlp updates in %LOCALAPPDATA%\Downbender.
        self.assertNotEqual(bundle.PACK_ID.lower(), "downbender")

    def test_extension_folder_gets_windows_instructions_and_no_tests(self):
        with tempfile.TemporaryDirectory() as temp:
            target = Path(temp) / "ChromeExtension"
            bundle.extension(target=target)
            names = {path.relative_to(target).as_posix() for path in target.rglob("*")}
            self.assertIn("manifest.json", names)
            self.assertFalse(any(name.endswith(".test.js") or name.endswith(".DS_Store") for name in names))
            readme = (target / "README.md").read_text(encoding="utf-8")
            self.assertIn("Load unpacked", readme)
            self.assertIn("Connect", readme)
            # The macOS flow (Settings window, installer shortcut in Downloads) does not exist on Windows.
            self.assertNotIn("Settings", readme)
            self.assertNotIn("Downbender Extension Installer", readme)

    def test_ffmpeg_source_notice_points_to_the_published_source(self):
        notice = bundle.ffmpeg_source_notice()
        self.assertIn(bundle.FFMPEG_SOURCE.name, notice)
        self.assertIn(bundle.FFMPEG_SOURCE.sha256, notice)
        self.assertIn(bundle.REPOSITORY + "/releases", notice)
        self.assertIn("Written offer", notice)


class LinuxTests(unittest.TestCase):
    """The --os linux build: its pins, tools, extension folder and published names."""

    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        bundle.use(bundle.LINUX, work=Path(self.temp.name))

    def tearDown(self):
        bundle.use(bundle.WIN)
        self.temp.cleanup()

    def test_linux_pins_are_well_formed_and_versioned(self):
        target = bundle.LINUX
        for pin in [target.ytdlp, target.deno, target.ffmpeg, target.ffmpeg_source]:
            self.assertRegex(pin.sha256, r"^[0-9a-f]{64}$", pin.name)
            self.assertTrue(pin.urls and all(url.startswith("https://") for url in pin.urls), pin.name)
        self.assertTrue(target.ytdlp.urls[0].endswith(f"/{bundle.YTDLP_VERSION}/yt-dlp_linux.zip"))
        self.assertTrue(target.deno.urls[0].endswith(f"/v{bundle.DENO_VERSION}/deno-x86_64-unknown-linux-gnu.zip"))
        self.assertIn(f"linux64-gpl-{bundle.FFMPEG_VERSION}.tar.xz", target.ffmpeg.urls[0])
        self.assertEqual(target.runtime, "linux-x64")
        self.assertEqual(target.channel, "linux")

    def test_linux_tools_are_executables_in_the_directory_layout(self):
        temp = Path(self.temp.name)
        ytdlp, deno, ffmpeg = temp / "yt.zip", temp / "deno.zip", temp / "ffmpeg.tar.xz"
        with zipfile.ZipFile(ytdlp, "w") as archive:
            archive.writestr("yt-dlp_linux", "#!/bin/sh\n")
            archive.writestr("_internal/base_library.zip", "x")
        with zipfile.ZipFile(deno, "w") as archive:
            archive.writestr("deno", "ELF")
        with tarfile.open(ffmpeg, "w:xz") as archive:
            for name in ["bin/ffmpeg", "bin/ffprobe", "LICENSE.txt"]:
                data = name.encode()
                info = tarfile.TarInfo("ffmpeg-n9.1-linux64-gpl-9.1/" + name)
                info.size = len(data)
                archive.addfile(info, io.BytesIO(data))
        files = {bundle.LINUX.ytdlp.name: ytdlp, bundle.LINUX.deno.name: deno, bundle.LINUX.ffmpeg.name: ffmpeg}
        saved = bundle.fetch
        bundle.fetch = lambda pin, *args, **kwargs: files[pin.name]
        try:
            bundle.TOOLS.mkdir(parents=True)
            bundle.LICENSES.mkdir(parents=True)
            bundle.tools()
        finally:
            bundle.fetch = saved
        for name in ["yt-dlp", "deno", "ffmpeg", "ffprobe"]:
            self.assertTrue((bundle.TOOLS / name).is_file(), name)
            # Windows file systems keep no execute bit; packaging for Linux there is not supported.
            if os.name != "nt":
                self.assertEqual(stat.S_IMODE((bundle.TOOLS / name).stat().st_mode), 0o755, name)
        self.assertTrue((bundle.TOOLS / "_internal" / "base_library.zip").is_file())
        self.assertFalse((bundle.TOOLS / "yt-dlp_linux").exists())
        self.assertTrue((bundle.LICENSES / "FFmpeg-LICENSE.txt").is_file())

    def test_linux_publishes_the_appimage_under_its_release_name(self):
        assets = [{"RelativeFileName": "NaztiRS.Downbender.AppImage", "Type": "Portable"},
                  {"RelativeFileName": "NaztiRS.Downbender-1.10.0-linux-full.nupkg", "Type": "Full"}]
        self.assertEqual(bundle.distribution_names(assets)["NaztiRS.Downbender.AppImage"], "Downbender-linux-x64.AppImage")
        with self.assertRaises(RuntimeError):
            bundle.distribution_names(assets[1:])

    def test_linux_release_files_never_share_a_name_with_windows(self):
        releases, dist = bundle.RELEASES, bundle.DIST
        releases.mkdir(parents=True)
        full, delta = "NaztiRS.Downbender-1.10.0-linux-full.nupkg", "NaztiRS.Downbender-1.10.0-linux-delta.nupkg"
        for name in [full, delta, "NaztiRS.Downbender.AppImage"]:
            (releases / name).write_bytes(name.encode())
        (releases / "assets.linux.json").write_text(json.dumps([
            {"RelativeFileName": full, "Type": "Full"}, {"RelativeFileName": delta, "Type": "Delta"},
            {"RelativeFileName": "NaztiRS.Downbender.AppImage", "Type": "Portable"}]))
        (releases / "releases.linux.json").write_text(json.dumps({"Assets": [
            {"Version": "1.10.0", "Type": "Full", "FileName": full},
            {"Version": "1.10.0", "Type": "Delta", "FileName": delta}]}))
        source = Path(self.temp.name) / "source.tar.gz"
        source.write_bytes(b"source")
        saved = bundle.fetch
        bundle.fetch = lambda pin, *args, **kwargs: source
        try:
            bundle.collect("linux")
        finally:
            bundle.fetch = saved
        published = {p.name for p in dist.iterdir()}
        self.assertEqual(published, {"Downbender-linux-x64.AppImage", full, delta, "releases.linux.json",
                                     bundle.LINUX.ffmpeg_source.name})
        windows = {"Downbender-win-Setup.exe", "Downbender-win-Portable.zip", "NaztiRS.Downbender-1.10.0-full.nupkg",
                   "NaztiRS.Downbender-1.10.0-delta.nupkg", "releases.win.json", bundle.FFMPEG_SOURCE.name}
        self.assertFalse(published & windows)
        feed = json.loads((dist / "releases.linux.json").read_text(encoding="utf-8"))
        self.assertTrue(all((dist / entry["FileName"]).is_file() for entry in feed["Assets"]))

    def test_linux_extension_folder_gets_linux_instructions(self):
        target = Path(self.temp.name) / "ChromeExtension"
        bundle.extension(target=target)
        readme = (target / "README.md").read_text(encoding="utf-8")
        self.assertIn("Load unpacked", readme)
        self.assertIn("Ctrl+L", readme)
        self.assertNotIn("Windows", readme)
        self.assertNotIn("AppData", readme)

    def test_notice_covers_the_linux_binaries(self):
        notice = (bundle.ROOT / "NOTICE").read_text(encoding="utf-8")
        self.assertIn("yt-dlp_linux.zip", notice)
        self.assertIn("BtbN", notice)
        self.assertIn(bundle.LINUX.ffmpeg_source.name, notice)
        self.assertIn("Linux desktop runtime", notice)
        self.assertIn("AppImage", notice)

    def test_linux_ffmpeg_source_notice_names_the_linux_build(self):
        notice = bundle.ffmpeg_source_notice()
        self.assertIn(bundle.LINUX.ffmpeg_source.name, notice)
        self.assertIn(bundle.LINUX.ffmpeg_source.sha256, notice)
        self.assertIn("tools/ffmpeg", notice)
        self.assertNotIn(".exe", notice)
        self.assertIn("Written offer", notice)


if __name__ == "__main__":
    unittest.main()
