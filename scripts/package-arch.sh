#!/usr/bin/env bash
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PROJECT_PATH="$REPO_ROOT/src/Mailien.Desktop/Mailien.Desktop.csproj"
ICON_PATH="$REPO_ROOT/assets/icon.png"

ARCH="x64"
PACKAGE="mailien"
VERSION=""
OUTPUT_DIR="$REPO_ROOT/artifacts"

usage() {
  cat <<'EOF'
Usage: scripts/package-arch.sh [options]

Options:
  --arch <x64|arm64>     Target architecture (default: x64)
  --version <ver>        Package version (default: <Version> from Mailien.Desktop.csproj)
  --package <name>       Arch package name (default: mailien)
  --output-dir <dir>     Output directory for .pkg.tar.zst and .sha256 (default: artifacts/)
  -h, --help             Show this help message
EOF
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    --arch)
      ARCH="${2:-}"
      shift 2
      ;;
    --version)
      VERSION="${2:-}"
      shift 2
      ;;
    --package)
      PACKAGE="${2:-}"
      shift 2
      ;;
    --output-dir)
      OUTPUT_DIR="${2:-}"
      shift 2
      ;;
    -h|--help)
      usage
      exit 0
      ;;
    *)
      echo "Error: Unknown option '$1'" >&2
      usage >&2
      exit 1
      ;;
  esac
done

case "$ARCH" in
  x64|x86_64)
    RID="linux-x64"
    ARCH_PKG="x86_64"
    ;;
  arm64|aarch64)
    RID="linux-arm64"
    ARCH_PKG="aarch64"
    ;;
  *)
    echo "Error: Unsupported architecture '$ARCH' (expected x64 or arm64)." >&2
    exit 1
    ;;
esac

if [[ -z "$VERSION" ]]; then
  VERSION="$(sed -nE 's|.*<Version>([^<]+)</Version>.*|\1|p' "$PROJECT_PATH" | head -n 1)"
  VERSION="${VERSION:-0.8.0}"
fi

if command -v dotnetpackager >/dev/null 2>&1; then
  PACKAGER="dotnetpackager"
elif [[ -x "$HOME/.dotnet/tools/dotnetpackager" ]]; then
  PACKAGER="$HOME/.dotnet/tools/dotnetpackager"
else
  echo "Error: dotnetpackager not found. Install it with:" >&2
  echo "  dotnet tool install --global DotnetPackaging.Tool" >&2
  exit 1
fi

PUBLISH_DIR="$OUTPUT_DIR/publish/$RID"
OUT_PKG="$OUTPUT_DIR/${PACKAGE}-${VERSION}-1-${ARCH_PKG}.pkg.tar.zst"

mkdir -p "$OUTPUT_DIR"
rm -rf "$PUBLISH_DIR" "$OUT_PKG" "${OUT_PKG}.sha256"

echo "Publishing Mailien ($RID, self-contained multi-file, v$VERSION)..."
dotnet publish "$PROJECT_PATH" \
  -c Release \
  -r "$RID" \
  --self-contained true \
  -p:PublishSingleFile=false \
  -p:PublishTrimmed=false \
  -p:DebugType=none \
  -p:DebugSymbols=false \
  -p:Version="$VERSION" \
  -o "$PUBLISH_DIR"

echo "Building Arch Linux package with $PACKAGER..."
"$PACKAGER" arch from-directory \
  --directory "$PUBLISH_DIR" \
  --output "$OUT_PKG" \
  --application-name "Mailien" \
  --package "$PACKAGE" \
  --executable-name "mailien" \
  --wm-class "mailien" \
  --appId "mailien" \
  --version "$VERSION" \
  --summary "Malleable Fastmail, Gmail, and IMAP client for Omarchy Linux" \
  --comment "Malleable Fastmail, Gmail, and IMAP client for Omarchy Linux" \
  --vendor "Caballus.tech" \
  --homepage "https://github.com/rheckart/malleable-mailen" \
  --license "MIT" \
  --main-category Network \
  --additional-categories Email \
  --additional-categories Calendar \
  --additional-categories ContactManagement \
  --keywords email \
  --keywords mail \
  --keywords fastmail \
  --keywords gmail \
  --keywords imap \
  --keywords jmap \
  --keywords calendar \
  --keywords contacts \
  --keywords omarchy \
  --icon "$ICON_PATH"

(
  cd "$(dirname "$OUT_PKG")"
  sha256sum "$(basename "$OUT_PKG")" > "$(basename "$OUT_PKG").sha256"
)

SIZE="$(du -h "$OUT_PKG" | cut -f1)"
echo ""
echo "Package ready: $OUT_PKG ($SIZE)"
echo "Checksum:      ${OUT_PKG}.sha256"
echo ""
echo "To install on another Arch / Omarchy machine:"
echo "  sudo pacman -U $(basename "$OUT_PKG")"
