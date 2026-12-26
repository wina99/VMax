# VMax — Live Production & Broadcast Switcher

**VMax v0.2** is a lightweight, free Windows 10/11 (64-bit) live production
switcher: Preview & Program monitors, Cut/Fade/Slide/Stinger transitions,
eight input types, chroma key with virtual sets, 3D LUT color grading,
broadcast graphics, a pro audio mixer with DSP, dual RTMP multi-streaming,
MP4 recording, LAN phone remote control and tally — in a dark studio UI
with selectable themes. Program format is **1280×720 or 1920×1080 at
30 fps** with stereo 48 kHz audio.

VMax is **free**: no trial period, no serial key, no PRO lock.

You do **not** need to compile anything. GitHub Actions builds the Windows
installer and a portable zip automatically (FFmpeg is bundled for you).

## Get the Windows app

Download **`VMax-Setup-x64.exe`** or **`VMax-Portable-x64.zip`** from the
[Releases page](https://github.com/wina99/VMax/releases). Every push to
`main` also uploads both files as a **`VMax-Windows`** artifact under the
**Actions** tab.

The installer is per-user (no admin rights needed) and creates Start Menu
shortcuts plus an optional desktop shortcut. The portable zip can simply be
extracted and run — keep `ffmpeg.exe` in the same folder as `VMax.exe`.

> Windows SmartScreen may warn about an unsigned installer ("Windows
> protected your PC"). Choose **More info → Run anyway**.

VMax checks GitHub Releases for updates on startup (toggleable) and can
download + launch the new installer for you (**Studio → About & Themes →
Check for Updates Now**, or Settings).

## Features

### Inputs (up to 12, drag & drop supported)
- **Camera / capture card** — webcams and USB HDMI capture devices.
- **Video file** — MP4/MKV/MOV/AVI/WebM, play/pause, loop, auto-restart
  when cut to Program; audio on the VIDEO mixer channel.
- **Screen capture** — any monitor.
- **Image / logo** — PNG/JPG/BMP, letterboxed.
- **Browser** — any web page via WebView2 (dashboards, scoreboards, web
  graphics), with Reload / change-URL on the card. Needs the Microsoft Edge
  WebView2 runtime (preinstalled on Windows 11 and most Windows 10).
- **Slides** — a folder of slide images or a `.pptx` file (embedded slide
  images are extracted), Prev/Next on the card, optional auto-advance.
  For exact slide layouts, export slides as images from PowerPoint.
- **Window capture** — one app window, even when partly covered.
- **Network stream** — RTSP / RTMP / SRT / UDP / HTTP decoded by the
  bundled FFmpeg with auto-reconnect (IP cameras, bridged sources). Audio
  plays on the VIDEO channel while on Program.

### Switching
- **Cut** (Space), **Fade** (Enter), **Slide** (F2), **Stinger** (F3,
  animated VMax wipe), duration 200–1500 ms, Swap PVW/PGM, direct PGM
  buttons, number keys **1–6** send an input to Preview.

### Graphics (Studio → Graphics)
- **Lower-third** with 4 style presets (Classic, Minimal, Gradient Blue,
  Amber), editable title/subtitle, and **saved presets** for quick recall.
- **Running-text ticker** — scrolling text, editable speed.
- **Title card** — full-screen title/subtitle with fade in/out.
- **Clock/date overlay** — top-right of Program.
- All graphics are composited into Program: they appear in recordings,
  streams, the virtual output and the UDP feed.

### Virtual set, chroma key & color (per input, FX button / Studio → Virtual Set & LUT)
- **Chroma key** — green/blue/custom key color, tolerance + edge softness,
  despill, composited over **12 built-in virtual-set backgrounds**
  (generated studio scenes) or your own background image.
- **3D LUT** — load `.cube` LUT files (trilinear, multi-threaded) with an
  intensity slider, per input.
- **Built-in looks** — Warm, Cool, Cinematic, B&W, Vivid.

### Audio (mixer + Studio → Audio DSP)
- 5 strips: **MASTER, MIC, SYSTEM** (loopback), **VIDEO, BGM**, with
  segmented LED VU meters, dB readouts and mute.
- **15-band EQ** (25 Hz–16 kHz) with presets and a **compressor**
  (threshold/ratio/attack/release/makeup + gain-reduction meter) on both
  the MIC channel and the MASTER bus — real processing in the mix path.
- **Auto-ducking** — SYSTEM + BGM dip under the microphone.
- **BGM player** — audio file (MP3/WAV/M4A/OGG/FLAC), play/pause/stop/loop.
- **Device selection** — microphone and output (loopback + monitor)
  devices, switchable live; optional **monitor playback** (headphones
  recommended to avoid loopback echo).

### Outputs
- **Record** — H.264/AAC MP4 to your chosen folder.
- **Multi-stream** — **two simultaneous RTMP destinations** (Go Live +
  Live 2), each with platform preset (YouTube / Facebook / Twitch /
  TikTok / Custom), URL, key and bitrate (2500–6000 kbps).
- **Virtual Output window** — borderless fullscreen clean Program feed on
  a chosen monitor for Zoom/Teams/OBS window capture (Esc closes).
- **UDP clean feed** — MPEG-TS to e.g. `udp://127.0.0.1:1234` for
  VLC/OBS network sources.
- **Resolution** — 720p (default) or 1080p program format in Settings
  (applies after restart). Windows sleep is prevented while output runs.

### Remote control & tally (Studio → Remote & Tally)
- **LAN web remote** — open the shown URL on a phone/tablet on the same
  network, enter the PIN, then preview inputs (red = Program,
  green = Preview), fire transitions, toggle graphics, and start/stop
  Record/Stream. No app install needed.
- **TCP tally server** — sends `TALLY pgm=<i> pvw=<i>` lines (0-based) on
  connect and on every change; `PING` gets the current line; `TALLY`
  returns a vMix-style tally string (`TALLY OK 102…`, 1 = Program,
  2 = Preview) and `SUBSCRIBE TALLY` pushes those updates — compatible
  with tally-light apps that speak that dialect.

### Themes
Four studio skins (Obsidian, Deep Ocean, Crimson Studio, Light Graphite),
applied live and persisted.

### Settings persistence
Everything (inputs with their effects, graphics, DSP, devices, streams,
remote/tally, theme, resolution) auto-saves to
`%APPDATA%\VMax\config.json` and is restored on launch. Stream keys are
stored in that file in plain text — keep it private.

## Honest limitations

- **No native NDI.** Use the Network input instead: bridge an NDI source
  to RTSP/SRT with your existing tools, or use an IP camera directly.
- **No ASIO drivers or VST3 plugin hosting** (native hosting is out of
  scope for this managed build). WASAPI devices plus the built-in
  EQ/compressor/ducking cover the broadcast chain.
- **No registered DirectShow virtual camera** (that needs a native
  driver). Use the Virtual Output window or the UDP clean feed to send
  Program to Zoom/OBS/other software.
- Browser input frames update ~8×/second (fine for web graphics; use
  Video/Network input for motion). PPTX slides use embedded images, not
  rendered layouts. Screen/window capture excludes the mouse cursor;
  protected/DRM windows may appear black.
- The installer is unsigned (SmartScreen note above).

## Build / release (GitHub Actions)

Push to `main` (or a `v*.*.*` tag): `.github/workflows/build-windows.yml`
runs on `windows-latest`, builds the .NET 8 WPF app, publishes a
self-contained win-x64 build, downloads FFmpeg and bundles `ffmpeg.exe`,
compiles `installer/vmax.iss` (Inno Setup) into `VMax-Setup-x64.exe`,
zips `VMax-Portable-x64.zip`, uploads both as artifacts, and publishes
them to a GitHub Release.

Local development build (Windows, or Linux with Windows targeting):

```bash
dotnet build src/VMax/VMax.csproj -c Release -p:EnableWindowsTargeting=true
```

Note: the app icon binary is stored as Base64 text
(`tools/Restore-Icon.ps1` restores `src/VMax/Assets/vmax.ico`); CI runs
that script automatically before building.

## License

MIT — see [LICENSE](LICENSE). FFmpeg is bundled unmodified from the
[BtbN FFmpeg-Builds](https://github.com/BtbN/FFmpeg-Builds) GPL build;
its license applies to that binary.
