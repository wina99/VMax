# VMax — Live Production & Broadcast Switcher

**VMax v0.1 (MVP)** is a lightweight Windows 10/11 (64-bit) live production
switcher in the spirit of vMix / ATEM: Preview & Program monitors, CUT/FADE
transitions, a lower-third overlay, a pro audio mixer, MP4 recording and RTMP
streaming — in a dark "Obsidian Studio" UI. Program output is **1280×720 at
30 fps** with stereo 48 kHz audio.

You do **not** need to compile anything. GitHub Actions builds the Windows
installer and a portable zip automatically (FFmpeg is bundled for you).

## Get the Windows app

### Option A — GitHub Release (recommended)
Push a version tag (see below) and download **`VMax-Setup-x64.exe`** or
**`VMax-Portable-x64.zip`** from the repository's **Releases** page.

### Option B — Actions artifact
Every push to `main` (and every manual run) uploads a **`VMax-Windows`**
artifact containing both files: open the **Actions** tab → latest
*Build VMax for Windows* run → **Artifacts**.

### Push this repo and cut a release

```bash
git init
git add .
git commit -m "VMax v0.1 MVP"
git branch -M main
git remote add origin https://github.com/<your-username>/<your-repo>.git
git push -u origin main

# Optional: publish a downloadable Release
git tag v0.1.0
git push origin v0.1.0
```

The workflow (`.github/workflows/build-windows.yml`) then, on
`windows-latest`: restores/builds the .NET 8 WPF app, publishes a
self-contained win-x64 build, downloads a win64 FFmpeg build and places
`ffmpeg.exe` next to `VMax.exe`, compiles `installer/vmax.iss` with Inno
Setup into `VMax-Setup-x64.exe`, zips `VMax-Portable-x64.zip`, uploads both
as artifacts, and attaches them to a GitHub Release for `v*` tags.

The installer is per-user (no admin rights needed) and creates Start Menu
shortcuts plus an optional desktop shortcut. The portable zip can simply be
extracted and run — keep `ffmpeg.exe` in the same folder as `VMax.exe`.

> Windows SmartScreen may warn about an unsigned installer ("Windows
> protected your PC"). Choose **More info → Run anyway**. Code signing is
> out of scope for v0.1.

## Using VMax

**Inputs** — click **+ Add Input** to add:
- **Camera** — webcams and USB HDMI capture cards (auto-detected).
- **Video File** — MP4/MKV/MOV/AVI/WebM with Play/Pause and Loop on its
  card. It auto-restarts when cut to Program, and its audio plays on the
  VIDEO mixer channel while it is on Program.
- **Screen** — any monitor (mouse cursor is not captured).
- **Image / Logo** — PNG/JPG/BMP, letterboxed to 16:9.

You can also **drag & drop** video/image files onto the input deck.
On first launch VMax adds your primary screen so Program shows a picture
immediately. Inputs, mixer levels, overlay text and settings are restored
on the next launch.

**Switching** — select a source into **Preview** (green), then **CUT**
(instant) or **FADE** (200–1500 ms cross-fade) to **Program** (red).
Each input card also has PVW/PGM buttons and tally borders; **Swap PVW/PGM**
exchanges the monitors without restarting video.

**Overlay 1** — toggle the lower-third on Program and edit its Title and
Subtitle live; changes appear instantly.

**Audio mixer** — MASTER, MIC (default microphone), SYSTEM (computer audio
loopback) and VIDEO channels, each with a fader, LED VU meter, dB readout
and MUTE. There is deliberately no local monitor playback, so the mic can
never feed back; watch the meters instead.

**Record** — press **Record** to save Program to an H.264/AAC MP4 in your
record folder (default `Videos\VMax`, changeable in Settings), with a
running timer. **Go Live** streams to your RTMP server (YouTube, Twitch,
Facebook or custom) at 2500–6000 kbps. Recording and streaming can run at
the same time, and Windows sleep is prevented while either is active.

**Settings** — RTMP server URL, stream key (with Show toggle), bitrate,
record folder, and an FFmpeg check. Settings auto-save to
`%APPDATA%\VMax\config.json`. ⚠️ The stream key is stored in that file in
plain text — keep it private and never share/commit it. Encoder logs are
written to `%APPDATA%\VMax\ffmpeg-record.log` / `ffmpeg-stream.log`.

### Keyboard shortcuts

| Key | Action |
| --- | --- |
| `Space` | CUT |
| `Enter` | FADE |
| `1`–`6` | Select input 1–6 into Preview |
| `F1` | Toggle lower-third overlay |

(Shortcuts are ignored while typing in a text field.)

## Tech stack

- **.NET 8 WPF** (`net8.0-windows`, win-x64, self-contained publish)
- **OpenCvSharp4** for camera/capture-card and video-file decoding
- **NAudio** (WASAPI) for microphone + system loopback audio
- **Bundled FFmpeg** for H.264/AAC encoding: raw I420 video via stdin and
  mixed stereo audio via a named pipe → MP4 file and/or RTMP stream
- **Inno Setup** installer + **GitHub Actions** CI

## Project layout

```
src/VMax/
  MainWindow.xaml(.cs)     Studio UI, switching, compositing, record/stream
  Themes/Theme.xaml        Obsidian Studio theme and control styles
  Views/                   Settings window, Add Input dialog, VU meter
  Services/
    InputSource.cs         Camera / video / screen / image inputs
    AudioEngine.cs         WASAPI capture, mixer, video-audio feeder
    FfmpegOutput.cs        ffmpeg record/stream processes, sleep prevention
    AppSettings.cs         %APPDATA%\VMax\config.json
installer/vmax.iss         Inno Setup script
.github/workflows/         Windows build + release pipeline
```

## Known limitations (v0.1)

- Fixed 1280×720 @ 30 fps program format; no 1080p/4K yet.
- One lower-third overlay; no chroma key, PiP, or multi-view.
- Video-file audio sync is approximate (fast seek + real-time pacing) and
  only the Program video's audio is heard.
- Screen capture does not show the mouse cursor.
- Camera names are generic ("Camera 1", "Camera 2", …).
- Animated GIFs show their first frame.
- The installer is not code-signed.

## License

MIT — see [LICENSE](LICENSE). FFmpeg is bundled from the BtbN GPL build at
CI time and remains under its own license.
