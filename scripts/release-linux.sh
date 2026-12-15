#!/usr/bin/env bash
# Builds and publishes the Linux app of a release, like scripts/release-windows.sh does for Windows.
#
#   scripts/release-linux.sh build          test, then build the AppImage and the update
#                                           packages into .build/linux/dist
#   scripts/release-linux.sh upload vX.Y.Z  attach those files to the GitHub release vX.Y.Z
#
# Packing the AppImage needs mksquashfs: squashfs-tools on Linux, `brew install squashfs` on macOS.
# Running the app needs Linux: the CI linux job builds the same commit there, starts the AppImage
# and runs the real yt-dlp/FFmpeg checks. `build` refuses a commit whose linux CI job failed,
# warns when it has not finished, and refuses an SDK other than the one CI uses.
#
# Requires the .NET 10 SDK named in global.json, Python 3.11+ and an authenticated gh.
set -euo pipefail
cd "$(dirname "$0")/.."
source scripts/release-common.sh

DIST=.build/linux/dist
PACK_ID=NaztiRS.Downbender

build() {
  check_sdk
  check_ci linux
  if ! command -v mksquashfs > /dev/null; then
    echo "error: mksquashfs is missing; install squashfs-tools (macOS: brew install squashfs)" >&2
    exit 1
  fi
  python3 -m unittest discover -s scripts -p "*_test.py"
  dotnet run --project WindowsLinux/Downbender.Tests -c Release
  # The previous release's full package lets vpk add a delta, so updates download only changes.
  python3 scripts/bundle-desktop.py --os linux --previous-from-github
}

upload() {
  local tag=${1:?usage: $0 upload vX.Y.Z} file
  local version=${tag#v}
  if [ ! -f "$DIST/$PACK_ID-$version-linux-full.nupkg" ] || [ ! -f "$DIST/releases.linux.json" ]; then
    echo "error: $DIST has no Linux build of $version; run '$0 build' first" >&2
    exit 1
  fi
  # Packages before the feed that names them, so releases.linux.json never points to a file that
  # is not there yet.
  for file in "$DIST"/*.nupkg "$DIST/Downbender-linux-x64.AppImage" "$DIST"/ffmpeg-*.tar.gz "$DIST/releases.linux.json"; do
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
