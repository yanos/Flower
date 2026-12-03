#!/usr/bin/env python3
"""Which dev builds are kept, and which are never published over."""
import importlib.util
from pathlib import Path

spec = importlib.util.spec_from_file_location("dev", Path(__file__).with_name("publish-dev-build.py"))
dev = importlib.util.module_from_spec(spec)
spec.loader.exec_module(dev)


def build(version):
    return [
        f"Flower-{version}-macos-arm64.dmg", f"Flower-{version}-linux-x64.AppImage",
        f"Flower-{version}-win-x64-Setup.exe", f"Flower-{version}-server.tar.gz",
        f"Flower.Desktop-{version}-full.nupkg", f"Flower.Desktop-{version}-linux-full.nupkg",
    ]


feeds = ["releases.win.json", "releases.linux.json"]
for name in build("0.12.0-beta.7.9"):
    assert dev.version_of(name) == "0.12.0-beta.7.9", name
assert all(dev.version_of(name) is None for name in feeds)

# By version, not by name: .10 is newer than .9, and a later alpha than a beta.
names = feeds + build("0.12.0-beta.7.10") + build("0.12.0-beta.7.9") + build("0.12.0-beta.7.8") + build("0.12.1-alpha.0.1")
assert sorted(dev.stale(names)) == sorted(build("0.12.0-beta.7.8")), dev.stale(names)
assert dev.stale(feeds + build("1.0.0")) == []

assert dev.outranked("0.12.0-beta.7.9", build("0.12.0-beta.7.10"))
assert not dev.outranked("0.12.0-beta.7.10", build("0.12.0-beta.7.10") + feeds)
# A build of master made while a tag sat lower outranks the tag's own release
# once the tag is moved onto it, and the build after it.
moved = feeds + build("0.12.0-beta.9.2") + build("0.12.0-beta.7.24")
assert sorted(dev.above("v0.12.0-beta.9", moved)) == sorted(build("0.12.0-beta.9.2"))
assert sorted(dev.above("0.12.0-beta.9.1", moved)) == sorted(build("0.12.0-beta.9.2"))
assert dev.above("0.12.0-beta.9.2", moved) == []
assert dev.above("0.12.0", build("0.12.1-alpha.0.1") + build("0.12.0-beta.9.2")) == build("0.12.1-alpha.0.1")
print("Dev build publishing passed")
