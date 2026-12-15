"""Build Downbender for Windows x64 or Linux x64 (--os linux) and package it with Velopack.

Runs on Windows, macOS or Linux with the .NET 10 SDK and Python 3.11+. Velopack's vpk is a local
.NET tool (WindowsLinux/.config/dotnet-tools.json) and cross-packs for Windows from macOS or Linux.
The Linux AppImage needs mksquashfs (squashfs-tools; on macOS `brew install squashfs`).

.build/windows/dist receives what a Windows release publishes:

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

.build/linux/dist receives what a Linux release publishes:

  Downbender-linux-x64.AppImage   the app in one file; it updates itself
  NaztiRS.Downbender-<v>-linux-full.nupkg, -linux-delta.nupkg and releases.linux.json
                                  the update feed (names distinct from Windows' in the same release)
  ffmpeg-<commit>.tar.gz          source of the bundled FFmpeg binaries (GPL)

with tools/yt-dlp + tools/_internal/ (yt-dlp_linux.zip), tools/deno, tools/ffmpeg and
tools/ffprobe, all executable, beside the self-contained Downbender program.

Every third-party download is pinned by SHA-256 and cached under .build/<os>/cache/<digest>/,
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
import tarfile
import time
import urllib.error
import urllib.request
import zipfile
from dataclasses import dataclass
from pathlib import Path, PurePosixPath

ROOT = Path(__file__).resolve().parents[1]
DESKTOP = ROOT / "WindowsLinux"
PROJECT = DESKTOP / "Downbender"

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
APPIMAGE_NAME = "Downbender-linux-x64.AppImage"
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

# Linux: the same yt-dlp and Deno versions; yt-dlp_linux.zip holds yt-dlp_linux beside _internal.
LINUX_YTDLP = Pin(f"yt-dlp_linux-{YTDLP_VERSION}.zip",
                  "37490532c844b62736f0625b355ef7af7f9006ffc7a7fcb51a4a0edd07294367",
                  (f"https://github.com/yt-dlp/yt-dlp/releases/download/{YTDLP_VERSION}/yt-dlp_linux.zip",))
LINUX_DENO = Pin(f"deno-{DENO_VERSION}-x86_64-unknown-linux-gnu.zip",
                 "96d071a7efe3104f3aab665ea4cfd7be8268a9b0e1ecdb4648b0108da91dd909",
                 (f"https://github.com/denoland/deno/releases/download/v{DENO_VERSION}/deno-x86_64-unknown-linux-gnu.zip",))
# BtbN's static "linux64-gpl" build of the FFmpeg release/9.1 branch (n9.1 plus 7 fixes). Its
# month-end autobuild releases are kept, unlike the daily ones.
LINUX_FFMPEG_RELEASE = "autobuild-2026-11-30-12-45"
LINUX_FFMPEG_BUILD = "n9.1-7-gb19b76de55"
LINUX_FFMPEG_COMMIT = "b19b76de5528db185d0887a931957afbb16d3194"
LINUX_FFMPEG = Pin(f"ffmpeg-{LINUX_FFMPEG_BUILD}-linux64-gpl-{FFMPEG_VERSION}.tar.xz",
                   "1baa4ab43583a6c9882e7c7e61ed3bf16f8f09254c9a4265d616c30fe1fdf173",
                   (f"https://github.com/BtbN/FFmpeg-Builds/releases/download/{LINUX_FFMPEG_RELEASE}/"
                    f"ffmpeg-{LINUX_FFMPEG_BUILD}-linux64-gpl-{FFMPEG_VERSION}.tar.xz",))
# The exact source of that build: GitHub's archive of the commit, published with every release.
LINUX_FFMPEG_SOURCE = Pin(f"ffmpeg-{LINUX_FFMPEG_COMMIT[:10]}.tar.gz",
                          "aab7b57247ee1720666494eb857fe779e43ff41284c897ac08f9b64de5b0b3e5",
                          (f"https://github.com/FFmpeg/FFmpeg/archive/{LINUX_FFMPEG_COMMIT}.tar.gz",))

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


@dataclass(frozen=True)
class Target:
    """What differs between the Windows and the Linux build."""
    os: str                 # --os value, and the folder under .build
    title: str
    runtime: str            # dotnet publish / vpk runtime identifier
    channel: str            # default Velopack channel
    main_exe: str
    vpk_directive: str      # lets vpk pack for this system elsewhere
    native_platform: str    # sys.platform prefix that needs no directive
    icon: str               # relative to PROJECT
    ytdlp: Pin
    deno: Pin
    ffmpeg: Pin
    ffmpeg_source: Pin
    netcore_runtime: str    # the runtime package whose license ships with the app
    published: tuple        # (vpk asset type, published name), each required in a build


WIN = Target("windows", "Windows x64", "win-x64", "win", "Downbender.exe", "[win]", "win32", "App.ico",
             YTDLP, DENO, FFMPEG, FFMPEG_SOURCE, "microsoft.netcore.app.runtime.win-x64",
             (("Installer", SETUP_NAME), ("Portable", PORTABLE_NAME)))
LINUX = Target("linux", "Linux x64", "linux-x64", "linux", "Downbender", "[linux]", "linux", "Assets/AppIcon.png",
               LINUX_YTDLP, LINUX_DENO, LINUX_FFMPEG, LINUX_FFMPEG_SOURCE, "microsoft.netcore.app.runtime.linux-x64",
               (("Portable", APPIMAGE_NAME),))
TARGETS = {target.os: target for target in (WIN, LINUX)}


def use(target, work=None):
    """Points the build folders (.build/<os> unless work is given) and the pins at target."""
    global TARGET, WORK, CACHE, BUNDLE, TOOLS, LICENSES, RELEASES, DIST
    TARGET = target
    WORK = Path(work) if work else ROOT / ".build" / target.os
    CACHE = WORK / "cache"
    BUNDLE = WORK / "Downbender"
    TOOLS = BUNDLE / "tools"
    LICENSES = BUNDLE / "licenses"
    RELEASES = WORK / "Releases"
    DIST = WORK / "dist"


use(WIN)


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


def extract_tar_member(archive, suffix, destination):
    """extract_member for a tar archive: the single regular file whose path ends with suffix."""
    matches = [m for m in archive.getmembers() if m.isfile() and (m.name.endswith("/" + suffix) or m.name == suffix)]
    if len(matches) != 1:
        raise ValueError(f"Expected one {suffix} in {archive.name}, found {len(matches)}")
    with archive.extractfile(matches[0]) as source, destination.open("wb") as output:
        shutil.copyfileobj(source, output)


def tools():
    if TARGET is LINUX:
        linux_tools()
        return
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


def linux_tools():
    with zipfile.ZipFile(fetch(LINUX.ytdlp)) as archive:
        extract_tree(archive, TOOLS)
    program = TOOLS / "yt-dlp_linux"
    if not program.is_file() or not (TOOLS / "_internal").is_dir():
        raise RuntimeError("yt-dlp_linux.zip no longer has yt-dlp_linux beside _internal")
    program.replace(TOOLS / "yt-dlp")
    with zipfile.ZipFile(fetch(LINUX.deno)) as archive:
        extract_member(archive, "deno", TOOLS / "deno")
    with tarfile.open(fetch(LINUX.ffmpeg)) as archive:
        for tool in ["ffmpeg", "ffprobe"]:
            extract_tar_member(archive, f"bin/{tool}", TOOLS / tool)
        extract_tar_member(archive, "LICENSE.txt", LICENSES / "FFmpeg-LICENSE.txt")
    # Archives read with Python keep no file modes.
    for tool in ["yt-dlp", "deno", "ffmpeg", "ffprobe"]:
        (TOOLS / tool).chmod(0o755)


def ffmpeg_source_notice():
    if TARGET is LINUX:
        return linux_ffmpeg_source_notice()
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


def linux_ffmpeg_source_notice():
    source = LINUX.ffmpeg_source
    return f"""FFmpeg source code
==================

tools/ffmpeg and tools/ffprobe are the FFmpeg {FFMPEG_VERSION} static "linux64-gpl" build by BtbN
(https://github.com/BtbN/FFmpeg-Builds, release {LINUX_FFMPEG_RELEASE}), built from the FFmpeg
release/{FFMPEG_VERSION} branch at commit {LINUX_FFMPEG_COMMIT} ({LINUX_FFMPEG_BUILD}). It is
licensed under the GNU General Public License version 3 (FFmpeg-LICENSE.txt). The build scripts
in that repository list the libraries linked into it.

The complete source code of that FFmpeg commit is published next to the AppImage in every
Downbender release that includes the Linux app, as {source.name}:
{REPOSITORY}/releases
It is GitHub's archive of that commit, also at {source.urls[0]}
(SHA-256 {source.sha256}).

Written offer: for at least three years after the last time we distribute this version of
Downbender for Linux, we will give anyone who asks a complete, machine-readable copy of the
corresponding source code of these FFmpeg binaries, including the libraries linked into them,
for no more than our cost of physically performing the distribution.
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
    # Packages for other systems are left out; on Linux only those for macOS and the browser.
    other = [".macos", ".webassembly"] + ([] if TARGET is LINUX else [".linux"])
    paths = [info["path"] for info in assets["libraries"].values()
             if info["type"] == "package" and not any(platform in info["path"] for platform in other)]
    for framework in assets["project"]["frameworks"].values():
        for dependency in framework.get("downloadDependencies", []):
            if dependency["name"].lower() == TARGET.netcore_runtime:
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


LINUX_EXTENSION_README = """# Downbender Companion for Linux

Sends links from Google Chrome, Brave, Microsoft Edge or Chromium to Downbender. Browsers
installed as a Snap or a Flatpak can't start Downbender: use one installed from its own package.

1. In Downbender, click **Browser extension**, choose your browser and click
   **Install extension**. Downbender connects its helper to that browser, opens this folder,
   copies its path and opens the browser's extensions page.
2. In the extensions page (`chrome://extensions`, `brave://extensions` or `edge://extensions`),
   turn on **Developer mode**.
3. Click **Load unpacked** and select this folder. It is inside `~/.local/share`, which the
   folder picker hides: press **Ctrl+L**, paste the copied path and confirm.
4. Keep Downbender open to receive links. The browser now shows as **Connected** in
   **Browser extension**.

After Downbender updates, click **Reload** on **Downbender Companion** in the extensions page,
then reload open video pages.

To remove it, remove Downbender Companion in the browser, then click **Browser extension** in
Downbender, choose the browser and click **Disconnect**.
"""


def extension(source=None, target=None):
    """Copies the Chrome extension. Its README describes the macOS app, so the folder Downbender
    opens for Load unpacked gets this system's instructions instead."""
    target = target or BUNDLE / "ChromeExtension"
    shutil.copytree(source or ROOT / "ChromeExtension", target,
                    ignore=shutil.ignore_patterns("*.test.js", ".DS_Store", "README.md"))
    (target / "README.md").write_text(LINUX_EXTENSION_README if TARGET is LINUX else EXTENSION_README, encoding="utf-8")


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
    command = [dotnet(), "publish", PROJECT, "-c", "Release", "-r", TARGET.runtime, "--self-contained", "true",
               # Velopack installs a folder, so single-file buys nothing: it would extract native
               # libraries to %TEMP% on first start and make every delta update rewrite one huge file.
               "-p:PublishSingleFile=false", "-p:DebugType=None", "-p:DebugSymbols=false",
               f"-p:Version={version}", "-o", BUNDLE]
    if artifacts:
        command += ["--artifacts-path", artifacts]
    run(command)


def vpk():
    # The [win] and [linux] directives let vpk build for another system than the one it runs on.
    return [dotnet(), "vpk"] + ([] if sys.platform.startswith(TARGET.native_platform) else [TARGET.vpk_directive])


def pack(version, channel, previous):
    run([dotnet(), "tool", "restore"], cwd=DESKTOP)
    if previous:
        # The last published full package lets vpk add a small delta update next to the full one.
        run(vpk() + ["download", "github", "--repoUrl", REPOSITORY, "--channel", channel,
                     "--outputDir", RELEASES, "--skip-updates"], cwd=DESKTOP)
    run(vpk() + ["pack", "--packId", PACK_ID, "--packVersion", version, "--packDir", BUNDLE,
                 "--mainExe", TARGET.main_exe, "--packTitle", PACK_TITLE, "--packAuthors", PACK_AUTHORS,
                 "--icon", PROJECT / TARGET.icon, "--runtime", TARGET.runtime, "--channel", channel,
                 "--outputDir", RELEASES, "--skip-updates"], cwd=DESKTOP)


def release_feed(feed, files):
    """Keeps only this build's packages: GitHub serves one releases.<channel>.json per release,
    and Velopack resolves every entry in it against that same release's assets."""
    return {"Assets": [entry for entry in feed["Assets"] if entry["FileName"] in files]}


def distribution_names(assets):
    """Maps vpk's output files to the names published on GitHub Releases."""
    published = dict(TARGET.published)
    names = {}
    for asset in assets:
        name = asset["RelativeFileName"]
        names[name] = published.get(asset["Type"], name)
    if TARGET.published[0][1] not in names.values() or not any(a["Type"] == "Full" for a in assets):
        raise RuntimeError(f"vpk did not produce {TARGET.published[0][1]} and a full package")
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
    shutil.copyfile(fetch(TARGET.ffmpeg_source), DIST / TARGET.ffmpeg_source.name)
    for file in sorted(DIST.iterdir()):
        print(f"{sha256(file)}  {file.stat().st_size:>11}  {file.name}")


def parse(argv):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--prerelease", help="append -LABEL to the version (test builds, e.g. ci.42)")
    parser.add_argument("--os", choices=sorted(TARGETS), default="windows", help="the system to build for (default: windows)")
    parser.add_argument("--channel",
                        help="Velopack channel; installed copies only update from this channel (default: win or linux)")
    parser.add_argument("--previous-from-github", action="store_true",
                        help="download the latest published package first so vpk can build a delta update")
    parser.add_argument("--no-pack", action="store_true", help="build the app folder only, without Velopack")
    parser.add_argument("--artifacts-path", help="separate dotnet build output folder (passed to dotnet publish)")
    return parser.parse_args(argv)


def main(argv=None):
    args = parse(argv)
    use(TARGETS[args.os])
    channel = args.channel or TARGET.channel
    version = app_version(args.prerelease)
    print(f"Building Downbender {version} for {TARGET.title}", flush=True)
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
    pack(version, channel, args.previous_from_github)
    collect(channel)
    print(f"{TARGET.title} release files: {DIST}")


if __name__ == "__main__":
    main()
