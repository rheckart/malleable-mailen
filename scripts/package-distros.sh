#!/usr/bin/env bash
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PROJECT_PATH="$REPO_ROOT/src/Mailien.Desktop/Mailien.Desktop.csproj"
ICON_PATH="$REPO_ROOT/assets/icon.png"

ARCH="x64"
PACKAGE="mailien"
VERSION=""
OUTPUT_DIR="$REPO_ROOT/artifacts"
TARGETS="arch,deb,rpm,appimage,win-exe,win-zip"
KEEP_PUBLISH=false

usage() {
  cat <<'EOF'
Usage: scripts/package-distros.sh [options]

Builds self-contained Mailien desktop distributions using DotnetPackaging.Tool
(multi-file, non-trimmed so Roslyn C# sculpting scripts continue to work).

Options:
  --arch <x64|arm64>     Target architecture (default: x64)
  --version <ver>        Package version (default: <Version> from Mailien.Desktop.csproj)
  --package <name>       Linux package name (default: mailien)
  --output-dir <dir>     Output directory (default: artifacts/)
  --targets <list>       Comma-separated targets: arch,deb,rpm,appimage,win-exe,win-zip
                         (default: arch,deb,rpm,appimage,win-exe,win-zip)
  --keep-publish         Keep intermediate artifacts/publish/<rid> directories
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
    --targets)
      TARGETS="${2:-}"
      shift 2
      ;;
    --keep-publish)
      KEEP_PUBLISH=true
      shift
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
  x64|x86_64|amd64)
    LINUX_RID="linux-x64"
    WIN_RID="win-x64"
    WIN_STUB_ARCH="x64"
    ARCH_PKG="x86_64"
    DEB_ARCH="amd64"
    RPM_ARCH="x86_64"
    APPIMAGE_ARCH="x86_64"
    ;;
  arm64|aarch64)
    LINUX_RID="linux-arm64"
    WIN_RID="win-arm64"
    WIN_STUB_ARCH="arm64"
    ARCH_PKG="aarch64"
    DEB_ARCH="arm64"
    RPM_ARCH="aarch64"
    APPIMAGE_ARCH="aarch64"
    ;;
  *)
    echo "Error: Unsupported architecture '$ARCH' (expected x64 or arm64)." >&2
    exit 1
    ;;
esac

if [[ -z "$VERSION" ]]; then
  VERSION="$(sed -nE 's|.*<Version>([^<]+)</Version>.*|\1|p' "$PROJECT_PATH" | head -n 1)"
  VERSION="${VERSION:-0.8.4}"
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

IFS=',' read -r -a TARGET_ARRAY <<< "$TARGETS"

NEED_LINUX=false
NEED_WIN=false
for t in "${TARGET_ARRAY[@]}"; do
  case "$t" in
    arch|deb|rpm|appimage)
      NEED_LINUX=true
      ;;
    win-exe|win-zip)
      NEED_WIN=true
      ;;
    *)
      echo "Error: Unknown target '$t' (expected arch, deb, rpm, appimage, win-exe, win-zip)." >&2
      exit 1
      ;;
  esac
done

mkdir -p "$OUTPUT_DIR"

LINUX_PUBLISH_DIR="$OUTPUT_DIR/publish/$LINUX_RID"
WIN_PUBLISH_DIR="$OUTPUT_DIR/publish/$WIN_RID"

COMMON_LINUX_META=(
  --application-name "Mailien"
  --package "$PACKAGE"
  --executable-name "mailien"
  --wm-class "mailien"
  --appId "tech.caballus.mailien"
  --version "$VERSION"
  --summary "Malleable Fastmail, Gmail, and IMAP client for Linux and Windows"
  --comment "Malleable Fastmail, Gmail, and IMAP client for Linux and Windows"
  --vendor "Caballus.tech"
  --homepage "https://github.com/rheckart/malleable-mailen"
  --license "MIT"
  --main-category Network
  --additional-categories Email
  --additional-categories Calendar
  --additional-categories ContactManagement
  --keywords email
  --keywords mail
  --keywords fastmail
  --keywords gmail
  --keywords imap
  --keywords jmap
  --keywords calendar
  --keywords contacts
  --keywords omarchy
  --icon "$ICON_PATH"
)

COMMON_WIN_META=(
  --application-name "Mailien"
  --executable-name "mailien.exe"
  --appId "tech.caballus.mailien"
  --version "$VERSION"
  --summary "Malleable Fastmail, Gmail, and IMAP client for Linux and Windows"
  --comment "Malleable Fastmail, Gmail, and IMAP client for Linux and Windows"
  --vendor "Caballus.tech"
  --homepage "https://github.com/rheckart/malleable-mailen"
  --license "MIT"
  --icon "$ICON_PATH"
  --setup-logo "$ICON_PATH"
)

if [[ "$NEED_LINUX" == true ]]; then
  rm -rf "$LINUX_PUBLISH_DIR"
  echo "Publishing Mailien ($LINUX_RID, self-contained multi-file, v$VERSION)..."
  dotnet publish "$PROJECT_PATH" \
    -c Release \
    -r "$LINUX_RID" \
    --self-contained true \
    -p:PublishSingleFile=false \
    -p:PublishTrimmed=false \
    -p:DebugType=none \
    -p:DebugSymbols=false \
    -p:Version="$VERSION" \
    -o "$LINUX_PUBLISH_DIR"
  if [[ ! -x "$LINUX_PUBLISH_DIR/mailien" ]]; then
    echo "Error: expected Linux executable '$LINUX_PUBLISH_DIR/mailien' was not produced." >&2
    exit 1
  fi
fi

if [[ "$NEED_WIN" == true ]]; then
  rm -rf "$WIN_PUBLISH_DIR"
  echo "Publishing Mailien ($WIN_RID, self-contained multi-file, v$VERSION)..."
  dotnet publish "$PROJECT_PATH" \
    -c Release \
    -r "$WIN_RID" \
    --self-contained true \
    -p:PublishSingleFile=false \
    -p:PublishTrimmed=false \
    -p:DebugType=none \
    -p:DebugSymbols=false \
    -p:Version="$VERSION" \
    -o "$WIN_PUBLISH_DIR"
  if [[ ! -f "$WIN_PUBLISH_DIR/mailien.exe" ]]; then
    echo "Error: expected Windows executable '$WIN_PUBLISH_DIR/mailien.exe' was not produced." >&2
    exit 1
  fi
fi

BUILT_FILES=()

for t in "${TARGET_ARRAY[@]}"; do
  case "$t" in
    arch)
      OUT="$OUTPUT_DIR/${PACKAGE}-${VERSION}-1-${ARCH_PKG}.pkg.tar.zst"
      rm -f "$OUT" "${OUT}.sha256"
      echo "Building Arch / Omarchy package: $(basename "$OUT")..."
      "$PACKAGER" arch from-directory \
        --directory "$LINUX_PUBLISH_DIR" \
        --output "$OUT" \
        "${COMMON_LINUX_META[@]}"
      BUILT_FILES+=("$OUT")
      ;;
    deb)
      OUT="$OUTPUT_DIR/${PACKAGE}_${VERSION}_${DEB_ARCH}.deb"
      rm -f "$OUT" "${OUT}.sha256"
      echo "Building Debian / Ubuntu package: $(basename "$OUT")..."
      "$PACKAGER" deb from-directory \
        --directory "$LINUX_PUBLISH_DIR" \
        --output "$OUT" \
        "${COMMON_LINUX_META[@]}"
      BUILT_FILES+=("$OUT")
      ;;
    rpm)
      OUT="$OUTPUT_DIR/${PACKAGE}-${VERSION}-1.${RPM_ARCH}.rpm"
      rm -f "$OUT" "${OUT}.sha256"
      echo "Building Fedora / openSUSE RPM package: $(basename "$OUT")..."
      "$PACKAGER" rpm from-directory \
        --directory "$LINUX_PUBLISH_DIR" \
        --output "$OUT" \
        "${COMMON_LINUX_META[@]}"
      BUILT_FILES+=("$OUT")
      ;;
    appimage)
      OUT="$OUTPUT_DIR/Mailien-${VERSION}-${APPIMAGE_ARCH}.AppImage"
      rm -f "$OUT" "${OUT}.sha256"
      echo "Building universal Linux AppImage: $(basename "$OUT")..."
      "$PACKAGER" appimage from-directory \
        --directory "$LINUX_PUBLISH_DIR" \
        --output "$OUT" \
        "${COMMON_LINUX_META[@]}"
      chmod +x "$OUT"
      BUILT_FILES+=("$OUT")
      ;;
    win-exe)
      OUT="$OUTPUT_DIR/Mailien-${VERSION}-${WIN_RID}-setup.exe"
      rm -f "$OUT" "${OUT}.sha256"
      echo "Building Windows self-extracting installer: $(basename "$OUT")..."
      "$PACKAGER" exe from-directory \
        --directory "$WIN_PUBLISH_DIR" \
        --output "$OUT" \
        --arch "$WIN_STUB_ARCH" \
        "${COMMON_WIN_META[@]}"
      BUILT_FILES+=("$OUT")
      ;;
    win-zip)
      OUT="$OUTPUT_DIR/Mailien-${VERSION}-${WIN_RID}-portable.zip"
      rm -f "$OUT" "${OUT}.sha256"
      echo "Building Windows portable archive: $(basename "$OUT")..."
      if command -v zip >/dev/null 2>&1; then
        (cd "$WIN_PUBLISH_DIR" && zip -q -r "$OUT" .)
      else
        python3 -c '
import os, sys, zipfile
src, dst = sys.argv[1], sys.argv[2]
with zipfile.ZipFile(dst, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=6) as zf:
    for root, _, files in os.walk(src):
        for name in sorted(files):
            full = os.path.join(root, name)
            zf.write(full, os.path.relpath(full, src))
' "$WIN_PUBLISH_DIR" "$OUT"
      fi
      BUILT_FILES+=("$OUT")
      ;;
  esac
done

SUMS_FILE="$OUTPUT_DIR/SHA256SUMS.txt"
rm -f "$SUMS_FILE"
(
  cd "$OUTPUT_DIR"
  for f in "${BUILT_FILES[@]}"; do
    base="$(basename "$f")"
    sha256sum "$base" > "${base}.sha256"
    cat "${base}.sha256" >> "$SUMS_FILE"
  done
)

if [[ "$KEEP_PUBLISH" != true ]]; then
  rm -rf "$OUTPUT_DIR/publish"
fi

echo ""
echo "Built release artifacts in $OUTPUT_DIR:"
for f in "${BUILT_FILES[@]}"; do
  printf "  %-46s %s\n" "$(basename "$f")" "$(du -h "$f" | cut -f1)"
done
echo "  SHA256SUMS.txt"
