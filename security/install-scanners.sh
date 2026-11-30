#!/usr/bin/env bash
# Installs the vulnerability scanners at pinned versions and refuses any download whose SHA-256 differs from the
# value recorded here (taken from each project's published checksums file when the version was reviewed).
# Updating a scanner = change the version AND its checksum in the same reviewed commit.
set -euo pipefail
dest="${1:-$HOME/.local/bin}"
mkdir -p "$dest"
tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT

fetch() { # name url sha256 [member-to-extract]
  local name="$1" url="$2" sum="$3" member="${4:-}"
  curl -fsSL --retry 3 --proto '=https' --tlsv1.2 -o "$tmp/$name.dl" "$url"
  echo "$sum  $tmp/$name.dl" | sha256sum -c --quiet - || { echo "::error::checksum mismatch for $name ($url)"; exit 2; }
  if [ -n "$member" ]; then tar -xzf "$tmp/$name.dl" -C "$tmp" "$member"; install -m 0755 "$tmp/$member" "$dest/$name"
  else install -m 0755 "$tmp/$name.dl" "$dest/$name"; fi
  echo "installed $name (sha256 verified) -> $dest/$name"
}

fetch grype "https://github.com/anchore/grype/releases/download/v0.122.1/grype_0.122.1_linux_amd64.tar.gz" \
  f1ba7e2917ee1395618de20a98da0aa7c0fb1788927797651047c50502a37538 grype
fetch syft "https://github.com/anchore/syft/releases/download/v1.57.2/syft_1.57.2_linux_amd64.tar.gz" \
  ad92bd3ec1b94a3df01d4d0aec199afa9c42b72e86da436ff5f837914d32706b syft
fetch osv-scanner "https://github.com/google/osv-scanner/releases/download/v2.7.1/osv-scanner_linux_amd64" \
  fb7dab19a8bd9bbe5c3189f09d4b7ee1820c9553a23bac202648a56efd2f6ee8
fetch gitleaks "https://github.com/gitleaks/gitleaks/releases/download/v8.30.1/gitleaks_8.30.1_linux_x64.tar.gz" \
  551f6fc83ea457d62a0d98237cbad105af8d557003051f41f3e7ca7b3f2470eb gitleaks
