# TwitchLite

A light Twitch app for Windows: live streams, past streams (VODs) with their chat, chat with emotes, followed channels and browsing.

> **This project is vibe coded.** The code was written with AI (Claude) from my ideas and testing. Expect rough edges, and use it at your own risk.

## Why

To watch Twitch on a second screen while gaming, with good picture quality and much less load on the PC than a browser.

## What it does

- Plays live streams and VODs with [mpv](https://mpv.io) and [Streamlink](https://streamlink.github.io), and leaves out ad segments when it can
- Shows chat with Twitch, 7TV, BTTV and FFZ emotes, also for old VODs
- Lists your followed channels and the ones you watch most
- Remembers where you were in each VOD
- Pauses and rewinds live streams, back to the start when Twitch is recording them, otherwise to when you opened the channel (about 10 minutes at most)
- Has a `Light` picture setting for when a game needs the graphics card

You log in on Twitch's own site, with a Client ID you register yourself. The login is saved encrypted on your PC.

## Build

There is no ready-made download, and building takes some manual work:

1. Install the .NET 9 SDK.
2. Put the player files in `%LOCALAPPDATA%\TwitchLite\engine1`: mpv in `mpv` (with `mpv.exe`) and the portable Streamlink in `sl` (with `bin\streamlink.exe`).
3. Run `build.ps1`. The result is `build\TwitchLite.exe`.

Tests: `tests\run.ps1` (needs Python)

## Keys

| Key | Does |
|---|---|
| F11, Esc | Full screen on, off |
| F5 | Reload the stream |
| Ctrl+M | Mute |
| Ctrl+T | Always on top |
| Space, Left, Right | Pause, 10 seconds back or forward |
| Ctrl+Left, Ctrl+Right | 5 minutes back or forward |
| Home, End | On a live stream: back to its start, or to live |
| Right-click the chat | Chat font and size |
| Right-click a channel in the dropdown | That channel's VODs |

This is an unofficial app and is not connected to Twitch. Some parts rely on undocumented Twitch features and may stop working.
