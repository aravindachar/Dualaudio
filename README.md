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
- When nothing has played for 90 seconds it goes quiet itself, so your PC can still sleep and your Bluetooth earphones can switch off. It wakes up again as soon as sound plays.
- If one output can't be opened (for example another app has it locked), the others keep playing and the status line tells you which one failed.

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

## Tech stack

| Layer | What's used | Why |
|---|---|---|
| Language | C# 14 | Good fit for a small native Windows tool, and easy access to Windows APIs |
| Runtime | .NET 10 (`net10.0-windows`, win-x64) | Current LTS. Ships as one framework-dependent `.exe` of about 600 KB |
| UI | Windows Forms | Light, starts instantly, has a tray icon (`NotifyIcon`) built in. The UI is built in code, no designer files |
| Audio | [NAudio](https://github.com/naudio/NAudio) 2.2 (`NAudio.Wasapi`, `NAudio.Core`) | Managed wrapper over WASAPI and Core Audio |
| OS audio API | WASAPI (Windows Audio Session API) + MMDevice API | Low-latency shared-mode audio, loopback capture, device events, endpoint volume |
| Settings | `System.Text.Json` | Plain JSON file in `%APPDATA%\DualAudio` |
| Startup | `HKCU\...\CurrentVersion\Run` registry key | Per-user "start with Windows" without admin rights |

## How it works

```
 Apps ──▶ Main output (e.g. Bluetooth)
              │
              │  WASAPI loopback capture (10 ms packets, 32-bit float)
              ▼
         AudioRouter ──┬──▶ delay buffer ─▶ channel match ─▶ resample ─▶ WasapiOut ─▶ wired earphones
                       └──▶ delay buffer ─▶ channel match ─▶ resample ─▶ WasapiOut ─▶ another output
```

**Capture.** `WasapiLoopbackCapture` records the main output's final mix, the same audio the device is playing.
Loopback stops delivering packets when nothing is playing, which would drain the delay buffers and lose sync.
To avoid that, the app plays a silent stream on the main output so packets keep arriving.

**Per-output pipeline.** Each extra output is an `OutputSink`:

1. `BufferedWaveProvider`: a ring buffer that *is* the delay. Holding N ms of audio in it means the output plays N ms late.
2. `SmoothCorrector`: applies delay corrections on the playback side, each with a 6 ms crossfade, so they don't click.
3. `ChannelMatcher`: maps channel counts. Surround to stereo is a real downmix (centre and surrounds folded into left/right at -3 dB, LFE left out), so dialogue isn't lost.
4. `WdlResamplingSampleProvider`: converts sample rates when the devices differ (Bluetooth A2DP is often 44.1 kHz, the onboard jack 48 kHz).
5. `WasapiOut` in shared, event-driven mode with a 40 ms latency target.

**Delay and drift control.** Every capture packet, the sink measures the current delay (audio in the buffer plus
any correction not yet played out) and keeps an exponential moving average of it. A difference of more than 60 ms
from the target is a slider move, and is fixed in one step. A smaller one is drift: two sound devices never run at
exactly the same rate, so without correction they slowly drift apart. Once the average is more than 15 ms off, the
sink asks `SmoothCorrector` to add or skip that much audio. Adding fades out, plays silence, then fades back in;
skipping crossfades straight into the audio after the gap. The averaging stops normal packet jitter from triggering
corrections. The delay never goes below 30 ms (the slider starts there), because less than that underruns the buffer
and crackles.

**Idle.** A stream that is always open counts as a power request, so Windows wouldn't sleep and Bluetooth headsets
wouldn't power off. After 90 s of digital silence, the router pauses the keep-alive and every output. The first
non-silent packet resumes them, starting fresh at the target delay.

**Threading.** Capture runs on NAudio's capture thread and feeds the sinks directly. Each `WasapiOut` pulls on its
own render thread. `BufferedWaveProvider` is internally locked. Delay and volume values the UI changes live are
`volatile` fields, so no locks are needed on the audio path.

**Device changes.** The app registers an `IMMNotificationClient` to hear about devices being added, removed,
changing state, or the default output changing. Events are debounced (1.2 s, because Bluetooth reconnects fire
several in a row), then the device list reloads. Routing only restarts if the source or the set of outputs actually
changed, so plugging in a webcam or a mic doesn't interrupt the sound. If the source stream dies without any device
event (its sample rate changed in Sound settings, or an app took exclusive mode), a timer keeps retrying every 4 s
until it plays again.

**Volume.** Sliders are bound to each device's `AudioEndpointVolume`, the same control as the Windows volume
flyout. Changes made elsewhere arrive through `OnVolumeNotification`, so the UI stays in sync both ways.

**Single instance.** A named `Mutex` makes sure only one copy runs. A second launch signals a named
`EventWaitHandle` and exits; the running copy brings its window back from the tray.

**Hands-Free devices.** Opening a Bluetooth Hands-Free (HFP) endpoint switches the headset from A2DP into call mode,
which drops the sound to phone-call quality, so those devices are filtered out. They're recognised by the
Hands-Free profile ID and driver in the endpoint's properties, not by name, so this works in any Windows language.

### Project layout

| File | What's in it |
|---|---|
| `AudioRouter.cs` | Loopback capture, idle pause, `OutputSink` delay buffers, drift control, `SmoothCorrector`, channel mapping |
| `MainForm.cs` | UI, tray icon, device watcher, volume binding, startup registry entry |
| `Settings.cs` | Settings model and JSON load/save |
| `Program.cs` | Entry point, single-instance mutex, `--tray` start |

### Building

```
dotnet build                                # development build
dotnet publish -c Release -o publish        # single-file DualAudio.exe
```

Settings for single-file publishing (`win-x64`, framework-dependent) are in `DualAudio.csproj`.

## Known issues

- The right delay depends on your headset, so there's no auto-sync yet. You tune it by ear.
- Bluetooth "Hands-Free" devices are hidden on purpose. Using them switches the headset into call mode and the music quality drops a lot.

## License

MIT. See [LICENSE](LICENSE).
