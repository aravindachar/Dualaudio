# DualAudio

A small Windows app that plays the same sound on your Bluetooth earphones and your wired earphones at the same time.

On a Mac you can do this with a "Multi-Output Device" in Audio MIDI Setup. Windows doesn't have anything like that built in. You pick one output and that's it. So I made this.

![DualAudio](docs/screenshot.png)

## What it does

You choose a **main output** (usually your Bluetooth earphones) and tick any other outputs you want the sound copied to: wired earphones, laptop speakers, a monitor, whatever's connected.

For each extra output you get:

- **Delay:** Bluetooth is always a bit behind wired audio (around 150–250 ms depending on the headset). If you don't fix that, you hear an echo between the two. Slide the delay until they line up.
- **Volume and Mute:** these control the device's actual Windows volume, so if you change the volume from the taskbar or keyboard, the slider moves too.
- **Reset:** puts the delay back to 200 ms and the volume back to 50%.

Some other things it handles:

- If you unplug the wired earphones or your Bluetooth disconnects, it doesn't just die. It waits and picks up again when the device comes back.
- It keeps the outputs in sync over long sessions. Two sound devices never run at exactly the same speed, so it nudges them back together every so often.
- Closing the window keeps it running in the tray next to the clock. Right-click the tray icon and choose Exit to actually quit.
- It can start with Windows and start playing straight away, so once it's set up you don't need to touch it.

## How to use it

1. Connect both pairs of earphones.
2. In Windows sound settings, set the **Bluetooth** earphones as the default output.
3. Open DualAudio. Leave the main output as "Windows default" or pick the Bluetooth one.
4. Tick your wired earphones (usually "Headphones (Realtek Audio)" or similar).
5. Press **Start** and play something.
6. Wear one earbud from each pair and move the delay slider until the echo goes away. 200 ms is a good starting point.

The delay you set is saved, so you only have to tune it once per headset.

**Why Bluetooth has to be the main output:** the app can only make an output play *later*, not earlier. Bluetooth is the slow one, so everything else has to wait for it.

## Installing

Grab the code and build it (you need the [.NET 10 SDK](https://dotnet.microsoft.com/download)):

```
git clone https://github.com/aravindachar/Dualaudio.git
cd Dualaudio
dotnet publish -c Release -o publish
```

You'll get a single `DualAudio.exe` in the `publish` folder. Put it wherever you like. It needs the .NET 10 Desktop Runtime to run.

## How it works

It uses WASAPI loopback capture to record whatever is playing on the main output. Each extra output gets its own delay buffer and plays the audio back through WASAPI. If the devices use different sample rates (Bluetooth is often 44.1 kHz, wired 48 kHz), it resamples. Audio is handled with [NAudio](https://github.com/naudio/NAudio).

The code is small:

| File | What's in it |
|---|---|
| `AudioRouter.cs` | Capture, delay buffers, drift correction |
| `MainForm.cs` | The window, tray icon, device and volume handling |
| `Settings.cs` | Saving settings to `%APPDATA%\DualAudio\settings.json` |
| `Program.cs` | Startup and single-instance check |

## Known issues

- The right delay depends on your headset, so there's no auto-sync yet. You tune it by ear.
- Bluetooth "Hands-Free" devices are hidden on purpose. Using them switches the headset into call mode and the music quality drops a lot.
