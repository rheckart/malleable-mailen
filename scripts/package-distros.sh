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
(NativeAOT on native host OS; trimmed single-file ReadyToRun fallback when cross-publishing).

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
  CSPROJ_VER="$(sed -nE 's|.*<Version>([0-9]+\.[0-9]+\.[0-9]+)</Version>.*|\1|p' "$PROJECT_PATH" | head -n 1 || true)"
  LATEST_TAG="$(git -C "$REPO_ROOT" tag -l 'v*' --sort=-v:refname 2>/dev/null | grep -E '^v[0-9]+\.[0-9]+\.[0-9]+$' | head -n 1 || true)"
  if [[ -z "$LATEST_TAG" ]]; then
    VERSION="${CSPROJ_VER:-0.8.8}"
  else
    LATEST_VER="${LATEST_TAG#v}"
    IFS='.' read -r MAJ MIN PAT <<< "$LATEST_VER"
    BUMPED_VER="${MAJ}.${MIN}.$((PAT + 1))"
    if [[ -n "$CSPROJ_VER" ]] && [[ "$(printf '%s\n%s\n' "$LATEST_VER" "$CSPROJ_VER" | sort -V | tail -n 1)" == "$CSPROJ_VER" ]] && [[ "$CSPROJ_VER" != "$LATEST_VER" ]]; then
      VERSION="$CSPROJ_VER"
    else
      VERSION="$BUMPED_VER"
    fi
  fi
fi

UNAME_S="$(uname -s)"
IS_LINUX_HOST=false
IS_WINDOWS_HOST=false
case "$UNAME_S" in
  Linux*) IS_LINUX_HOST=true ;;
  MINGW*|MSYS*|CYGWIN*) IS_WINDOWS_HOST=true ;;
esac

if command -v dotnetpackager >/dev/null 2>&1; then
  PACKAGER="dotnetpackager"
elif [[ -x "$HOME/.dotnet/tools/dotnetpackager" ]]; then
  PACKAGER="$HOME/.dotnet/tools/dotnetpackager"
elif [[ -x "$HOME/.dotnet/tools/dotnetpackager.exe" ]]; then
  PACKAGER="$HOME/.dotnet/tools/dotnetpackager.exe"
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
  if [[ "$IS_LINUX_HOST" == true ]]; then
    echo "Publishing Mailien ($LINUX_RID, NativeAOT, v$VERSION)..."
    dotnet publish "$PROJECT_PATH" \
      -c Release \
      -r "$LINUX_RID" \
      -p:PublishAot=true \
      -p:StripSymbols=true \
      -p:CopyOutputSymbolsToPublishDirectory=false \
      -p:PublishDocumentationFiles=false \
      -p:DebugType=none \
      -p:DebugSymbols=false \
      -p:NativeDebugSymbols=false \
      -p:Version="$VERSION" \
      -o "$LINUX_PUBLISH_DIR"
    rm -f "$LINUX_PUBLISH_DIR"/*.dbg "$LINUX_PUBLISH_DIR"/*.pdb "$LINUX_PUBLISH_DIR"/*.xml
  else
    echo "Publishing Mailien ($LINUX_RID, trimmed single-file ReadyToRun fallback — NativeAOT requires Linux host, v$VERSION)..."
    dotnet publish "$PROJECT_PATH" \
      -c Release \
      -r "$LINUX_RID" \
      --self-contained true \
      -p:PublishAot=false \
      -p:PublishSingleFile=true \
      -p:EnableCompressionInSingleFile=true \
      -p:PublishTrimmed=true \
      -p:TrimMode=partial \
      -p:PublishReadyToRun=true \
      -p:PublishDocumentationFiles=false \
      -p:DebugType=none \
      -p:DebugSymbols=false \
      -p:Version="$VERSION" \
      -o "$LINUX_PUBLISH_DIR"
  fi
  if [[ ! -x "$LINUX_PUBLISH_DIR/mailien" ]]; then
    echo "Error: expected Linux executable '$LINUX_PUBLISH_DIR/mailien' was not produced." >&2
    exit 1
  fi
fi

if [[ "$NEED_WIN" == true ]]; then
  rm -rf "$WIN_PUBLISH_DIR"
  if [[ "$IS_WINDOWS_HOST" == true ]]; then
    echo "Publishing Mailien ($WIN_RID, NativeAOT, v$VERSION)..."
    dotnet publish "$PROJECT_PATH" \
      -c Release \
      -r "$WIN_RID" \
      -p:PublishAot=true \
      -p:CopyOutputSymbolsToPublishDirectory=false \
      -p:PublishDocumentationFiles=false \
      -p:DebugType=none \
      -p:DebugSymbols=false \
      -p:NativeDebugSymbols=false \
      -p:Version="$VERSION" \
      -o "$WIN_PUBLISH_DIR"
    rm -f "$WIN_PUBLISH_DIR"/*.dbg "$WIN_PUBLISH_DIR"/*.pdb "$WIN_PUBLISH_DIR"/*.xml
  else
    echo "Publishing Mailien ($WIN_RID, trimmed single-file ReadyToRun fallback — NativeAOT requires Windows host, v$VERSION)..."
    dotnet publish "$PROJECT_PATH" \
      -c Release \
      -r "$WIN_RID" \
      --self-contained true \
      -p:PublishAot=false \
      -p:PublishSingleFile=true \
      -p:EnableCompressionInSingleFile=true \
      -p:PublishTrimmed=true \
      -p:TrimMode=partial \
      -p:PublishReadyToRun=true \
      -p:PublishDocumentationFiles=false \
      -p:DebugType=none \
      -p:DebugSymbols=false \
      -p:Version="$VERSION" \
      -o "$WIN_PUBLISH_DIR"
  fi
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
      elif command -v python3 >/dev/null 2>&1; then
        python3 -c '
import os, sys, zipfile
src, dst = sys.argv[1], sys.argv[2]
with zipfile.ZipFile(dst, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=6) as zf:
    for root, _, files in os.walk(src):
        for name in sorted(files):
            full = os.path.join(root, name)
            zf.write(full, os.path.relpath(full, src))
' "$WIN_PUBLISH_DIR" "$OUT"
      elif command -v python >/dev/null 2>&1; then
        python -c '
import os, sys, zipfile
src, dst = sys.argv[1], sys.argv[2]
with zipfile.ZipFile(dst, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=6) as zf:
    for root, _, files in os.walk(src):
        for name in sorted(files):
            full = os.path.join(root, name)
            zf.write(full, os.path.relpath(full, src))
' "$WIN_PUBLISH_DIR" "$OUT"
      else
        powershell.exe -NoProfile -Command "Compress-Archive -Path '$WIN_PUBLISH_DIR/*' -DestinationPath '$OUT' -Force"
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
