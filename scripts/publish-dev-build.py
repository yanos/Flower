#!/usr/bin/env python3
"""Publishes a build of master to the dev channel.

Usage: scripts/publish-dev-build.py <folder of files> <commit>
       scripts/publish-dev-build.py --released <tag> <commit>

Every dev build goes to one GitHub release, tagged `dev`. The tag is made once
and never moved, so fetching it never clashes; which build is which is in the
file names (Flower-<version>-...), which is what ReleaseFeed reads.

The order is what keeps an installed copy from ever reading half a build: the
files a feed names go up first, the feeds (releases.*.json) after them, and
older builds, kept for whoever is downloading one, are dropped last. A run for
a build older than one already there (a re-run) publishes nothing.

A build of master's head is the newest there is, whatever its version, and
drops every build ranked above it. One is when a release tag is moved onto a
later commit (the release skill's step 6): a build of master made while the tag
sat lower is named after it, `0.12.0-beta.9.2`, and outranks the release of
that same code, `0.12.0-beta.9`. `--released`, from the tag's own run, drops
those once the release is out, if master's head is the tag's commit; if master
has moved on, its next build does.
"""

import importlib.util
import json
import os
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


def above(version, names):
    """The files of every build ranked above `version`."""
    return [name for name in names if (v := version_of(name)) and key(v) > key(version)]


def stale(names):
    """The files of every build but the newest few."""
    versions = sorted({v for v in map(version_of, names) if v}, key=key, reverse=True)
    dropped = set(versions[KEPT_BUILDS:])
    return [name for name in names if version_of(name) in dropped]


def gh(*arguments, check=True):
    return subprocess.run(["gh", *arguments], check=check, text=True, stdout=subprocess.PIPE)


def published():
    return [asset["name"] for asset in json.loads(gh("release", "view", TAG, "--json", "assets").stdout)["assets"]]


def is_master_head(commit):
    return gh("api", f"repos/{os.environ['GH_REPO']}/commits/master", "--jq", ".sha").stdout.strip() == commit


def delete(names):
    for name in names:
        gh("release", "delete-asset", TAG, name, "--yes")


def released(tag, commit):
    """After a tag's release: drop the dev builds that outrank it, if it is master's head."""
    version = channels.parse(tag)
    if version is None or channels.channel(version[1]) is None:
        print(f"{tag} is not offered to the dev channel")
        return
    if gh("release", "view", TAG, check=False).returncode != 0 or not is_master_head(commit):
        return
    gone = above(tag, published())
    delete(gone)
    print(f"Dropped {len(gone)} dev files ranked above {tag}")


def main():
    if sys.argv[1] == "--released":
        released(sys.argv[2], sys.argv[3])
        return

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

    head = is_master_head(commit)
    if not head and outranked(version, published()):
        print(f"A newer build than {version} is already published")
        return

    gh("release", "upload", TAG, "--clobber", *map(str, builds))
    if feeds:
        gh("release", "upload", TAG, "--clobber", *map(str, feeds))
    names = published()
    gone = above(version, names) if head else []
    delete(gone + stale([name for name in names if name not in gone]))
    print(f"Published {version}")


if __name__ == "__main__":
    main()
