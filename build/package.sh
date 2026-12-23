#!/usr/bin/env bash
# Packs the published files of CI's AOT jobs: an archive per platform with their checksums in release/, and the Docker image's build context in
# docker/. The release publishes what this makes. CI packs it on every pull request and starts the image and the Linux archives, so both call this script (#84).
# Usage: build/package.sh <folder with the ghostquilldm-<rid> artifacts> <tag, e.g. v0.1.0>. Needs bash, tar, sha256sum and, for Windows, zip.
set -euo pipefail

DIST="$1"
TAG="$2"
cd "$(dirname "$0")/.."

mkdir release docker
for dir in "$DIST"/ghostquilldm-*; do
  rid="${dir##*/ghostquilldm-}"
  cp README.md LICENSE "$dir/"
  # Artifacts do not keep the executable bit.
  if [[ "$rid" == win-* ]]; then
    archive="$PWD/release/GhostQuillDM-${TAG}-${rid}.zip"
    (cd "$dir" && zip -q -r "$archive" .)
  else
    chmod +x "$dir/GhostQuillDM"
    tar -C "$dir" -czf "release/GhostQuillDM-${TAG}-${rid}.tar.gz" .
  fi
done
(cd release && sha256sum -- * > SHA256SUMS.txt)

# Docker calls x64 amd64.
cp -r "$DIST/ghostquilldm-linux-x64" docker/linux-amd64
cp -r "$DIST/ghostquilldm-linux-arm64" docker/linux-arm64
