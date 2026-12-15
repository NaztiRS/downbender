#!/usr/bin/env bash
# Builds and publishes the Windows app of a release. scripts/release.sh runs both steps; run them
# by hand to retry the Windows part of a release.
#
#   scripts/release-windows.sh build          test, then build the installer, the portable ZIP
#                                             and the update packages into .build/windows/dist
#   scripts/release-windows.sh upload vX.Y.Z  attach those files to the GitHub release vX.Y.Z
#
# If an upload fails during scripts/release.sh, the release stays a draft. Run `upload vX.Y.Z`
# again, then finish the release as described at the top of scripts/release.sh (publish the
# draft, push main, update the cask).
#
# Velopack's vpk packs the Windows installer on macOS too, so a release is cut from one machine.
# Running the app needs Windows: the CI job builds the same commit there, installs it with
# Setup.exe, starts it and runs the real yt-dlp/FFmpeg checks. That validates the same commit
# and the same .NET SDK (global.json), not the same bytes: the files published here are built
# on this machine and nobody runs them before the release. `build` refuses a commit whose windows
# CI job failed, warns when it has not finished, and refuses an SDK other than the one CI uses.
#
# To test a release candidate on Windows before releasing, push it to a branch (not main: GitHub
# Pages would publish the website, whose Windows buttons need the release) and run the CI
# workflow on that branch from the Actions tab. It uploads Setup.exe and the portable ZIP.
#
# Requires the .NET 10 SDK named in global.json, Python 3.11+ and an authenticated gh.
set -euo pipefail
cd "$(dirname "$0")/.."
source scripts/release-common.sh

DIST=.build/windows/dist
PACK_ID=NaztiRS.Downbender

build() {
  check_sdk
  check_ci windows
  python3 -m unittest discover -s scripts -p "*_test.py"
  dotnet run --project WindowsLinux/Downbender.Tests -c Release
  # The previous release's full package lets vpk add a delta, so updates download only changes.
  python3 scripts/bundle-desktop.py --previous-from-github
}

upload() {
  local tag=${1:?usage: $0 upload vX.Y.Z} file
  local version=${tag#v}
  if [ ! -f "$DIST/$PACK_ID-$version-full.nupkg" ] || [ ! -f "$DIST/releases.win.json" ]; then
    echo "error: $DIST has no Windows build of $version; run '$0 build' first" >&2
    exit 1
  fi
  # One asset at a time (batches have hit upload timeouts), packages before the feed that names
  # them, so releases.win.json never points to a file that is not there yet. Each file gets a
  # few attempts; --clobber replaces a partly uploaded asset.
  for file in "$DIST"/*.nupkg "$DIST/Downbender-win-Setup.exe" "$DIST/Downbender-win-Portable.zip" \
    "$DIST"/ffmpeg-*.tar.xz "$DIST/releases.win.json"; do
    upload_file "$tag" "$file"
  done
}

case "${1:-}" in
  build) build ;;
  upload) upload "${2:-}" ;;
  *)
    echo "usage: $0 build | upload vX.Y.Z" >&2
    exit 2
    ;;
esac
