# Shared by scripts/release-windows.sh and scripts/release-linux.sh; source it from the repository root.

# Refuses a commit whose CI job for this system ($1: windows or linux) failed, and warns when it
# has not finished. Only that job counts, so another system's failure never blocks this release.
check_ci() {
  local job=${1:?usage: check_ci <job>} commit run result=""
  commit=$(git rev-parse HEAD)
  run=$(gh run list --workflow ci.yml --commit "$commit" --limit 1 \
    --json databaseId --jq '.[0].databaseId // empty' 2>/dev/null || true)
  if [ -n "$run" ]; then
    result=$(gh run view "$run" --json jobs \
      --jq ".jobs[] | select(.name == \"$job\") | \"\(.status) \(.conclusion)\"" 2>/dev/null || true)
  fi
  case "$result" in
    "completed success") ;;
    "completed "*)
      echo "error: the $job CI job failed for $commit; fix it before releasing" >&2
      exit 1
      ;;
    "")
      # ci.yml only runs for changes to what the apps are built from, so a commit may have none.
      echo "warning: no $job CI job ran for $commit: either CI has not started yet, or this commit" \
        "changed nothing the $job app is built from. Check the latest $job run, or start the CI" \
        "workflow on this commit from the Actions tab." >&2
      ;;
    *)
      echo "warning: the $job CI job has not finished for $commit ($result). Wait for it, or watch" \
        "it after the release." >&2
      ;;
  esac
}

# The app is self-contained: the .NET runtime users get comes from this machine's SDK. Build
# releases with exactly the SDK in global.json, the one CI installs and tests with.
check_sdk() {
  local pinned installed
  if ! command -v dotnet > /dev/null; then
    echo "error: the .NET 10 SDK is missing (https://dotnet.microsoft.com/download)" >&2
    exit 1
  fi
  pinned=$(python3 -c 'import json; print(json.load(open("global.json"))["sdk"]["version"])')
  installed=$(dotnet --version)
  if [ "$installed" != "$pinned" ]; then
    echo "error: this machine builds with .NET SDK $installed, but CI tests with $pinned" \
      "(global.json). Install $pinned, or update global.json and let CI test that SDK first." >&2
    exit 1
  fi
}

# gh release upload with a few attempts; --clobber replaces a partly uploaded asset.
upload_file() {
  local attempt
  for attempt in 1 2 3; do
    gh release upload "$1" "$2" --clobber && return 0
    echo "warning: uploading $(basename "$2") failed (attempt $attempt of 3)" >&2
    [ "$attempt" -lt 3 ] && sleep $((attempt * 15))
  done
  echo "error: could not upload $(basename "$2"); the release stays a draft." \
    "Run '$0 upload $1' again when GitHub responds." >&2
  return 1
}
