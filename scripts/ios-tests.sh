#!/bin/bash
# Runs the shared client suites on an iOS Simulator and answers with an exit code.
#
# The shared, headless UI and decoding suites compiled into one test assembly
# for Mono on iOS, with a sandboxed filesystem and iOS native libraries.
# ios-decoding-tests.sh additionally exercises decoding under NativeAOT.
#
#   scripts/ios-tests.sh                           # newest iPhone, newest iOS
#   scripts/ios-tests.sh "iPhone 17 Pro"           # by name
#   IOS_SIMULATOR_RUNTIME=26 scripts/ios-tests.sh  # newest iPhone on iOS 26
#   FLOWER_TEST_ARGS="-class Flower.Tests.Playlists.PlaylistTests" scripts/ios-tests.sh
#   FLOWER_TEST_SHARD=1/2 scripts/ios-tests.sh     # half the test classes
#
# FLOWER_TEST_ARGS is passed to xunit as extra command-line arguments.
# FLOWER_TEST_SHARD picks the classes whose names hash to one shard of several
# (AppDelegate.ShardArguments); CI runs each shard on its own runner.
#
# The app always reports verbosely - every test's start and finish - so that a
# run which hangs can name the test that never came back. What is printed here
# is the part worth reading: failures with their messages, the summary, and
# for a run that never finished, the tests that started and did not.
set -euo pipefail
cd "$(dirname "$0")/.."
. scripts/lib/ios-simulator.sh

ios_simulator_boot "${1:-}"

ios_simulator_build Tests/Flower.Tests.iOS/Flower.Tests.iOS.csproj \
  Tests/Flower.Tests.iOS Tests/Flower.Tests.iOS.Suite Tests/Flower.Tests.Decoding.Scenarios Flower Flower.Core

# The transcript minus the per-test STARTING/FINISHED lines, then any test that
# started and never finished - which, for a run that timed out, is the answer.
summarize() {
  grep -vE '\[(STARTING|FINISHED)\]' "$1"

  local unfinished
  unfinished=$(sed -nE 's/^ +(.*) \[STARTING\]$/+ \1/p; s/^ +(.*) \[FINISHED\] Time: .*$/- \1/p' "$1" |
    awk '{ name = substr($0, 3) } /^\+/ { open[name] = 1 } /^-/ { delete open[name] } END { for (n in open) print "    " n }')
  if [ -n "$unfinished" ]; then
    echo "==> Started and never finished:"
    echo "$unfinished"
  fi

  # Where the run's time went, from the same lines. The time is written in
  # the simulator's locale, so a decimal comma is read as a point.
  local times
  times=$(sed -nE 's/^ +(.*) \[FINISHED\] Time: ([0-9.,]+)s$/\2 \1/p' "$1" |
    awk '{ t = $1; gsub(",", ".", t); $1 = ""; printf "%.2f%s\n", t, $0 }')
  if [ -n "$times" ]; then
    echo "==> Slowest tests:"
    echo "$times" | sort -rn | awk "NR <= 15" | sed 's/^/    /'
    echo "==> Slowest classes:"
    echo "$times" | awk '{ name = $2; sub(/\(.*/, "", name); sub(/\.[^.]*$/, "", name); sum[name] += $1; n[name]++ }
      END { for (c in sum) printf "%.2f %4d tests  %s\n", sum[c], n[c], c }' | sort -rn | awk "NR <= 15" | sed 's/^/    /'
  fi

  # Collections run in parallel and the tests in one run in turn, so the
  # longest collection is the least a run can take - PlatformDataDirectory's,
  # usually. From xunit's report, which the app writes beside the transcript.
  local report
  report="$(dirname "$1")/flower-tests.xml"
  if [ -f "$report" ]; then
    echo "==> Longest collections:"
    grep -o '<collection [^>]*>' "$report" |
      sed -E 's/.* name="(Test collection for )?([^"( ]*)[^"]*".* time="([0-9.]+)".* total="([0-9]+)".*/\3 \4 \2/' |
      sort -rn | awk 'NR <= 6 { printf "    %.2f %4d tests  %s\n", $1, $2, $3 }'
  fi
}

# Required, as everywhere the decode checks run: without it a façade that will
# not load makes DecodeScenariosTests check nothing and pass.
export SIMCTL_CHILD_FLOWER_REQUIRE_DECODERS=FFmpeg
export SIMCTL_CHILD_FLOWER_TEST_ARGS="${FLOWER_TEST_ARGS:-}"
export SIMCTL_CHILD_FLOWER_TEST_SHARD="${FLOWER_TEST_SHARD:-}"

# About two minutes of tests on an Apple Silicon Mac. The ceiling is for a
# CI runner, which is slower, and is there to turn a hang into a failure rather
# than to be reached. Runners on the one xcode-27 image ran the same commit's
# suite in 4, 9 and 20 minutes on 2026-11-20, building it in 12, 17 and 25
# alongside, so the speed is the machine's: 20 minutes was a ceiling a slow
# runner could reach without anything hanging.
ios_simulator_run \
  Tests/Flower.Tests.iOS/bin/Release/net10.0-ios27.0/iossimulator-arm64/Flower.Tests.iOS.app \
  com.yanos.flower.tests flower-tests.log 'FLOWER-TESTS ' 2400 summarize

if [ "$IOS_TALLY" != "FLOWER-TESTS exit 0" ]; then
  exit 1
fi
