#!/bin/bash
# Corrects a device framework's Info.plist that says it was built for the
# simulator (see _LabelFrameworksForDevice in Flower.iOS.csproj). Leaves any
# other file alone.
#
# Usage: label-framework-for-device.sh <Info.plist>
set -euo pipefail

plist="$1"

platform=$(plutil -extract CFBundleSupportedPlatforms.0 raw -o - "$plist" 2>/dev/null || true)
if [ "$platform" != "iPhoneSimulator" ]; then
  exit 0
fi

plutil -replace CFBundleSupportedPlatforms -json '["iPhoneOS"]' "$plist"
plutil -replace DTPlatformName -string iphoneos "$plist"

sdk=$(plutil -extract DTSDKName raw -o - "$plist" 2>/dev/null || true)
if [ -n "$sdk" ]; then
  plutil -replace DTSDKName -string "${sdk/iphonesimulator/iphoneos}" "$plist"
fi
