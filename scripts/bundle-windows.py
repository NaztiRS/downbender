"""Build Downbender for Windows x64 and package it with Velopack.

Runs on Windows, macOS or Linux with the .NET 10 SDK and Python 3.11+. Velopack's vpk is a local
.NET tool (WindowsLinux/.config/dotnet-tools.json) and cross-packs for Windows from macOS or Linux.

.build/windows/dist receives what a release publishes:

  Downbender-win-Setup.exe        per-user installer (no admin rights); the app updates itself
  Downbender-win-Portable.zip     the same app without installing; it updates itself too
  NaztiRS.Downbender-<v>-full.nupkg, -delta.nupkg and releases.win.json
                                  the update feed Velopack reads from GitHub Releases
  ffmpeg-<v>.tar.xz               source of the bundled FFmpeg binaries (GPL)

Layout of the app folder (.build/windows/Downbender, installed as ...\\current):

  Downbender.exe and the self-contained .NET runtime (not single-file)
  tools\\yt-dlp.exe + tools\\_internal\\   yt-dlp's directory build (yt-dlp_win.zip unpacked)
  tools\\deno.exe, tools\\ffmpeg.exe, tools\\ffprobe.exe
  ChromeExtension\\, LICENSE.txt, NOTICE.txt, licenses\\

Every third-party download is pinned by SHA-256 and cached under .build/windows/cache/<digest>/,
so changing a pin can never reuse a stale file.
"""

import argparse
import hashlib
import http.client
import json
import os
import re
import shutil
import subprocess
import sys
import time
import urllib.error
import urllib.request
import zipfile
from dataclasses import dataclass
from pathlib import Path, PurePosixPath

ROOT = Path(__file__).resolve().parents[1]
WINDOWS = ROOT / "WindowsLinux"
PROJECT = WINDOWS / "Downbender"
WORK = ROOT / ".build" / "windows"
CACHE = WORK / "cache"
BUNDLE = WORK / "Downbender"
TOOLS = BUNDLE / "tools"
LICENSES = BUNDLE / "licenses"
RELEASES = WORK / "Releases"
DIST = WORK / "dist"

REPOSITORY = "https://github.com/NaztiRS/downbender"
# Velopack installs into %LOCALAPPDATA%\<PACK_ID> and deletes that whole folder when the app is
# uninstalled or reinstalled. It must not be %LOCALAPPDATA%\Downbender, where the app keeps its
# queue, yt-dlp updates and browser-bridge manifest. Never change it after the first release:
# installed copies would stop receiving updates.
PACK_ID = "NaztiRS.Downbender"
PACK_TITLE = "Downbender"
PACK_AUTHORS = "NaztiRS"
SETUP_NAME = "Downbender-win-Setup.exe"
PORTABLE_NAME = "Downbender-win-Portable.zip"
USER_AGENT = "downbender-build"
RETRYABLE = {408, 425, 429, 500, 502, 503, 504}


@dataclass(frozen=True)
class Pin:
    """A third-party file: its name in the cache and bundle, its SHA-256 and mirrors in order."""
    name: str
    sha256: str
    urls: tuple[str, ...]


YTDLP_VERSION = "2026.12.12"
DENO_VERSION = "2.9.9"
FFMPEG_VERSION = "9.1"
AVALONIA_VERSION = "11.3.23"
VELOPACK_VERSION = "1.2.161"  # keep in step with WindowsLinux/.config/dotnet-tools.json and the app

# The directory build: no %TEMP%\_MEI* extraction on every start, unlike the single-file yt-dlp.exe.
YTDLP = Pin(f"yt-dlp_win-{YTDLP_VERSION}.zip",
            "838224680e56894d2873fad6441c29a6f52641d96f7ecfd03dd3c799be53a9d7",
            (f"https://github.com/yt-dlp/yt-dlp/releases/download/{YTDLP_VERSION}/yt-dlp_win.zip",))
DENO = Pin(f"deno-{DENO_VERSION}-x86_64-pc-windows-msvc.zip",
           "efdeb5d780faba02b4af2dddaaae6b360c188f97f0e43774df56e0240b7aeade",
           (f"https://github.com/denoland/deno/releases/download/v{DENO_VERSION}/deno-x86_64-pc-windows-msvc.zip",))
# Gyan Doshi's static "essentials" build of the FFmpeg n9.1 tag. Its GitHub mirror keeps every
# version; gyan.dev only keeps the latest two and rate-limits, so it is the fallback.
FFMPEG = Pin(f"ffmpeg-{FFMPEG_VERSION}-essentials_build.zip",
             "b9bbbb3acece000cbeec994f856649354e52c773807841e78908374b24d658fd",
             (f"https://github.com/GyanD/codexffmpeg/releases/download/{FFMPEG_VERSION}/"
              f"ffmpeg-{FFMPEG_VERSION}-essentials_build.zip",
              f"https://www.gyan.dev/ffmpeg/builds/packages/ffmpeg-{FFMPEG_VERSION}-essentials_build.zip"))
# The exact source of that build (tag n9.1 = commit 74e4393595), published with every release.
FFMPEG_SOURCE = Pin(f"ffmpeg-{FFMPEG_VERSION}.tar.xz",
                    "1a4d394ae63d190a526cd052eb4415c156b5c5e2df37efab41a7de0b8fde2433",
                    (f"https://ffmpeg.org/releases/ffmpeg-{FFMPEG_VERSION}.tar.xz",))
FFMPEG_COMMIT = "74e4393595"

LICENSE_TEXTS = [
    Pin("Deno.txt", "f62497fffecc0852960c8d3e6934b9db86d16396e9b604072e923892cae3a588",
        (f"https://raw.githubusercontent.com/denoland/deno/v{DENO_VERSION}/LICENSE.md",)),
    Pin("yt-dlp.txt", "7e12e5df4bae12cb21581ba157ced20e1986a0508dd10d0e8a4ab9a4cf94e85c",
        (f"https://raw.githubusercontent.com/yt-dlp/yt-dlp/{YTDLP_VERSION}/LICENSE",)),
    Pin("yt-dlp-third-party.txt", "510233b06ab5222b087d3384ac82ee3f369fde9991fb71e08175d88b72383584",
        (f"https://raw.githubusercontent.com/yt-dlp/yt-dlp/{YTDLP_VERSION}/THIRD_PARTY_LICENSES.txt",)),
    Pin("Avalonia.txt", "213814d306090074d234d760239ff0f67eb9b8d20eefb4d5631bb39dbe0b769b",
        (f"https://raw.githubusercontent.com/AvaloniaUI/Avalonia/{AVALONIA_VERSION}/licence.md",)),
    Pin("Velopack.txt", "91845db83551c877ebbb1118e0fb92e4e527290d23b995c55dcd438b3293943f",
        (f"https://raw.githubusercontent.com/velopack/velopack/{VELOPACK_VERSION}/LICENSE",)),
]


def sha256(path):
    with path.open("rb") as source:
        return hashlib.file_digest(source, "sha256").hexdigest()


def _open(url):
    request = urllib.request.Request(url, headers={"User-Agent": USER_AGENT})
    return urllib.request.urlopen(request, timeout=120)


def fetch(pin, cache=None, opener=_open, sleep=time.sleep, attempts=3):
    """Returns the cached file for pin, downloading it from the first mirror that serves it.

    Transient failures (timeouts, 5xx, 429) are retried with a growing pause; a missing file or a
    different SHA-256 moves on to the next mirror. The cache path contains the expected digest,
    so a new pin always downloads its own file.
    """
    path = (cache or CACHE) / pin.sha256[:16] / pin.name
    if path.exists():
        if sha256(path) == pin.sha256:
            return path
        path.unlink()  # damaged cache entry
    path.parent.mkdir(parents=True, exist_ok=True)
    partial = path.with_name(path.name + ".partial")
    problems = []
    for url in pin.urls:
        for attempt in range(1, attempts + 1):
            try:
                print(f"Downloading {pin.name} from {url}", flush=True)
                with opener(url) as response, partial.open("wb") as output:
                    shutil.copyfileobj(response, output)
            except urllib.error.HTTPError as error:
                error.close()
                problems.append(f"{url}: HTTP {error.code}")
                if error.code not in RETRYABLE:
                    break
            except (urllib.error.URLError, http.client.HTTPException, TimeoutError, ConnectionError) as error:
                problems.append(f"{url}: {error}")
            else:
                digest = sha256(partial)
                if digest == pin.sha256:
                    partial.replace(path)
                    return path
                problems.append(f"{url}: served SHA-256 {digest}, expected {pin.sha256}")
                break
            finally:
                if partial.exists():
                    partial.unlink()
            if attempt < attempts:
                sleep(min(2 ** attempt, 30))
    raise RuntimeError(f"Could not download {pin.name}:\n  " + "\n  ".join(problems))


def extract_tree(archive, destination):
    """Extracts a whole archive, refusing entries that would land outside destination."""
    root = destination.resolve()
    for member in archive.infolist():
        parts = PurePosixPath(member.filename.replace("\\", "/")).parts
        if not parts or parts[0] in ("/", "") or ".." in parts or ":" in parts[0]:
            raise ValueError(f"Unsafe path in archive: {member.filename}")
        target = root.joinpath(*parts)
        if member.is_dir():
            target.mkdir(parents=True, exist_ok=True)
            continue
        target.parent.mkdir(parents=True, exist_ok=True)
        with archive.open(member) as source, target.open("wb") as output:
            shutil.copyfileobj(source, output)


def extract_member(archive, suffix, destination):
    """Extracts the single entry whose path ends with suffix (archives nest a versioned folder)."""
    matches = [name for name in archive.namelist() if name.endswith("/" + suffix) or name == suffix]
    if len(matches) != 1:
        raise ValueError(f"Expected one {suffix} in {archive.filename}, found {len(matches)}")
    with archive.open(matches[0]) as source, destination.open("wb") as output:
        shutil.copyfileobj(source, output)


def tools():
    with zipfile.ZipFile(fetch(YTDLP)) as archive:
        extract_tree(archive, TOOLS)
    if not (TOOLS / "yt-dlp.exe").is_file() or not (TOOLS / "_internal").is_dir():
        raise RuntimeError("yt-dlp_win.zip no longer has yt-dlp.exe beside _internal")
    with zipfile.ZipFile(fetch(DENO)) as archive:
        extract_member(archive, "deno.exe", TOOLS / "deno.exe")
    with zipfile.ZipFile(fetch(FFMPEG)) as archive:
        for tool in ["ffmpeg.exe", "ffprobe.exe"]:
            extract_member(archive, f"bin/{tool}", TOOLS / tool)
        for name in ["LICENSE", "README.txt"]:
            extract_member(archive, name, LICENSES / f"FFmpeg-{name}")


def ffmpeg_source_notice():
    digest = FFMPEG_SOURCE.sha256
    return f"""FFmpeg source code
==================

tools\\ffmpeg.exe and tools\\ffprobe.exe are the FFmpeg {FFMPEG_VERSION} "essentials" static build
by Gyan Doshi (https://www.gyan.dev/ffmpeg/builds/), built from the FFmpeg tag n{FFMPEG_VERSION}
(commit {FFMPEG_COMMIT}). It is licensed under the GNU General Public License version 3
(FFmpeg-LICENSE). FFmpeg-README.txt lists its build configuration and the libraries linked into it.

The complete FFmpeg {FFMPEG_VERSION} source code is published next to the installer in every
Downbender release that includes the Windows app, as {FFMPEG_SOURCE.name}:
{REPOSITORY}/releases
It is the official FFmpeg release archive, also at {FFMPEG_SOURCE.urls[0]}
(SHA-256 {digest}; FFmpeg signs it, see the .asc file there).

Written offer: for at least three years after the last time we distribute this version of
Downbender for Windows, we will give anyone who asks a complete, machine-readable copy of the
corresponding source code of these FFmpeg binaries, including the libraries listed in
FFmpeg-README.txt, for no more than our cost of physically performing the distribution.
Ask by opening an issue at {REPOSITORY}/issues.
"""


def assets_file(artifacts):
    if artifacts:
        return Path(artifacts) / "obj" / PROJECT.name / "project.assets.json"
    return PROJECT / "obj" / "project.assets.json"


def licenses(assets_path):
    shutil.copyfile(ROOT / "LICENSE", BUNDLE / "LICENSE.txt")
    shutil.copyfile(ROOT / "NOTICE", BUNDLE / "NOTICE.txt")
    (LICENSES / "FFmpeg-SOURCE.txt").write_text(ffmpeg_source_notice(), encoding="utf-8")
    for pin in LICENSE_TEXTS:
        shutil.copyfile(fetch(pin), LICENSES / pin.name)

    assets = json.loads(assets_path.read_text(encoding="utf-8-sig"))
    packages = [Path(p) for p in assets["packageFolders"]]
    paths = [info["path"] for info in assets["libraries"].values()
             if info["type"] == "package" and not any(
                 platform in info["path"] for platform in [".linux", ".macos", ".webassembly"])]
    for framework in assets["project"]["frameworks"].values():
        for dependency in framework.get("downloadDependencies", []):
            if dependency["name"].lower() == "microsoft.netcore.app.runtime.win-x64":
                version = dependency["version"].strip("[]").split(",")[0]
                paths.append(dependency["name"].lower() + "/" + version)
    for package in paths:
        folder = next(p / package for p in packages if (p / package).is_dir())
        for item in folder.iterdir():
            if item.name.lower() in {"license", "license.txt", "license.md", "third-party-notices.txt"}:
                shutil.copyfile(item, LICENSES / f"{folder.parent.name}-{item.name}")


EXTENSION_README = """# Downbender Companion for Windows

Sends links from Google Chrome, Brave, Microsoft Edge or Chromium to Downbender.

1. In Downbender, click **Browser extension**, choose your browser and click
   **Install extension**. Downbender connects its helper to that browser for your Windows
   account, opens this folder, copies its path and opens the browser's extensions page.
2. In the extensions page (`chrome://extensions`, `brave://extensions` or `edge://extensions`),
   turn on **Developer mode**.
3. Click **Load unpacked** and select this folder. The installed app keeps it inside AppData,
   which Windows hides: if the folder picker doesn't show it, paste the copied path into the
   **Folder** box and click **Select Folder**.
4. Keep Downbender open to receive links. The browser now shows as **Connected** in
   **Browser extension**.

Brave and Chromium share one connection on Windows: connecting one connects both.

After Downbender updates, click **Reload** on **Downbender Companion** in the extensions page,
then reload open video pages.

To remove it, remove Downbender Companion in the browser, then click **Browser extension** in
Downbender, choose the browser and click **Disconnect**.
"""


def extension(source=None, target=None):
    """Copies the Chrome extension. Its README describes the macOS app, so the folder Downbender
    opens for Load unpacked gets Windows instructions instead."""
    target = target or BUNDLE / "ChromeExtension"
    shutil.copytree(source or ROOT / "ChromeExtension", target,
                    ignore=shutil.ignore_patterns("*.test.js", ".DS_Store", "README.md"))
    (target / "README.md").write_text(EXTENSION_README, encoding="utf-8")


def dotnet():
    found = shutil.which("dotnet")
    for candidate in [found, os.environ.get("DOTNET_ROOT") and str(Path(os.environ["DOTNET_ROOT"]) / "dotnet"),
                      "/usr/local/share/dotnet/dotnet"]:
        if candidate and Path(candidate).exists():
            return candidate
    raise RuntimeError("The .NET 10 SDK (dotnet) is not installed or not on PATH")


def run(command, **options):
    print("+ " + " ".join(str(part) for part in command), flush=True)
    subprocess.run([str(part) for part in command], check=True, **options)


def app_version(prerelease=None):
    text = (ROOT / "Sources/DownbenderCore/Version.swift").read_text(encoding="utf-8")
    version = re.search(r'version = "(\d+\.\d+\.\d+)"', text).group(1)
    if prerelease:
        if not re.fullmatch(r"[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*", prerelease):
            raise ValueError(f"Invalid prerelease label: {prerelease}")
        version += "-" + prerelease
    return version


def publish(version, artifacts):
    command = [dotnet(), "publish", PROJECT, "-c", "Release", "-r", "win-x64", "--self-contained", "true",
               # Velopack installs a folder, so single-file buys nothing: it would extract native
               # libraries to %TEMP% on first start and make every delta update rewrite one huge file.
               "-p:PublishSingleFile=false", "-p:DebugType=None", "-p:DebugSymbols=false",
               f"-p:Version={version}", "-o", BUNDLE]
    if artifacts:
        command += ["--artifacts-path", artifacts]
    run(command)


def vpk():
    # The [win] directive lets vpk build Windows packages on macOS and Linux.
    return [dotnet(), "vpk"] + ([] if sys.platform == "win32" else ["[win]"])


def pack(version, channel, previous):
    run([dotnet(), "tool", "restore"], cwd=WINDOWS)
    if previous:
        # The last published full package lets vpk add a small delta update next to the full one.
        run(vpk() + ["download", "github", "--repoUrl", REPOSITORY, "--channel", channel,
                     "--outputDir", RELEASES, "--skip-updates"], cwd=WINDOWS)
    run(vpk() + ["pack", "--packId", PACK_ID, "--packVersion", version, "--packDir", BUNDLE,
                 "--mainExe", "Downbender.exe", "--packTitle", PACK_TITLE, "--packAuthors", PACK_AUTHORS,
                 "--icon", PROJECT / "App.ico", "--runtime", "win-x64", "--channel", channel,
                 "--outputDir", RELEASES, "--skip-updates"], cwd=WINDOWS)


def release_feed(feed, files):
    """Keeps only this build's packages: GitHub serves one releases.<channel>.json per release,
    and Velopack resolves every entry in it against that same release's assets."""
    return {"Assets": [entry for entry in feed["Assets"] if entry["FileName"] in files]}


def distribution_names(assets):
    """Maps vpk's output files to the names published on GitHub Releases."""
    names = {}
    for asset in assets:
        name = asset["RelativeFileName"]
        names[name] = {"Installer": SETUP_NAME, "Portable": PORTABLE_NAME}.get(asset["Type"], name)
    if SETUP_NAME not in names.values() or not any(a["Type"] == "Full" for a in assets):
        raise RuntimeError("vpk did not produce an installer and a full package")
    return names


def collect(channel):
    assets = json.loads((RELEASES / f"assets.{channel}.json").read_text(encoding="utf-8-sig"))
    feed = json.loads((RELEASES / f"releases.{channel}.json").read_text(encoding="utf-8-sig"))
    names = distribution_names(assets)
    DIST.mkdir(parents=True)
    for source, target in names.items():
        shutil.move(RELEASES / source, DIST / target)
    packages = {a["RelativeFileName"] for a in assets if a["Type"] in ("Full", "Delta")}
    (DIST / f"releases.{channel}.json").write_text(
        json.dumps(release_feed(feed, packages), separators=(",", ":")), encoding="utf-8")
    shutil.copyfile(fetch(FFMPEG_SOURCE), DIST / FFMPEG_SOURCE.name)
    for file in sorted(DIST.iterdir()):
        print(f"{sha256(file)}  {file.stat().st_size:>11}  {file.name}")


def parse(argv):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--prerelease", help="append -LABEL to the version (test builds, e.g. ci.42)")
    parser.add_argument("--channel", default="win",
                        help="Velopack channel; installed copies only update from this channel (default: win)")
    parser.add_argument("--previous-from-github", action="store_true",
                        help="download the latest published package first so vpk can build a delta update")
    parser.add_argument("--no-pack", action="store_true", help="build the app folder only, without Velopack")
    parser.add_argument("--artifacts-path", help="separate dotnet build output folder (passed to dotnet publish)")
    return parser.parse_args(argv)


def main(argv=None):
    args = parse(argv)
    version = app_version(args.prerelease)
    print(f"Building Downbender {version} for Windows x64", flush=True)
    CACHE.mkdir(parents=True, exist_ok=True)
    for folder in [BUNDLE, RELEASES, DIST]:
        if folder.exists():
            shutil.rmtree(folder)
    TOOLS.mkdir(parents=True)
    LICENSES.mkdir()
    publish(version, args.artifacts_path)
    tools()
    licenses(assets_file(args.artifacts_path))
    extension()
    if args.no_pack:
        print(f"App folder: {BUNDLE}")
        return
    pack(version, args.channel, args.previous_from_github)
    collect(args.channel)
    print(f"Windows release files: {DIST}")


if __name__ == "__main__":
    main()
