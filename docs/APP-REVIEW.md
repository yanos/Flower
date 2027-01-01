# App Review

Apple's reviewers need to see Flower working, and the app starts empty. They
pair with a public demo server, using one invite that stays valid.

## Set up the demo server

Use a machine of its own, never the one with your library: anyone who has the
invite can listen to everything on it.

You need:

- A Linux server with Docker, and ports 80 and 443 open.
- A hostname pointing at it. Don't use a bare IPv4 address: Apple tests on
  IPv6-only networks, where one may not connect.
- Three to five albums with cover art that you may stream publicly, such as
  CC0 or CC BY. Record each one's source and licence below.
- A server image that has `StandingInviteCode`: the first release after
  v0.12.0, or one built from source.

From the repository's `docker/` directory on that machine:

```bash
cat > .env <<EOF
FLOWER_HOSTNAME=demo.example.com
FLOWER_MUSIC=/srv/demo-music
FLOWER_DEMO_CODE=$(openssl rand -hex 16)
EOF
docker compose -f docker-compose.yml -f docker-compose.caddy.yml -f docker-compose.demo.yml up -d
docker compose logs flower
```

The log shows two things:

- **An administrator code**, valid for ten minutes. Pair your own device with it, and don't use the standing invite on that device: pairing again makes it a listener.
- **The standing invite**, a `flower://pair` link, for the review notes. It
  admits listeners only.

Keep `.env` and the `flower-data` volume. A new code or server identity breaks
the link you already gave Apple.

## Keep it running

- It has to be up for every review, updates included, not only the first.
- Each reviewer appears as a new device. Revoke old ones now and then; the
  invite still works for the next.
- Paired phones send this server their diagnostic logs and what they are
  playing, as with any server ([Privacy](PRIVACY.md)).
- To close it, delete the `Flower__StandingInviteCode` line from
  `docker-compose.demo.yml`, run the same `docker compose … up -d` again, and
  revoke the devices it admitted.

## Review notes

Draft for App Store Connect's **App Review Information → Notes**. Replace the
link, then follow the notes yourself on an iPhone with Wi-Fi off before
submitting.

```text
Flower is a music player for files people already own. It has no accounts, no
purchases and no ads, and it does not sell or host music. It plays files stored
on the device, or streams them from a server the user runs at home.

For this review we run a demo server with music licensed for public streaming.
No sign-in is needed.

TO CONNECT
1. Copy this link on the test device:
   flower://pair?host=REPLACE&code=REPLACE&fp=REPLACE
2. Open Flower. On the empty Home screen, tap "Pair with a server".
3. Under "Add a server", paste the link and tap Add.
4. Tap Pair. The albums appear within a few seconds.
The link does not expire and works on any number of devices.

WHAT TO TRY
- Open an album and tap a song. Playback continues in the background and is
  controlled from the Lock Screen and Control Center.
- Long-press an album and choose Download Album, then play it in Airplane Mode.
- Create a playlist on the Playlists tab.

WITHOUT A SERVER
Copy audio files into On My iPhone > Flower with the Files app, or from a
computer with Finder. Flower plays them with no server.

NOTES
- Downloads come only from the server the user paired with. Flower does not
  download from streaming services or any other third-party source.
- Local network access is used to find a Flower server on the same Wi-Fi.
  It is not needed for the demo server and can be declined.
- Background audio is used to keep playing music.
- Crash reports are anonymous and can be turned off in Settings > Privacy.
```

## Demo music

| Album | Artist | Licence | Source |
|---|---|---|---|
| | | | |
