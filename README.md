# Media Player

A minimal Windows video player in the style of Movies & TV, down to the black control bar (volume and subtitles on the left, skip and play in the middle, mini view, full screen and a … menu on the right). It is built on the mpv engine, with:

- **RTX Video Super Resolution**: the video is upscaled to your display's resolution on the GPU (mpv's `d3d11vpp` filter in `scaling-mode=nvidia`). The badge at the top right shows it working, e.g. `720p → 1440p`. On PCs without an NVIDIA RTX card it is switched off automatically.
- **RTX Video HDR** (optional): turns SDR video into HDR on HDR displays.
- **DTS / DTS-HD MA / DTS:X, Dolby Digital, TrueHD, Atmos**: decoded on the PC by default. Switch on *Bitstream to receiver* to pass the audio through untouched to an AV receiver or soundbar.
- **Output device picker**: choose speakers, headphones or HDMI from Settings or the Audio & subtitles panel. The choice is remembered, and the player falls back to the Windows default while that device is unplugged.
- **Next episode**: opening a video also lines up the other videos in its folder (in Explorer's order). Previous/next buttons, and an *Up next* countdown at the end (can be turned off in Settings → Playback).
- **Media keys and the Windows media panel**: the keyboard's play/pause/next/previous keys work even when the player isn't focused, and the video shows in Quick Settings, the volume flyout and the lock screen with a seek bar.
- **Chapters**: marks on the seek bar, chapter names when hovering, a chapter list button, and Page Up / Page Down.
- **Night mode, dialogue boost and audio sync** (Settings → Audio): even out loud and quiet scenes, make speech clearer (centre channel on 5.1/7.1), and shift the sound by 50 ms steps (Shift+Z / Shift+X). Not available with passthrough.
- **Recently played** on the start screen: a snapshot of where you stopped, how much is left, and one click to carry on. Remove one (hover, ×) or clear the list.
- **Right-click menu**: play/pause, audio, subtitles, chapters, speed, aspect ratio, picture size, full screen, mini player, always on top, screenshot, previous/next, show in folder, close video, open, settings.
- **Aspect ratio and picture size**: force 4:3, 16:9, 1.85:1 or 2.39:1 (per video); fit the whole picture, fill the window (crop the bars, e.g. on an ultrawide) or stretch; zoom with Ctrl + plus / minus / 0.
- **Seek bar previews**: hovering over the seek bar shows a picture of that moment. A second, hidden mpv grabs the frames, so playback isn't disturbed. Can be turned off in Settings → Playback.
- **Mini player** (I, or the button next to full screen): a small window in the bottom-right corner that stays on top of everything. **Always on top** (T) does the same for the normal window.
- **Screenshots** (Ctrl+S or the right-click menu): saves the frame, with subtitles, as a PNG in Pictures › Media Player.
- **Recovers from engine crashes**: if mpv stops unexpectedly, the player restarts it and carries on from the same spot, with the same audio and subtitle tracks.
- **One window**: opening another video from Explorer while the player is open plays it in that window.
- **Preferred languages**: audio language (Settings → Audio), subtitle language and when to turn subtitles on (Settings → Subtitles).
- Remembers the window's size and position, including maximized.
- **Subtitles** (Settings → Subtitles):
  - placement *Inside the picture* (like Movies & TV, the default) or *Use black bars*
  - size, height, font, bold, colour, and outline / drop shadow / background box styles
  - restyle ASS subtitles, and fix timing (Z / X)
  - subtitles lift above the controls while they're showing
- The top-right status badges can be hidden in Settings → Playback.
- **Updates** (Settings → About): checks GitHub for a newer version when the app starts and offers it (also in the ··· and right-click menus). *Download and install* fetches the installer, checks it against GitHub's SHA-256, installs it in place and opens the player again, with the video you were watching at the top of *Recently played*. The automatic check can be turned off.
- Resumes where you left off, audio and subtitle track picking, drag and drop, and playback speed.

## Download

Get `MediaPlayer-Setup-<version>.exe` from the [Releases page](https://github.com/Simon3Sarkis/media-player/releases/latest).

## Sharing it

`dist\MediaPlayer-Setup-<version>.exe` is all anyone needs. It contains the app, the .NET runtime and mpv. It installs for the current user without admin rights, adds a Start menu entry and an "Open with" entry for video files, and uninstalls from Settings > Apps.

The installer isn't code-signed, so Windows SmartScreen will say "Windows protected your PC". Click **More info → Run anyway**.

## Publishing an update

1. Raise `<Version>` in `ReelPlayer.csproj` and commit.
2. Run:

   ```powershell
   powershell -ExecutionPolicy Bypass -File installer\publish-release.ps1 -Notes "What's new"
   ```

   It builds the installer, pushes, and creates the `v<version>` GitHub release with the installer attached. Installed copies pick it up on their next start, or straight away with *Check for updates*.

To build it again:

```powershell
powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1
```

This needs the .NET 10 SDK, mpv (`winget install shinchiro.mpv`, which is bundled from `C:\Program Files\MPV Player`) and Inno Setup (`winget install JRSoftware.InnoSetup`). To change the version, edit `<Version>` in `ReelPlayer.csproj`. To redraw the icon, run `tools\make-icon.ps1`.

For development: `dotnet build -c Release`, then run `bin\Release\net10.0-windows10.0.19041.0\MediaPlayer.exe`. That build uses the mpv installed on the PC.

## For Super Resolution

You need an RTX 20-series or newer GPU. Also switch on **Super Resolution** under **RTX Video Enhancement** in the NVIDIA App; without it the driver only does standard scaling.

## Keys

| Key | Action |
|---|---|
| Space / K | Play / pause |
| ← / → | Back / forward 5 s (Ctrl: 30 s) |
| J / L | Back 10 s / forward 30 s |
| ↑ / ↓, mouse wheel | Volume |
| M | Mute |
| F, F11, Alt+Enter, double-click | Full screen (Esc exits) |
| I | Mini player (Esc returns) |
| T | Always on top |
| Ctrl+S | Screenshot |
| A | Next audio track |
| S / C | Next subtitle track (then off) |
| Z / X | Subtitles 0.1 s earlier / later |
| N / P | Next / previous video in the folder |
| Page Up / Page Down | Previous / next chapter |
| Ctrl + plus / minus / 0 | Zoom in / out / reset |
| Shift+Z / Shift+X | Sound 50 ms earlier / later |
| , / . | Frame back / forward |
| O | Open file |

Settings live in `%APPDATA%\Media Player\settings.json`, and resume points in `%APPDATA%\Media Player\watch_later`.

## How it works

`MainWindow` hosts a native child window (`VideoHost`). `mpv.exe` renders into it with `--wid` and is controlled over its JSON IPC named pipe (`MpvClient`). WPF can't draw over a native window, so the controls live in a transparent `OverlayWindow` that never takes focus and stays aligned with the video. mpv runs in a job object, so it always exits with the app.
