#!/usr/bin/env bash
# Cuts a release end to end: checks the tree, runs the tests, builds the DMG
# and the self-updater zip, creates the draft release and uploads them, then
# pushes the tag vX.Y.Z: .github/workflows/release.yml builds the Windows and
# Linux files on GitHub's runners and attaches them (a home connection times
# out on a gigabyte). Once they are there it publishes the release.
#
# The version comes from Sources/DownbenderCore/Version.swift — bump it there
# (and commit) before running this.
#
# Only the tag is pushed before the release goes live; main is pushed after it.
# GitHub Pages deploys the website from main, and its download buttons point at
# releases/latest/download/..., so the site must not change before the release
# that has those files is published.
#
# If an upload or the release workflow fails, the release stays a draft and
# main stays unpushed. Finish it by hand once the problem is gone (each step can
# be repeated; the workflow skips a system whose files are already attached):
#   gh release upload vX.Y.Z Downbender.dmg Downbender.zip --clobber
#   gh run rerun <run> (Actions → Release), or scripts/release-windows.sh and
#   scripts/release-linux.sh build + upload vX.Y.Z from this machine
#   gh release edit vX.Y.Z --draft=false
#   git push origin main
#   scripts/update-cask.sh
#
# Usage: scripts/release.sh
set -euo pipefail
cd "$(dirname "$0")/.."

VERSION=$(sed -n 's/.*public static let version = "\([^"]*\)".*/\1/p' Sources/DownbenderCore/Version.swift)
TAG="v$VERSION"

if [ -z "$VERSION" ]; then
  echo "error: could not read the version from Version.swift" >&2
  exit 1
fi
if [ -n "$(git status --porcelain)" ]; then
  echo "error: the working tree is not clean — commit or stash first" >&2
  exit 1
fi
if [ "$(git branch --show-current)" != "main" ]; then
  echo "error: releases are cut from main" >&2
  exit 1
fi
if gh release view "$TAG" > /dev/null 2>&1; then
  echo "error: release $TAG already exists — bump Version.swift first, or, if it is a" \
    "draft left by a failed run, finish it as described at the top of this script" >&2
  exit 1
fi

# gh release upload with a few retries: a single failed request must not stop a
# release halfway. --clobber replaces a partly uploaded asset.
upload() {
  local attempt
  for attempt in 1 2 3; do
    gh release upload "$TAG" "$1" --clobber && return 0
    echo "warning: uploading $1 failed (attempt $attempt of 3)" >&2
    [ "$attempt" -lt 3 ] && sleep $((attempt * 15))
  done
  return 1
}

echo "Releasing Downbender $VERSION"
scripts/test.sh
scripts/make-dmg.sh

# The draft first: the release workflow attaches the Windows and Linux files to it.
# RELEASE_NOTES may name a file with the notes; otherwise GitHub writes them.
if [ -n "${RELEASE_NOTES:-}" ]; then
  gh release create "$TAG" --target "$(git rev-parse HEAD)" --title "Downbender $VERSION" --notes-file "$RELEASE_NOTES" --draft
else
  gh release create "$TAG" --target "$(git rev-parse HEAD)" --title "Downbender $VERSION" --generate-notes --draft
fi
# Assets go up one at a time: batching them has hit upload timeouts before.
upload Downbender.dmg
upload Downbender.zip

git tag "$TAG"
git push origin "$TAG"

# The tag starts the release workflow; wait for it, then check what it attached.
run=""
for _ in $(seq 1 30); do
  run=$(gh run list --workflow release.yml --branch "$TAG" --limit 1 --json databaseId --jq '.[0].databaseId // empty')
  [ -n "$run" ] && break
  sleep 10
done
if [ -z "$run" ] || ! gh run watch "$run" --exit-status --interval 30 > /dev/null; then
  echo "error: the release workflow for $TAG did not finish; the release stays a draft." \
    "Fix it and rerun it from the Actions tab, then publish as described at the top." >&2
  exit 1
fi
assets=$(gh release view "$TAG" --json assets --jq '.assets[].name')
for file in Downbender.dmg Downbender.zip Downbender-win-Setup.exe Downbender-win-Portable.zip releases.win.json \
  Downbender-linux-x64.AppImage releases.linux.json; do
  if ! grep -qx "$file" <<< "$assets"; then
    echo "error: $TAG has no $file; the release stays a draft." >&2
    exit 1
  fi
done
gh release edit "$TAG" --draft=false
# Now the website (GitHub Pages, from main) may point at the new files.
git push origin main

# Point the Homebrew tap at the new version so `brew install` serves it.
scripts/update-cask.sh

echo "Release $TAG published: $(gh release view "$TAG" --json url --jq .url)"
