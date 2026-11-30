#!/usr/bin/env python3
"""Publishes a build of master to the dev channel.

Usage: scripts/publish-dev-build.py <folder of files> <commit>

Every dev build goes to one GitHub release, tagged `dev`. The tag is made once
and never moved, so fetching it never clashes; which build is which is in the
file names (Flower-<version>-...), which is what ReleaseFeed reads.

The order is what keeps an installed copy from ever reading half a build: the
files a feed names go up first, the feeds (releases.*.json) after them, and
older builds, kept for whoever is downloading one, are dropped last. A run for
a build older than one already there (a re-run) publishes nothing.
"""

import importlib.util
import json
from pathlib import Path
import re
import subprocess
import sys

TAG = "dev"
KEPT_BUILDS = 3

NAME = re.compile(
    r"Flower(?:\.Desktop)?-(?P<version>.+?)"
    r"(?:-macos-arm64\.dmg|-linux-x64\.AppImage|-win-x64-Setup\.exe|-server\.tar\.gz|(?:-linux)?-full\.nupkg)")

spec = importlib.util.spec_from_file_location("channels", Path(__file__).with_name("image-channels.py"))
channels = importlib.util.module_from_spec(spec)
spec.loader.exec_module(channels)


def version_of(name):
    match = NAME.fullmatch(name)
    if not match or channels.parse(match["version"]) is None:
        return None
    return match["version"]


def key(version):
    return channels.key(channels.parse(version))


def outranked(version, names):
    """Whether a newer build than `version` is already published."""
    return any(key(v) > key(version) for v in map(version_of, names) if v)


def stale(names):
    """The files of every build but the newest few."""
    versions = sorted({v for v in map(version_of, names) if v}, key=key, reverse=True)
    dropped = set(versions[KEPT_BUILDS:])
    return [name for name in names if version_of(name) in dropped]


def gh(*arguments, check=True):
    return subprocess.run(["gh", *arguments], check=check, text=True, stdout=subprocess.PIPE)


def published():
    return [asset["name"] for asset in json.loads(gh("release", "view", TAG, "--json", "assets").stdout)["assets"]]


def main():
    folder, commit = Path(sys.argv[1]), sys.argv[2]
    files = sorted(path for path in folder.iterdir() if path.is_file())
    builds = [path for path in files if version_of(path.name)]
    feeds = [path for path in files if path not in builds]
    versions = {version_of(path.name) for path in builds}
    if len(versions) != 1:
        sys.exit(f"error: expected the files of one version, found: {sorted(versions)}")
    version = versions.pop()

    if gh("release", "view", TAG, check=False).returncode != 0:
        gh("release", "create", TAG, "--target", commit, "--prerelease", "--title", "Dev builds",
           "--notes", "The latest builds of master that passed every test. They can be broken. "
                      "Flower's Dev update channel installs them.")

    if outranked(version, published()):
        print(f"A newer build than {version} is already published")
        return

    gh("release", "upload", TAG, "--clobber", *map(str, builds))
    if feeds:
        gh("release", "upload", TAG, "--clobber", *map(str, feeds))
    for name in stale(published()):
        gh("release", "delete-asset", TAG, name, "--yes")
    print(f"Published {version}")


if __name__ == "__main__":
    main()
