#!/bin/sh
# Installs the bbx binary from a GitHub release, checked against the release's SHA256SUMS.
#   curl -fsSL https://raw.githubusercontent.com/sayinbrahim/agent-blackbox/main/install.sh | sh
# BBX_VERSION=0.4.1 picks a release (default: latest, 0.4.0 or later).
# BBX_INSTALL_DIR picks the target folder (default: ~/.local/bin).
set -eu

repo="sayinbrahim/agent-blackbox"
dir="${BBX_INSTALL_DIR:-$HOME/.local/bin}"

fail() { echo "bbx install: $*" >&2; exit 1; }
command -v curl >/dev/null || fail "curl is required."
command -v tar >/dev/null || fail "tar is required."

case "$(uname -s)-$(uname -m)" in
  Linux-x86_64 | Linux-amd64) rid=linux-x64 ;;
  Darwin-arm64) rid=osx-arm64 ;;
  Darwin-x86_64) rid=osx-x64 ;;
  *) fail "no binary for $(uname -s) $(uname -m). Use 'dotnet tool install -g AgentBlackbox' instead." ;;
esac

version="${BBX_VERSION:-}"
if [ -z "$version" ]; then
  # The latest-release page redirects to .../tag/vX.Y.Z; this avoids the rate-limited API.
  url=$(curl -fsSLI -o /dev/null -w '%{url_effective}' "https://github.com/$repo/releases/latest") \
    || fail "could not find the latest release."
  version="${url##*/v}"
fi
version="${version#v}"
case "$version" in
  [0-9]*.[0-9]*.[0-9]*) ;;
  *) fail "unexpected version '$version'." ;;
esac

file="bbx-$version-$rid.tar.gz"
base="https://github.com/$repo/releases/download/v$version"
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT

echo "Downloading bbx $version ($rid)..."
curl -fsSL -o "$tmp/$file" "$base/$file" || fail "could not download $base/$file."
curl -fsSL -o "$tmp/SHA256SUMS" "$base/SHA256SUMS" \
  || fail "release v$version has no SHA256SUMS (releases before 0.4.0 have none)."

expected=$(awk -v f="$file" '$2 == f { print $1 }' "$tmp/SHA256SUMS")
[ -n "$expected" ] || fail "$file is not listed in SHA256SUMS."
if command -v sha256sum >/dev/null; then
  actual=$(sha256sum "$tmp/$file" | awk '{ print $1 }')
else
  actual=$(shasum -a 256 "$tmp/$file" | awk '{ print $1 }')
fi
[ "$actual" = "$expected" ] || fail "checksum mismatch for $file; nothing installed."

tar -xzf "$tmp/$file" -C "$tmp" ./bbx 2>/dev/null || tar -xzf "$tmp/$file" -C "$tmp" bbx
mkdir -p "$dir"
mv -f "$tmp/bbx" "$dir/bbx"
chmod +x "$dir/bbx"

echo "Installed $("$dir/bbx" --version) to $dir/bbx"
case ":$PATH:" in
  *":$dir:"*) ;;
  *) echo "Note: $dir is not on your PATH. Add this to your shell profile:"
     echo "  export PATH=\"$dir:\$PATH\"" ;;
esac
echo "Next: run 'bbx init' in your project."
