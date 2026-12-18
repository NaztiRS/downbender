<p align="center">
  <img src="docs/assets/hero-wide-command-centered.png" alt="" width="920">
</p>

<h1 align="center">Downbender</h1>

<p align="center"><em>The last download master.</em></p>

<p align="center">
  A download manager for macOS, Windows and Linux with no Downbender account. Bring videos,<br>
  playlists, audio, and direct files into one persistent queue.
</p>

<p align="center">
  <a href="https://github.com/NaztiRS/downbender/releases/latest/download/Downbender.dmg"><strong>Download for macOS</strong></a>
  · <a href="https://github.com/NaztiRS/downbender/releases/latest/download/Downbender-win-Setup.exe"><strong>Download for Windows (beta)</strong></a>
  · <a href="https://github.com/NaztiRS/downbender/releases/latest/download/Downbender-linux-x64.AppImage"><strong>Download for Linux (alpha)</strong></a>
  · <a href="https://naztirs.github.io/downbender/">Website</a>
  · <a href="https://github.com/NaztiRS/downbender/releases">Releases</a>
</p>

<p align="center">
  <a href="https://github.com/NaztiRS/downbender/actions/workflows/ci.yml"><img src="https://github.com/NaztiRS/downbender/actions/workflows/ci.yml/badge.svg" alt="CI"></a>
  <a href="https://github.com/NaztiRS/downbender/releases/latest"><img src="https://img.shields.io/github/v/release/NaztiRS/downbender?color=66D9FF&label=release" alt="Latest release"></a>
  <a href="#requirements"><img src="https://img.shields.io/badge/macOS-26%2B%20Apple%20Silicon-080808" alt="Supported platform: macOS 26+ on Apple Silicon"></a>
  <a href="#windows"><img src="https://img.shields.io/badge/Windows-10%20%7C%2011%20x64-080808" alt="Supported platform: Windows 10 and 11 on x64"></a>
  <a href="#linux"><img src="https://img.shields.io/badge/Linux-x64%20AppImage-080808" alt="Supported platform: Linux on x64, as an AppImage"></a>
  <a href="https://swift.org"><img src="https://img.shields.io/badge/Swift-6.2-F05138?logo=swift&logoColor=white" alt="Swift 6.2"></a>
  <a href="LICENSE"><img src="https://img.shields.io/github/license/NaztiRS/downbender?color=66D9FF" alt="License: GPLv3"></a>
</p>

<p align="center">
  <img src="docs/assets/app-dark-clean.png" alt="Downbender's Command interface and download queue" width="920">
</p>

Downbender saves video at the quality you choose, extracts MP3, M4A, or Opus audio,
and downloads direct files as-is. It is powered by
[yt-dlp](https://github.com/yt-dlp/yt-dlp), with FFmpeg and Deno bundled inside the app.

## Windows

Downbender for Windows is a separate .NET 10 and Avalonia app for Windows 10 and 11 on x64.
It includes the .NET runtime, yt-dlp, FFmpeg and Deno, and installs for your Windows account
only, without administrator rights.

1. Download **[Downbender-win-Setup.exe](https://github.com/NaztiRS/downbender/releases/latest/download/Downbender-win-Setup.exe)**
   and open it.
2. The installer is not code-signed yet. If your browser says the file isn't commonly
   downloaded, keep it (in Edge: **···** → **Keep** → **Show more** → **Keep anyway**).
   When you open it, Microsoft Defender SmartScreen may show **Windows protected your PC**.
   If you downloaded it from this repository, click **More info**, then **Run anyway**.
   You only need to do this once: updates install without it.
3. Downbender installs itself and opens. Find it later in the Start menu or on the desktop.

Downbender checks this repository's releases once a day and shows when a new version is out:
click **Update** and it installs when you restart or quit Downbender. To download new versions in
the background without asking, turn on **Automatically update Downbender** in Settings. yt-dlp, which sites break most
often, updates separately once a day and is checked against yt-dlp's official SHA-256 checksums.
Click **Updates** to see which versions you have, check for a new Downbender, or update yt-dlp
right away.

On Windows 11 with **Smart App Control** turned on, Windows may block Downbender because it is
not code-signed yet, and Smart App Control offers no way to run it anyway.

**Portable alternative** — Download
**[Downbender-win-Portable.zip](https://github.com/NaztiRS/downbender/releases/latest/download/Downbender-win-Portable.zip)**,
right-click it and choose **Extract All**, then open **Downbender.exe** in the extracted folder.
Keep the folder together. The portable copy also updates itself and does not appear in Settings.

**Uninstall** — In **Settings → Apps → Installed apps** (**Apps & features** on Windows 10),
find **Downbender** and choose **Uninstall**. This also removes the yt-dlp updates and the
browser connection; remove **Downbender Companion** from your browser yourself. The queue stays in
`%LOCALAPPDATA%\Downbender`; delete that folder to remove it too.

### Using Downbender on Windows

Paste one or more HTTP(S) links and press **Enter**. Review the file or choose the media format
and destination, then click **Download**.

The Windows app has the same features as the macOS app, except the Safari extension: video
quality selection, MP3/M4A/Opus, creator subtitles, playlists, direct files, 1–4 concurrent
downloads, a default quality with one-click downloads, naming templates, browser cookies,
clipboard detection, queue filters and drag-to-reorder, error diagnostics, the stable or nightly
yt-dlp engine, completion notifications and a tray icon that can keep Downbender running when
you close the window. Open **Settings** with the gear button or **Ctrl+,**.

**Browser cookies on Windows** — Firefox works best. Chrome, Edge, Brave and other Chromium
browsers lock their cookie file while they are open, and recent versions encrypt cookies so that
only the browser itself can read them; Downbender warns you when that happens.

The queue is stored in `%LOCALAPPDATA%\Downbender\queue.json`, including source URLs and output
paths, and the settings in `settings.json` next to it.
Unfinished downloads reopen paused. Resume reuses partial data when the source supports it.
Opening Downbender again from the Start menu or the desktop brings the open window to the front.

**Optional browser extension (Chrome, Brave, Edge or Chromium)** — Click **Browser extension**,
pick your browser and click **Install extension**. Downbender registers its helper for your
Windows account, opens the browser's extensions page, shows its `ChromeExtension` folder and
copies the folder's path. Enable **Developer mode**, click **Load unpacked** and select that
folder. The installed app keeps it inside `AppData`, which
Windows hides: if the folder picker doesn't show it, paste the copied path into the **Folder**
box and click **Select Folder**. Keep Downbender open to receive links: Downbender comes to the
front and opens the review, links sent while another review is open wait their turn, and links
that arrive while you are typing in the link box are added below your text. After Downbender
updates, click **Reload** on **Downbender Companion** in the extensions page.

## Linux

Downbender for Linux is the same .NET 10 and Avalonia app as on Windows, packaged as one
AppImage for 64-bit PCs that keeps itself up to date. It is tested on Ubuntu 26.04 and should run
on other recent distributions. It includes the .NET runtime, yt-dlp, FFmpeg and Deno.

1. Download **[Downbender-linux-x64.AppImage](https://github.com/NaztiRS/downbender/releases/latest/download/Downbender-linux-x64.AppImage)**
   and keep it where it will stay, for example in `~/Applications`.
2. AppImages need FUSE 2. On Ubuntu 24.04 and later, install it once with
   `sudo apt install libfuse2t64` (on older Ubuntu and on Debian the package is `libfuse2`).
3. Make it executable — in Files, right-click it, choose **Properties** and turn on
   **Executable as Program**, or run `chmod +x Downbender-linux-x64.AppImage` — and open it.

On its first start Downbender adds itself to the app menu and opens `downbender://` links. If you
move the AppImage, open it once from its new place: the menu entry and the browser connection
follow it. Updates work as on Windows: Downbender offers each new version and installs it when you
restart or quit it, and yt-dlp updates itself separately.

### Using Downbender on Linux

Everything works as on Windows. Notifications, sounds and the file manager are the desktop's own.
The tray icon needs a desktop that shows one: KDE does, and GNOME does with the AppIndicator
extension, which Ubuntu turns on by default. Without a tray, closing the window quits Downbender.

The queue is stored in `~/.local/share/Downbender/queue.json`, and the settings in
`settings.json` next to it.

**Browser cookies on Linux** — Firefox (also as a Snap or a Flatpak), Chrome, Edge, Brave, Opera,
Vivaldi and Chromium. Chromium-based browsers keep their cookies in the desktop's keyring, which
your normal desktop sign-in unlocks.

**Optional browser extension (Chrome, Brave, Edge or Chromium)** — The same steps as on Windows,
with a browser installed from its own package: browsers installed as a Snap or a Flatpak, such as
Ubuntu's Chromium, can't start Downbender, and Downbender says so. Downbender keeps the extension
in `~/.local/share/Downbender/ChromeExtension`, which the folder picker hides: press **Ctrl+L**,
paste the copied path and confirm.

**Remove** — Delete the AppImage. To remove everything else too, delete
`~/.local/share/Downbender`, `~/.local/share/applications/downbender.desktop`,
`~/.local/share/icons/hicolor/256x256/apps/downbender.png` and
`com.naztirs.downbender.json` from each browser's `NativeMessagingHosts` folder under `~/.config`.

## Build and test the Windows and Linux apps

From the repository root, use the .NET SDK version in `global.json` (releases and CI build with
exactly that one) and Python 3.11+ on Windows, macOS or Linux. Use `python3` on systems where that
is the Python command.

```sh
dotnet run --project WindowsLinux/Downbender.Tests -c Release
python scripts/bundle-desktop.py              # Windows
python scripts/bundle-desktop.py --os linux   # Linux
```

The script downloads pinned tools, checks their SHA-256 digests, publishes the app and packs it
with [Velopack](https://velopack.io) (`vpk`, a local .NET tool in `WindowsLinux/.config`), which can
build the Windows installer on macOS and Linux too. The installer, the portable ZIP and the update
packages land in `.build/windows/dist`. With `--os linux` the AppImage and its update packages land
in `.build/linux/dist`; packing it needs `mksquashfs` (`squashfs-tools`, or `brew install squashfs`
on macOS). Add `--no-pack` to stop after the app folder in `.build/<os>/Downbender`.

On Windows, run the additional local HTTP and real media engine checks after packaging. Close
Downbender first: these checks use the same browser connection as the app.

```powershell
dotnet run --project WindowsLinux/Downbender.Tests -c Release -- .build/preview.png .build/windows/Downbender/tools
```

`pnpm release` builds the Windows files with the macOS ones and attaches them to the same
GitHub release (see `scripts/release-windows.sh`). `scripts/release-linux.sh build` and
`upload vX.Y.Z` do the same for Linux.

The rest of this guide describes the **macOS** app. The Windows and Linux apps work the same way,
except for the Safari extension; where macOS says Finder or the menu bar, they use the system's
file manager and the tray icon.

## Highlights

### Media and playlists

- Choose from the resolutions detected for an individual video. Through 1080p, Downbender
  prefers an MP4-compatible profile; above 1080p it uses MKV. The video is not transcoded,
  so a fallback source can retain a different compatible container.
- Extract **MP3**, **M4A**, or **Opus** audio from a single video or selected playlist entries.
- Review a playlist before it starts: choose individual entries, all of them, or none,
  apply one video or audio output to the selection, and see an estimated total size.
- Optionally embed creator-provided subtitles in video downloads. Automatic captions and
  live chat are not downloaded.
- Use YouTube—the most battle-tested path—and
  [many other sites](https://github.com/yt-dlp/yt-dlp/blob/master/supportedsites.md)
  supported by yt-dlp. Support outside YouTube can vary as sites change.

### One queue for everything

- Keep a persistent queue with **1–4 simultaneous downloads** and per-item or batch pause,
  resume, cancel, retry, and clear controls. Queued and paused items can be reordered.
- Quit safely: unfinished work is paused and restored after relaunch, with resumable data
  reused when the source permits it.
- Paste or drop one link or many HTTP(S) links at once. Copying a supported media link can
  also trigger a confirmation prompt; <kbd>⇧</kbd><kbd>⌘</kbd><kbd>V</kbd> runs
  **Paste and Download**.
- Drag a completed item from the queue into Finder, or click it to reveal the downloaded file.
- Monitor and control the queue from the menu bar and Dock, including overall progress,
  **Pause All / Resume All**, completed-file reveal, and actionable completion notices.

### Direct files, handled natively

- Save known direct links to archives, documents, images, installers, and raw media without
  sending them through yt-dlp. Downbender confirms the name, size when available, and folder
  before starting.
- When a URL could be either raw media or a page, choose whether to download it as-is or
  process it with yt-dlp.
- Direct downloads warn before plaintext HTTP, block HTTPS-to-HTTP downgrades, check known
  sizes against free space, sanitize server-provided names, avoid overwriting existing files,
  and apply macOS quarantine metadata.

### Stable by default, current when needed

- Bundled **stable yt-dlp**, FFmpeg, and Deno keep the normal path self-contained and usable
  offline.
- Install a separately verified **yt-dlp nightly** on demand when a site needs a newer fix.
  Stable always remains available. **Try latest fixes** installs and selects the verified
  nightly, retries the failed media item, and lets you return to Stable at any time.
- Every failed item offers a bounded, privacy-safe diagnostic report. Eligible yt-dlp failures
  can also retry with detailed logging. Reports redact full web URLs, common local paths,
  cookie headers, and recognized credential fields before display or copy; nothing is sent
  automatically.
- Optional app updates download in the background and wait for you to choose when to restart.

## Requirements

- macOS 26 or later.
- Apple Silicon.

## Install

With [Homebrew](https://brew.sh):

```bash
brew trust naztirs/tap && brew install --cask naztirs/tap/downbender
```

Recent Homebrew versions only load apps from taps you trust; `brew trust` does that once.

Or manually:

1. Download **[Downbender.dmg](https://github.com/NaztiRS/downbender/releases/latest/download/Downbender.dmg)**.
2. Open the DMG and drag **Downbender** into **Applications**.
3. Downbender is ad-hoc signed and not Apple-notarized, so macOS may block the first launch.
   If you downloaded the official DMG and trust it, open **System Settings → Privacy &
   Security**, scroll down, and click **Open Anyway**. You only need to do this once.

Terminal alternative for step 3, only after verifying that you trust the downloaded app:

```bash
xattr -dr com.apple.quarantine /Applications/Downbender.app
```

## Quick start

1. Paste a video or direct-file URL into **Add Resource**. You can also paste or drop several
   links together, accept the clipboard prompt for a copied media link, or send a page from
   the browser extension.
2. Confirm what should happen:

   - For one video, choose a video quality or MP3, M4A, or Opus.
   - For a playlist, review the entries, select the ones you want, and choose one output.
   - For a direct file, confirm its name, size when known, and destination.

3. Choose a folder and execute. Reorder or control items individually, or use the batch
   controls for the whole queue.
4. Click a completed row to reveal the file in Finder.

Set a default quality—including **Maximum available**—or an audio format in **Settings →
General**. You can also enable **Download immediately** to skip the output chooser for
confirmed single-video links. For that one-click path, **Maximum available** resolves to the
highest detected resolution. Playlists, ambiguous URLs, and direct files still ask for the
decisions they need.

### Output guide

| Choice | Result |
| --- | --- |
| Detected resolution through **1080p** | Closest available resolution at or below the choice, using an MP4-compatible profile when the source offers one |
| Detected resolution above **1080p** | Closest available resolution at or below the choice, using an MKV profile |
| Playlist **Maximum available** | Highest streams available for each selected entry, using MKV |
| **MP3 / M4A / Opus** | Audio extracted with the selected output format |
| **Creator subtitles** | Embedded in video outputs when the source provides them |
| **Direct file** | Original payload saved as-is with a safe filename |

## Useful settings and recovery

- **Restricted or members-only media:** choose an installed Google Chrome, Brave,
  Microsoft Edge, Chromium, Safari, or Firefox browser under **Settings → Privacy → Browser
  cookies**. Sign in to the site in that browser first; macOS may request permission once.
  Safari's cookies also need **Full Disk Access**: turn on Downbender in **System Settings →
  Privacy & Security → Full Disk Access** and reopen it. If it stops working after an update,
  remove Downbender there with **−** and add it again.
- **File names:** open **Settings → General → File names** for ready-made templates and a live
  example. **Custom…** accepts safe yt-dlp fields such as title, uploader, and upload date;
  keep `%(ext)s` at the end. Templates affect future media downloads, while direct files keep
  the safe form of the server-provided name.
- **A media site suddenly stopped working:** select **Try latest fixes** on the failed item or
  switch between **Stable** and **Nightly** under **Settings → Download engine**. Downbender
  verifies the official nightly checksum and version before using it.
- **Understand a failure:** open the failed item's info panel and copy its privacy-safe report.
  For an eligible yt-dlp failure, you can retry the same item with detailed logging without
  changing its destination or output.

## Browser extension

The optional extension supports Google Chrome, Brave, Microsoft Edge, and Chromium without a
browser-store account. Open **Settings → Browser extension**, choose a browser, and click
**Install extension**. Downbender creates a temporary shortcut in Downloads and opens the
browser's extension screen. Then:

1. Enable **Developer mode**.
2. Click **Load unpacked**, choose **Downloads** in the sidebar, and select
   `Downbender Extension Installer`.
3. Once the browser loads it, Downbender removes the temporary shortcut automatically. It is
   also removed when the app quits or after one hour.

The app registers its native-messaging helper automatically. The page overlay appears only
when a sufficiently large video is playing or its hover preview is advancing. Use the toolbar
button or **Download with Downbender** in the context menu when a site's player cannot expose
an overlay.

After updating Downbender, open your browser's extensions page (`chrome://extensions` in
Chrome), click **Reload** on **Downbender Companion**, then reload your open video tabs.
The app update supplies the new extension files; reloading the extension alone does not
download an update. This applies to extensions installed through Downbender. If you loaded
a separate development folder, update that folder or reinstall through the app's settings.

### Safari

Safari is in the same settings screen: choose **Safari** and pick a mode.

- **Permanent** signs the extension with your own free Apple certificate, so Safari keeps it
  enabled like any other extension. Create the certificate once: install Xcode from the App
  Store, open **Xcode → Settings → Accounts**, sign in with your Apple Account, then
  **Manage Certificates… → + → Apple Development**. Xcode can be deleted afterwards; the
  certificate stays in your keychain for a year. macOS asks once to let Downbender use it:
  choose **Always Allow**.
- **Quick** needs no certificate, but Safari only loads it while **Allow unsigned extensions**
  is on (Safari → Settings → Developer), and Safari turns that off every time it quits.

Then enable **Downbender** in Safari → Settings → Extensions and allow it on your video sites.
Downbender updates and re-signs the Safari extension automatically after each app update.
To uninstall it, click **Remove** in Settings before deleting Downbender; otherwise Safari keeps
an extension that can no longer open the app.

## Build from source

Requires macOS 26+ with Command Line Tools; full Xcode is not required. Install the JavaScript
dependencies and bundled runtimes before building an app that can download:

```bash
pnpm install
pnpm binaries                 # required once: yt-dlp, FFmpeg/ffprobe, and Deno
pnpm bundle
open Downbender.app
```

Creating a DMG also requires `create-dmg`:

```bash
brew install create-dmg
pnpm dmg
```

With [pnpm](https://pnpm.io) installed, every task is one short command:

| Command | What it does |
| --- | --- |
| `pnpm check` | Run the full local gate: lint, extension checks, build, and tests |
| `pnpm build` | Compile the Swift package |
| `pnpm test` | Run the test suite with the Command Line Tools-compatible wrapper |
| `pnpm lint` | Run SwiftFormat in lint mode and SwiftLint without changing files |
| `pnpm extension:check` | Syntax-check the extension and run its JavaScript tests |
| `pnpm format` | Apply SwiftFormat fixes in place |
| `pnpm bundle` | Build `Downbender.app` |
| `pnpm dmg` | Build the distributable DMG and self-updater zip |
| `pnpm release` | Maintainers: test, package for macOS and Windows, tag, publish a release, and push the cask update |
| `pnpm cask` | Maintainers: sync and push the Homebrew cask for the published release |
| `pnpm binaries` | Download yt-dlp, FFmpeg, and Deno for first-time setup |

Plain `swift test` silently runs zero tests with Command Line Tools only, so use `pnpm test`
or `./scripts/test.sh`.

Contributing? Run `pnpm install` once. [Husky](https://typicode.github.io/husky/) wires the
Git hooks: lint and build on every commit, then the test suite on every push. Install the
linters with `brew install swiftformat swiftlint`.

## Responsible use

Downbender is a frontend for yt-dlp intended for content you have the right to download,
including your own uploads and public-domain or appropriately licensed material. Downloading
videos may violate a platform's terms of service; you are responsible for how you use this
tool. Downbender does not circumvent DRM.

## License

GPLv3—see [LICENSE](LICENSE). Bundled third-party components are listed in [NOTICE](NOTICE).
Each release that includes the Windows app also carries the source code of its FFmpeg build
(`ffmpeg-9.1.tar.xz`); [NOTICE](NOTICE) includes a written offer for the rest of its
corresponding source.
