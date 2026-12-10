# Claude Session Widget

A small floating window for Windows that lists your running Claude Code sessions and shows which one is working, idle or probably waiting for you.

[Download](https://github.com/Monnygraphics/claude-session-widget/releases/latest) | [Landing page](https://monnygraphics.github.io/claude-session-widget/)

Unofficial. Not made or endorsed by Anthropic.

![The widget](docs/screenshot.png)

## Features

- Status for each session, desktop and terminal. Click a row to open that conversation in the Claude app, or bring its terminal to the front.
- Opens when you minimise Claude or a terminal running it, and hides when you come back.
- Sessions left idle for more than 72 hours are hidden. Nothing is closed or deleted.
- Settings behind the gear: vibe, theme, accent, motion, rounded corners, size and glass strength.

## Install

Unzip the download and double click `Install.cmd`. To remove it, use Windows Settings, Apps.

## Build

```powershell
.\build.ps1
```

It uses the C# compiler that ships with Windows, so there is nothing to download. `test.ps1` is a functional test for an installed copy; it moves the mouse and minimises windows.

## Privacy

It reads `~/.claude/sessions` and session transcripts on your PC. It writes only its own settings and window position, and makes no network calls.
