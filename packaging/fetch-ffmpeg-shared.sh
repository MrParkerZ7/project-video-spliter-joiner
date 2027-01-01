#!/usr/bin/env bash
# Fetch the ffmpeg SHARED build required by the FFME video preview (T-019).
#
# FFME.Windows 7.0.361-beta.1 binds to FFmpeg.AutoGen 7.0.0 (ffmpeg 7.x ABI:
# avcodec-61 / avformat-61 / avutil-59 / ...). FFME does NOT ship the native libs.
# This downloads one named ffmpeg 7.1 SHARED win64 build, refuses it unless its
# SHA-256 is the one named with it, and lays the DLLs + ffmpeg.exe / ffprobe.exe
# FLAT into the repo-local ffmpeg-shared/ folder (T-417).
#
# The build and its hash are in packaging/ffmpeg-pin.txt. Beside the binaries it
# writes ffmpeg-build.txt, which package.ps1 checks and puts into the package.
#
# ffmpeg-shared/ is gitignored (root .gitignore). Run this once per dev/CI box that
# needs the FFME preview. App startup points Library.FFmpegDirectory here in dev.
#
# Usage: fetch-ffmpeg-shared.sh [URL [DEST [SHA256]]]
#   No URL (or an empty one): the pinned build. Another URL needs its SHA256.
# Moving the pin: docs/operations/DEV.md.
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
URL="${1:-}"
DEST="${2:-$SCRIPT_DIR/../ffmpeg-shared}"
SHA256="${3:-}"

fail() { echo "ERROR: $*" >&2; exit 1; }
hash_of() { if command -v sha256sum >/dev/null 2>&1; then sha256sum < "$1"; else shasum -a 256 < "$1"; fi | cut -c1-64; }

if [ -z "$URL" ]; then
  [ -z "$SHA256" ] || fail "a SHA-256 goes with a URL. For the pinned build pass neither."
  URL="$(tr -d '\r' < "$SCRIPT_DIR/ffmpeg-pin.txt" | sed -n 's/^url=//p')"
  SHA256="$(tr -d '\r' < "$SCRIPT_DIR/ffmpeg-pin.txt" | sed -n 's/^sha256=//p')"
  [ -n "$URL" ] || fail "packaging/ffmpeg-pin.txt names no url."
fi
SHA256="$(printf '%s' "$SHA256" | tr 'A-F' 'a-f')"
[[ "$SHA256" =~ ^[0-9a-f]{64}$ ]] \
  || fail "no SHA-256 for $URL. A build is unpacked only when its hash is known: pass it as the third argument."

echo "Fetching ffmpeg SHARED build (ffmpeg 7.x, for FFME preview)..."
echo "  URL : $URL"
echo "  Dest: $DEST"

TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT

curl -fsSL "$URL" -o "$TMP/ffmpeg-shared.zip"

# Checked before it is unpacked: nothing from a file that differs reaches the disk beside the app.
ACTUAL="$(hash_of "$TMP/ffmpeg-shared.zip")"
[ "$ACTUAL" = "$SHA256" ] \
  || fail "SHA-256 mismatch for $URL : expected $SHA256, got $ACTUAL. Nothing was unpacked and $DEST was not changed."

unzip -q -o "$TMP/ffmpeg-shared.zip" -d "$TMP/extract"

BIN="$(find "$TMP/extract" -type d -name bin | head -n1)"
[ -n "$BIN" ] || fail "bin/ not found in archive"
ls "$BIN"/avcodec-*.dll >/dev/null 2>&1 || fail "avcodec-*.dll is not in the archive - the FFME preview would not load."
for exe in ffmpeg.exe ffprobe.exe; do
  [ -f "$BIN/$exe" ] || fail "$exe is not in the archive."
done

mkdir -p "$DEST"

# Files of the build before go: another build may not have them, and package.ps1 takes every DLL here. That is
# every DLL in ffmpeg-shared/, which is this script's own folder, and in another folder only those the record lists.
RECORD="$DEST/ffmpeg-build.txt"
OLD=()
for file in "$BIN"/*.dll "$BIN/ffmpeg.exe" "$BIN/ffprobe.exe"; do
  OLD+=("$(basename "$file")")
done
if [ -f "$RECORD" ]; then
  while IFS= read -r name; do OLD+=("$(basename "$name")"); done \
    < <(tr -d '\r' < "$RECORD" | sed -n 's/^file=[0-9a-f]\{64\}  //p')
fi
if [ "$DEST" -ef "$SCRIPT_DIR/../ffmpeg-shared" ]; then
  for file in "$DEST"/*.dll; do
    [ -e "$file" ] && OLD+=("$(basename "$file")")
  done
fi

# Nothing is touched while one of them is in use (the app is open), so a working folder stays whole.
for name in "${OLD[@]}"; do
  if [ -f "$DEST/$name" ] && ! { : >> "$DEST/$name"; } 2>/dev/null; then
    fail "$DEST/$name is in use or cannot be written. Close the app and anything running ffmpeg, then fetch again. Nothing was changed."
  fi
done

# The record goes first and the new one is written last, so a copy that stops halfway leaves none.
rm -f "$RECORD"
for name in "${OLD[@]}"; do
  rm -f "$DEST/$name"
done

{
  echo "# The FFmpeg build in this folder, as fetched: the release file, its SHA-256, and each file's."
  echo "url=$URL"
  echo "sha256=$SHA256"
  for file in "$BIN"/*.dll "$BIN/ffmpeg.exe" "$BIN/ffprobe.exe"; do
    cp "$file" "$DEST"/
    echo "file=$(hash_of "$file")  $(basename "$file")"
  done
} > "$TMP/ffmpeg-build.txt"
cp "$TMP/ffmpeg-build.txt" "$RECORD"

echo ""
echo "Done. $DEST now contains:"
ls -1 "$DEST"
echo ""
echo "These files are gitignored and MUST NOT be committed."
