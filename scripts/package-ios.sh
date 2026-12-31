#!/bin/bash
# Builds Flower.iOS for the App Store and TestFlight:
#
#   scripts/package-ios.sh             # Flower-<version>-<build>.ipa, to check or upload by hand
#   scripts/package-ios.sh --upload    # sends it to App Store Connect
#   scripts/package-ios.sh --archive   # stops at the .xcarchive; never contacts Apple
#
# --retry <n> adds a last part to the build number, for uploading the same
# commit again: Apple refuses a number it has already seen.
#
# Output goes to artifacts/ios.
#
# The app is archived with the development identity deploy-ios-device.sh uses,
# then Xcode signs it again for the store. That step talks to Apple as the
# account in Xcode > Settings > Accounts, and creates the distribution
# certificate and App Store profile if there are none, so neither has to be
# made or installed by hand. It needs a paid membership, and --upload needs the
# app to exist in App Store Connect.
#
# Set SENTRY_AUTH_TOKEN, or this build's crashes stay without file and line
# (Directory.Build.targets).
set -euo pipefail
cd "$(dirname "$0")/.."
. scripts/lib/ios-device.sh

MODE=export
RETRY=""
USAGE="Usage: $(basename "$0") [--archive | --upload] [--retry <n>]"

while [ $# -gt 0 ]; do
  case "$1" in
    --archive)
      MODE=archive
      ;;
    --upload)
      MODE=upload
      ;;
    --retry)
      RETRY="${2:-}"
      if ! [[ "$RETRY" =~ ^[1-9][0-9]*$ ]]; then
        echo "--retry takes a whole number, from 1." >&2
        exit 1
      fi
      shift
      ;;
    -h|--help)
      echo "$USAGE"
      exit 0
      ;;
    *)
      echo "Unknown option: $1" >&2
      echo "$USAGE" >&2
      exit 1
      ;;
  esac
  shift
done

if [ "$(git rev-parse --is-shallow-repository)" = true ]; then
  echo "A shallow clone has no version and no build number - run git fetch --unshallow." >&2
  exit 1
fi

ios_resolve_team

if [ -z "${SENTRY_AUTH_TOKEN:-}" ]; then
  echo "warning: SENTRY_AUTH_TOKEN is not set, so this build's crashes won't be symbolicated" >&2
fi

echo "==> Cleaning obj/bin (see deploy-ios-device.sh for why)"
rm -rf Flower.iOS/obj Flower.iOS/bin Flower/obj Flower/bin

# MinVer's own answer, as in package-desktop.sh.
PROJECT=Flower.iOS/Flower.iOS.csproj
dotnet restore "$PROJECT" -r ios-arm64 -p:FlowerNativeAot=true >/dev/null
VERSION=$(dotnet msbuild "$PROJECT" -target:MinVer -getProperty:Version -p:RuntimeIdentifier=ios-arm64)

# App Store Connect wants a version of numbers only and a build number higher
# than the last one. The commit count rises on its own. The second part tells a
# pre-release (.0) from the release (.1) tagged on the same commit, both to
# Apple and to crash reporting (CrashReportScanner.DescribeMetricKitCrash).
STORE_VERSION="${VERSION%%[-+]*}"
BUILD_NUMBER=$(git rev-list --count HEAD)
case "$VERSION" in
  *-*) BUILD_NUMBER="$BUILD_NUMBER.0" ;;
  *)   BUILD_NUMBER="$BUILD_NUMBER.1" ;;
esac
BUILD_NUMBER="$BUILD_NUMBER${RETRY:+.$RETRY}"
if ! [[ "$STORE_VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
  echo "MinVer gave '$VERSION', which is not a version App Store Connect accepts." >&2
  exit 1
fi

OUT="$PWD/artifacts/ios"
NAME="Flower-$VERSION-$BUILD_NUMBER"
ARCHIVE="$OUT/$NAME.xcarchive"
mkdir -p "$OUT"
rm -rf "$ARCHIVE"

echo "==> Archiving Flower $VERSION as $STORE_VERSION ($BUILD_NUMBER)"
dotnet publish "$PROJECT" -c Release -r ios-arm64 \
  -p:FlowerNativeAot=true \
  -p:FlowerStoreVersion="$STORE_VERSION" \
  -p:ApplicationVersion="$BUILD_NUMBER" \
  -p:BuildIpa=false \
  -p:ArchiveOnBuild=true \
  -p:ArchiveDir="$ARCHIVE"

APP="$ARCHIVE/Products/Applications/Flower.iOS.app"
if [ ! -d "$APP" ]; then
  echo "The build finished but left no app in $ARCHIVE" >&2
  exit 1
fi

# What App Store Connect would refuse, checked here because it only answers
# after the upload, by email.
if grep -rl --include=Info.plist iPhoneSimulator "$APP" >&2; then
  echo "error: the files above still name the simulator" >&2
  exit 1
fi
for framework in ffaudio miniaudio flowerbridge libSkiaSharp libHarfBuzzSharp; do
  if [ ! -d "$APP/Frameworks/$framework.framework" ]; then
    echo "error: the app has no $framework.framework" >&2
    exit 1
  fi
done
codesign --verify --deep --strict "$APP"
echo "==> Archived $ARCHIVE"

if [ "$MODE" = archive ]; then
  exit 0
fi

# Xcode would otherwise pick its own build number on upload.
WORK=$(mktemp -d)
trap 'rm -rf "$WORK"' EXIT
OPTIONS="$WORK/ExportOptions.plist"
plutil -create xml1 "$OPTIONS"
plutil -insert method -string app-store-connect "$OPTIONS"
plutil -insert destination -string "$MODE" "$OPTIONS"
plutil -insert signingStyle -string automatic "$OPTIONS"
plutil -insert teamID -string "$TEAM_ID" "$OPTIONS"
plutil -insert manageAppVersionAndBuildNumber -bool NO "$OPTIONS"

if [ "$MODE" = upload ]; then
  echo "==> Signing for the App Store and uploading"
else
  echo "==> Signing for the App Store"
fi
if ! xcodebuild -exportArchive -archivePath "$ARCHIVE" \
     -exportPath "$WORK/export" -exportOptionsPlist "$OPTIONS" \
     -allowProvisioningUpdates; then
  echo >&2
  echo "Xcode could not sign or upload the archive. If it is asking to authenticate," >&2
  echo "open Xcode > Settings > Accounts. An upload also needs the app to exist in" >&2
  echo "App Store Connect, as $FLOWER_BUNDLE_ID." >&2
  exit 1
fi

if [ "$MODE" = upload ]; then
  echo "==> Uploaded $STORE_VERSION ($BUILD_NUMBER). It appears in TestFlight once Apple has processed it."
  exit 0
fi

mv "$WORK/export/"*.ipa "$OUT/$NAME.ipa"
echo "==> Wrote $OUT/$NAME.ipa"
