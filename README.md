# ScreenRecord

A barebones screen recorder for Windows: **Win+Shift+R**, drag a box (or press
Enter / click for the whole screen), and it records at the screen's own refresh
rate. **Win+Shift+R** again stops. The video is saved to `D:\Screen Recordings`
and put on the clipboard, so Ctrl+V pastes it straight into a chat or a folder.

It records the way Xbox Game Bar does: Windows Graphics Capture for the screen
and the GPU's H.264 encoder (Media Foundation), via
[ScreenRecorderLib](https://github.com/sskodje/ScreenRecorderLib) (MIT).

- Exact frame rate: a frame every refresh (60fps on a 60Hz screen), timed to real time.
- System audio (what you hear); no microphone.
- An amber frame while the encoder starts (~1.5s), red while recording; the frame
  is left out of the video.
- Fragmented MP4: a crash mid-recording still leaves a playable file.
- Tray icon (grey idle, red recording): Record, Open recordings folder, Exit.

## Build

Run `build.cmd`. It uses the C# compiler that comes with Windows (.NET Framework
4.8), so no SDK is needed, and downloads ScreenRecorderLib from NuGet the first
time. Needs the Visual C++ 2015–2022 x64 runtime.

## Start with Windows

Put a shortcut to `ScreenRecord.exe` in `shell:startup`.

## Test mode

`ScreenRecord.exe --test SECONDS [X Y W H] [--anim]` records without any UI and
exits (`--anim` shows a window that changes every frame, to check the frame rate).
