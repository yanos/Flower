#!/bin/bash
# Packages the server as the file an administrator's app installs on it:
#
#   scripts/package-server.sh         # Flower-<version>-server.tar.gz
#   scripts/package-server.sh <dir>   # ...into <dir> rather than artifacts/installers
#
# The same publish docker/Dockerfile makes, browser UI included, which a server
# downloads into its data directory and restarts into (ServerUpdates). Linux
# only, like the image: the native libraries are the build host's. It is
# architecture-neutral otherwise, so one file serves amd64 and arm64.
# Needs the wasm-tools workload.

set -euo pipefail

repo="$(cd "$(dirname "$0")/.." && pwd)"
out="${1:-$repo/artifacts/installers}"

if [[ "$(uname -s)" != Linux ]]; then
    echo "error: the server package is built on Linux - see this script's header" >&2
    exit 1
fi

csproj="$repo/Flower.Server/Flower.Server.csproj"
mkdir -p "$out"
out="$(cd "$out" && pwd)"

# MinVer's own answer, as in package-desktop.sh.
dotnet restore "$csproj" >/dev/null
version="$(dotnet msbuild "$csproj" -target:MinVer -getProperty:Version | tr -d "\r")"
echo "Packaging Flower.Server $version"

publish="$repo/Flower.Server/obj/package-server"
rm -rf "$publish"
dotnet publish "$csproj" -c Release -p:FlowerReleaseBuild=true -o "$publish" --nologo

# A skipped wasm-tools build, or a missing decoder, publishes without a word.
for file in Flower.Server.dll Flower.Server.runtimeconfig.json wwwroot/index.html; do
    if [[ ! -s "$publish/$file" ]]; then
        echo "error: the publish has no $file" >&2
        exit 1
    fi
done
if [[ -z "$(find "$publish" -name 'libffaudio.so' -print -quit)" ]]; then
    echo "error: the publish has no libffaudio.so, so it could not analyse songs" >&2
    exit 1
fi

target="$out/Flower-$version-server.tar.gz"
tar -czf "$target" -C "$publish" .
echo "Wrote $target"
