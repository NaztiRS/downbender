#!/usr/bin/env bash
# Cuts a release end to end: checks the tree, runs the tests, builds the DMG
# and the self-updater zip, builds the Windows installer and its update feed
# (scripts/release-windows.sh), tags vX.Y.Z and publishes the GitHub release.
#
# The version comes from Sources/DownbenderCore/Version.swift — bump it there
# (and commit) before running this.
#
# Only the tag is pushed before the release goes live; main is pushed after it.
# GitHub Pages deploys the website from main, and its download buttons point at
# releases/latest/download/..., so the site must not change before the release
# that has those files is published.
#
# If an upload fails, the release stays a draft and main stays unpushed. Finish
# it by hand once the problem is gone (each step can be repeated):
#   gh release upload vX.Y.Z Downbender.dmg Downbender.zip --clobber
#   scripts/release-windows.sh upload vX.Y.Z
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
# Before tagging, so a failed Windows build stops the release instead of
# publishing one without the installer the website links to.
scripts/release-windows.sh build

git tag "$TAG"
git push origin "$TAG"

# Assets go up one at a time: batching them has hit upload timeouts before.
gh release create "$TAG" --title "Downbender $VERSION" --generate-notes --draft
upload Downbender.dmg
upload Downbender.zip
scripts/release-windows.sh upload "$TAG"
gh release edit "$TAG" --draft=false
# Now the website (GitHub Pages, from main) may point at the new files.
git push origin main

# Point the Homebrew tap at the new version so `brew install` serves it.
scripts/update-cask.sh

echo "Release $TAG published: $(gh release view "$TAG" --json url --jq .url)"
