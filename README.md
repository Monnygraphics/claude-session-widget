# Claude Session Widget

A small floating window for Windows that lists your running Claude Code sessions and shows which one is working, idle or probably waiting for you.

[Download](https://github.com/Monnygraphics/claude-session-widget/releases/latest) | [Landing page](https://monnygraphics.github.io/claude-session-widget/)

Unofficial. Not made or endorsed by Anthropic.

## Install

Unzip the download and double click `Install.cmd`. To remove it, use Windows Settings, Apps.

## Build

```powershell
.\build.ps1
```

It uses the C# compiler that ships with Windows, so there is nothing to download. `test.ps1` is a functional test for an installed copy; it moves the mouse and minimises windows.

## Privacy

It reads `~/.claude/sessions` and session transcripts on your PC. It writes only its own settings and window position, and makes no network calls.
