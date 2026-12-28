#!/usr/bin/env bash
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PROJECT_PATH="$REPO_ROOT/src/Mailien.Desktop/Mailien.Desktop.csproj"
ICON_PATH="$REPO_ROOT/assets/icon.png"

ARCH="x64"
PACKAGE="mailien"
VERSION=""
PKGREL="1"
OUTPUT_DIR="$REPO_ROOT/artifacts"

usage() {
  cat <<'EOF'
Usage: scripts/package-arch.sh [options]

Options:
  --arch <x64|arm64>     Target architecture (default: x64)
  --version <ver>        Package version, optionally with -pkgrel (e.g. 0.8.8 or 0.8.8-2)
  --pkgrel <n>           Arch package release number (default: 1)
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
    --pkgrel)
      PKGREL="${2:-}"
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

if [[ "$VERSION" == *-* ]]; then
  PKGREL="${VERSION##*-}"
  VERSION="${VERSION%-*}"
fi

if [[ -z "$PKGREL" ]] || [[ ! "$PKGREL" =~ ^[0-9]+$ ]]; then
  echo "Error: Invalid pkgrel '$PKGREL' (expected a non-negative integer)." >&2
  exit 1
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
OUT_PKG="$OUTPUT_DIR/${PACKAGE}-${VERSION}-${PKGREL}-${ARCH_PKG}.pkg.tar.zst"

mkdir -p "$OUTPUT_DIR"
rm -rf "$PUBLISH_DIR" "$OUT_PKG" "${OUT_PKG}.sha256"

echo "Publishing Mailien ($RID, NativeAOT, v$VERSION)..."
dotnet publish "$PROJECT_PATH" \
  -c Release \
  -r "$RID" \
  -p:PublishAot=true \
  -p:StripSymbols=true \
  -p:CopyOutputSymbolsToPublishDirectory=false \
  -p:PublishDocumentationFiles=false \
  -p:DebugType=none \
  -p:DebugSymbols=false \
  -p:NativeDebugSymbols=false \
  -p:Version="$VERSION" \
  -o "$PUBLISH_DIR"
rm -f "$PUBLISH_DIR"/*.dbg "$PUBLISH_DIR"/*.pdb "$PUBLISH_DIR"/*.xml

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

if [[ "$PKGREL" != "1" ]]; then
  echo "Rewriting Arch pkgrel to ${VERSION}-${PKGREL} in .PKGINFO and .MTREE..."
  python3 - "$OUT_PKG" "$VERSION" "$PKGREL" <<'PY'
import gzip, hashlib, io, os, re, subprocess, sys, tarfile, tempfile

pkg_path, version, pkgrel = sys.argv[1], sys.argv[2], sys.argv[3]
old_pkgver = f"{version}-1"
new_pkgver = f"{version}-{pkgrel}"

raw_tar = subprocess.run(["zstd", "-dc", pkg_path], check=True, stdout=subprocess.PIPE).stdout

entries = []
new_pkginfo_bytes = None
with tarfile.open(fileobj=io.BytesIO(raw_tar), mode="r:") as tf:
    for member in tf.getmembers():
        data = tf.extractfile(member).read() if member.isfile() else None
        if member.name.removeprefix("./") == ".PKGINFO" and data is not None:
            text = data.decode("utf-8")
            updated_text, count = re.subn(
                rf"^pkgver = {re.escape(old_pkgver)}$",
                f"pkgver = {new_pkgver}",
                text,
                count=1,
                flags=re.MULTILINE,
            )
            if count != 1:
                raise RuntimeError(f"Expected 'pkgver = {old_pkgver}' in .PKGINFO, got:\n{text}")
            new_pkginfo_bytes = updated_text.encode("utf-8")
            data = new_pkginfo_bytes
            member.size = len(data)
        entries.append((member, data))

if new_pkginfo_bytes is None:
    raise RuntimeError(".PKGINFO not found in package archive.")

pkginfo_size = len(new_pkginfo_bytes)
pkginfo_md5 = hashlib.md5(new_pkginfo_bytes).hexdigest()
pkginfo_sha256 = hashlib.sha256(new_pkginfo_bytes).hexdigest()

for member, data in entries:
    if member.name.removeprefix("./") == ".MTREE" and data is not None:
        was_gzipped = data[:2] == b"\x1f\x8b"
        mtree_text = (gzip.decompress(data) if was_gzipped else data).decode("utf-8")
        def replace_line(m):
            line = m.group(0)
            line = re.sub(r"\bsize=\d+", f"size={pkginfo_size}", line)
            line = re.sub(r"\bmd5digest=[0-9a-f]+", f"md5digest={pkginfo_md5}", line)
            line = re.sub(r"\bsha256digest=[0-9a-f]+", f"sha256digest={pkginfo_sha256}", line)
            return line
        updated_mtree, count = re.subn(
            r"^\./\.PKGINFO\b.*$",
            replace_line,
            mtree_text,
            count=1,
            flags=re.MULTILINE,
        )
        if count != 1:
            raise RuntimeError("Expected './.PKGINFO' entry in .MTREE.")
        updated_bytes = updated_mtree.encode("utf-8")
        new_data = gzip.compress(updated_bytes, mtime=int(member.mtime)) if was_gzipped else updated_bytes
        member.size = len(new_data)
        idx = entries.index((member, data))
        entries[idx] = (member, new_data)
        break
else:
    raise RuntimeError(".MTREE not found in package archive.")

buf = io.BytesIO()
with tarfile.open(fileobj=buf, mode="w:", format=tarfile.PAX_FORMAT) as tf:
    for member, data in entries:
        tf.addfile(member, io.BytesIO(data) if data is not None else None)

fd, tmp_path = tempfile.mkstemp(prefix=".mailien-pkg-", suffix=".pkg.tar.zst", dir=os.path.dirname(pkg_path))
os.close(fd)
try:
    subprocess.run(
        ["zstd", "-19", "-T0", "-f", "-o", tmp_path],
        input=buf.getvalue(),
        check=True,
    )
    os.chmod(tmp_path, 0o644)
    os.replace(tmp_path, pkg_path)
except BaseException:
    if os.path.exists(tmp_path):
        os.unlink(tmp_path)
    raise
PY
fi

(
  cd "$(dirname "$OUT_PKG")"
  sha256sum "$(basename "$OUT_PKG")" > "$(basename "$OUT_PKG").sha256"
)
rm -rf "$PUBLISH_DIR"

SIZE="$(du -h "$OUT_PKG" | cut -f1)"
echo ""
echo "Package ready: $OUT_PKG ($SIZE)"
echo "Checksum:      ${OUT_PKG}.sha256"
echo ""
echo "To install on another Arch / Omarchy machine:"
echo "  sudo pacman -U $(basename "$OUT_PKG")"
