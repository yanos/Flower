# Flower

Flower is a free music player for files you already own, for Windows, macOS, Linux, iOS and Android. Play music on your device, or run Flower Server to stream your collection from a computer or NAS to the apps or a web browser. Neither requires an account, subscription, or hosted music service.

[Download Flower](https://github.com/yanos/Flower/releases/latest) · [Installation instructions](docs/GETTING-STARTED.md#get-the-app) · [Documentation](docs/README.md)

Desktop installers are on the releases page. The phone apps aren't in the app stores yet and have to be [built from source](docs/BUILDING.md#phone-apps).

## Features

- Play local music files, including MP3, FLAC, ALAC, Ogg Vorbis, Opus, and more.
- Browse albums, edit song information and artwork, and create playlists.
- Use gapless playback and an equalizer in the installed apps.
- Stream music from your own server to Flower apps or a browser, including for people you invite.
- Download songs from your server for offline listening in the installed apps.
- Optionally enable Vibe Playlists and Endless Play. Song analysis runs on your server.

## Guides

| Task | Guide |
|---|---|
| Install Flower, play local files, or join a server | [Getting started](docs/GETTING-STARTED.md) |
| Run a server and invite listeners | [Self-hosting](docs/SELF-HOSTING.md) |
| Build Flower from source | [Building](docs/BUILDING.md) |

The [documentation index](docs/README.md) lists the other guides, the technical reference and the design notes.

## Privacy

Local playback and self-hosted streaming don't need an outside music provider. Flower does contact external services for some features, including artist images and update checks. Crash reporting is enabled by default in release builds and can be turned off. See [Privacy](docs/PRIVACY.md).

## Development

[Building](docs/BUILDING.md) covers the prerequisites and commands for each platform. [Tests/README.md](Tests/README.md) describes the test suites and CI, and [CLAUDE.md](CLAUDE.md) describes the architecture.

## License

Flower is licensed under the [Apache License 2.0](LICENSE). Third-party components are listed in [NOTICE](NOTICE).
