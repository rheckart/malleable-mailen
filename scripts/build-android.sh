#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CONFIG="Release"
INSTALL=false
LAUNCH=false
VERSION=""
OUTPUT_ARTIFACTS=false

while [[ $# -gt 0 ]]; do
  case "$1" in
    --debug) CONFIG="Debug"; shift ;;
    --release) CONFIG="Release"; shift ;;
    --version) VERSION="${2:-}"; shift 2 ;;
    --artifacts) OUTPUT_ARTIFACTS=true; shift ;;
    --install) INSTALL=true; shift ;;
    --launch) INSTALL=true; LAUNCH=true; shift ;;
    -h|--help)
      echo "Usage: $0 [--debug|--release] [--version X.Y.Z] [--artifacts] [--install] [--launch]"
      echo "  --release    Build signed Release APK (default)"
      echo "  --debug      Build signed Debug APK (faster iteration)"
      echo "  --version    Override ApplicationDisplayVersion (default: Mailien.Desktop.csproj <Version>)"
      echo "  --artifacts  Also copy signed APK and .sha256 into artifacts/"
      echo "  --install    Install the APK to a connected Android device via adb"
      echo "  --launch     Install and launch Mailien on the connected Android device"
      exit 0
      ;;
    *)
      echo "Unknown option: $1" >&2
      exit 1
      ;;
  esac
done

export ANDROID_HOME="${ANDROID_HOME:-$HOME/Android/Sdk}"
export ANDROID_SDK_ROOT="${ANDROID_SDK_ROOT:-$ANDROID_HOME}"

# .NET 11 Android requires JDK 21–25 (JDK 17 is too old; JDK 27 is not yet supported).
if [[ -z "${JAVA_HOME:-}" ]] || [[ ! -x "$JAVA_HOME/bin/java" ]] || ! "$JAVA_HOME/bin/java" -version 2>&1 | grep -qE '"(21|22|23|24|25)\.'; then
  for candidate in \
    "$HOME/.local/share/mise/installs/java"/temurin-21* \
    "$HOME/.local/share/mise/installs/java"/21* \
    "$HOME/.local/share/mise/installs/java"/temurin-25* \
    "$HOME/.local/share/mise/installs/java"/25* \
    /usr/lib/jvm/java-21-* \
    /usr/lib/jvm/java-25-*; do
    if [[ -x "$candidate/bin/java" ]]; then
      export JAVA_HOME="$candidate"
      break
    fi
  done
fi

if [[ -z "$VERSION" ]]; then
  VERSION="$(sed -nE 's|.*<Version>([0-9]+\.[0-9]+\.[0-9]+)</Version>.*|\1|p' "$ROOT_DIR/src/Mailien.Desktop/Mailien.Desktop.csproj" | head -n 1 || true)"
  VERSION="${VERSION:-1.0.0}"
fi
VERSION="${VERSION#v}"

IFS='.' read -r VER_MAJ VER_MIN VER_PAT <<< "$VERSION"
VERSION_CODE=$(( 10#${VER_MAJ:-0} * 10000 + 10#${VER_MIN:-0} * 100 + 10#${VER_PAT:-1} ))
if [[ "$VERSION_CODE" -lt 1 ]]; then
  VERSION_CODE=1
fi

MSBUILD_ARGS=(
  -f net11.0-android
  -c "$CONFIG"
  "-p:ApplicationDisplayVersion=${VERSION}"
  "-p:ApplicationVersion=${VERSION_CODE}"
)

# Use persistent release keystore for Release builds when available (required for in-place Obtainium updates).
if [[ "$CONFIG" == "Release" ]]; then
  if [[ -z "${ANDROID_KEYSTORE_PATH:-}" ]] && [[ -f "$HOME/.config/mailien/android-release.env" ]]; then
    # shellcheck disable=SC1091
    source "$HOME/.config/mailien/android-release.env"
  fi
  if [[ -n "${ANDROID_KEYSTORE_PATH:-}" ]] && [[ -f "$ANDROID_KEYSTORE_PATH" ]]; then
    MSBUILD_ARGS+=(
      -p:AndroidKeyStore=true
      "-p:AndroidSigningKeyStore=${ANDROID_KEYSTORE_PATH}"
      "-p:AndroidSigningKeyAlias=${ANDROID_KEY_ALIAS}"
      "-p:AndroidSigningStorePass=${ANDROID_KEYSTORE_PASSWORD}"
      "-p:AndroidSigningKeyPass=${ANDROID_KEY_PASSWORD}"
    )
    echo "Signing Release APK with release keystore: $ANDROID_KEYSTORE_PATH (alias: $ANDROID_KEY_ALIAS)"
  fi
fi

echo "Using ANDROID_HOME=$ANDROID_HOME"
echo "Using JAVA_HOME=${JAVA_HOME:-<unset>}"
echo "Building Mailien Android v${VERSION} (versionCode ${VERSION_CODE}, ${CONFIG})"

dotnet build "$ROOT_DIR/src/Mailien.Mobile/Mailien.Mobile.csproj" "${MSBUILD_ARGS[@]}"

APK_PATH="$ROOT_DIR/src/Mailien.Mobile/bin/$CONFIG/net11.0-android/com.mailien.mobile-Signed.apk"
if [[ ! -f "$APK_PATH" ]]; then
  echo "Expected signed APK not found at: $APK_PATH" >&2
  exit 1
fi

echo "Built APK: $APK_PATH"

if [[ "$OUTPUT_ARTIFACTS" == true ]]; then
  mkdir -p "$ROOT_DIR/artifacts"
  OUT_NAME="Mailien-${VERSION}-android.apk"
  cp "$APK_PATH" "$ROOT_DIR/artifacts/$OUT_NAME"
  (cd "$ROOT_DIR/artifacts" && sha256sum "$OUT_NAME" > "${OUT_NAME}.sha256")
  echo "Artifact: $ROOT_DIR/artifacts/$OUT_NAME"
fi

if [[ "$INSTALL" == true ]]; then
  if ! command -v adb >/dev/null 2>&1; then
    echo "adb not found in PATH." >&2
    exit 1
  fi
  adb install -r "$APK_PATH"
  if [[ "$LAUNCH" == true ]]; then
    adb shell monkey -p com.mailien.mobile -c android.intent.category.LAUNCHER 1 >/dev/null
    echo "Launched Mailien (com.mailien.mobile)."
  fi
fi
