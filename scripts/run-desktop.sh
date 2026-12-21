#!/bin/bash
# Runs the desktop head for this OS: Flower.MacOS on a Mac, Flower.Desktop on
# Windows (Git Bash) and Linux. Arguments go to `dotnet run`:
#
#   scripts/run-desktop.sh                 # Debug
#   scripts/run-desktop.sh -c Release
#   scripts/run-desktop.sh --desktop       # Flower.Desktop even on a Mac
#
# Flower.MacOS needs the macos workload (`dotnet workload install macos`).

set -euo pipefail

repo="$(cd "$(dirname "$0")/.." && pwd)"

project=
if [[ "${1:-}" == --desktop ]]; then
    project=Flower.Desktop
    shift
fi

if [[ -z "$project" ]]; then
    case "$(uname -s)" in
        Darwin) project=Flower.MacOS ;;
        Linux|MINGW*|MSYS*|CYGWIN*) project=Flower.Desktop ;;
        *)
            echo "error: no desktop head for $(uname -s)" >&2
            exit 1
            ;;
    esac
fi

echo "Running $project"
exec dotnet run --project "$repo/$project/$project.csproj" "$@"
