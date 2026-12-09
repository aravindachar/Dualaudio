# DualAudio

Play the same sound on Bluetooth and wired earphones at the same time on Windows, like a macOS "Multi-Output Device".

## Features
- Mirror one output (for example Bluetooth earphones) to one or more other outputs (wired earphones, speakers, monitor).
- Per-output **delay** to line up a wired output with the slower Bluetooth one, with automatic drift correction.
- Per-device **volume** and **mute**, including the main output. These are the devices' real Windows volumes, kept in sync both ways.
- **Reset** per output, and **Reset all** (200 ms delay, 50% volume).
- Picks up again by itself when devices are plugged in, unplugged or reconnected, or the Windows default changes.
- Runs in the system tray. Optionally starts with Windows and starts mirroring on launch.
- Single instance: opening it again brings back the running window.

## How it works
It records what's playing on the main output (WASAPI loopback) and plays a copy on each ticked output
through its own delay buffer. Bluetooth runs about 150–250 ms behind a wired jack, so the copy is held back to match.

## Use
1. Connect both earphones. In Windows Sound settings, make the **Bluetooth** earphones the default output.
2. Open DualAudio. Main output = Bluetooth (or "Windows default").
3. Tick the wired output. Start with a 200 ms delay and press **Start**.
4. Play something with a clear beat and move the delay slider until both sound in sync.

Settings are saved to `%APPDATA%\DualAudio\settings.json`.

## Build
Requires the .NET 10 SDK on Windows.

```
dotnet publish -c Release -o publish
```

This produces a single `DualAudio.exe` (needs the .NET 10 Desktop Runtime).

## Limits
- The main output can't be delayed, so the slowest device (Bluetooth) should be the main output.
- The Bluetooth delay varies by headset and codec, so it is tuned by ear.
- Bluetooth "Hands-Free" (phone call) devices are hidden, because they lower the audio quality.
