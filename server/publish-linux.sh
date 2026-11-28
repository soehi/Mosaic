#!/usr/bin/env sh
set -eu
ROOT="$(cd "$(dirname "$0")" && pwd)"
OUTPUT="${1:-$ROOT/artifacts/linux-x64}"
VERSION="${2:-}"
ARCHITECTURE="${MOSAIC_ARCHITECTURE:-linux-x64}"
OUTPUT="$(mkdir -p "$(dirname "$OUTPUT")" && cd "$(dirname "$OUTPUT")" && pwd)/$(basename "$OUTPUT")"
rm -rf "$OUTPUT"
mkdir -p "$OUTPUT"
dotnet publish "$ROOT/src/Mosaic.Server/Mosaic.Server.csproj" -c Release -r "$ARCHITECTURE" --self-contained true -o "$OUTPUT" ${VERSION:+-p:Version="$VERSION"}
ARCHIVE="$OUTPUT.tar.gz"
rm -f "$ARCHIVE" "$ARCHIVE.sha256" "$OUTPUT-SHA256SUMS"
tar -czf "$ARCHIVE" -C "$OUTPUT" .
(cd "$(dirname "$ARCHIVE")" && sha256sum "$(basename "$ARCHIVE")" > SHA256SUMS && sha256sum -c SHA256SUMS)
printf '%s\n' "Published $ARCHIVE" "Checksum file: $(dirname "$ARCHIVE")/SHA256SUMS"
