# Native FFmpeg call video

Call video uses FFmpeg on Windows, Linux and Android. WebCodecs, browser video decoding,
and decoded pixel transfer through JavaScript are removed. The WebView controls
settings and native surface geometry. The native Opus microphone pipeline is independent.

See [the implemented architecture](call-video-architecture.md)
for the interface, capability semantics, buffer policy and platform limitations.

## Distribution and capture

Windows embeds shared FFmpeg decoding libraries and dav1d in the Native AOT
executable. Reception requires no external FFmpeg installation. Windows screen
and camera encoding uses a separately installed FFmpeg executable, detected by
`FfmpegInstallation`; the interface provides installation guidance when needed.
GPU encoder candidates must pass a synthetic encode, including usable output
configuration, before being advertised. The selected settings are checked again
when capture starts. Available implementations include NVENC, AMF and CPU codecs.

Linux embeds everything it needs in the AOT binary: the viewer's FFmpeg libraries,
a static FFmpeg executable (x11grab, H.264 on the CPU and JPEG previews) and the
Wayland helper. Nothing is installed or downloaded, also in a temporary session.
A system FFmpeg is preferred only when it has x11grab, libx264 and mjpeg, because it
may add GPU encoders. The user can still choose another executable.

X11 uses `x11grab`. On Wayland the ScreenCast portal presents the system picker, then
`quicnet-screencast` reads the authorized PipeWire stream and pipes YUV4MPEG frames to
FFmpeg. The desktop supplies the portal and `libpipewire-0.3.so.0`; GStreamer is not used.

### Linux sources

- **Cameras.** `LinuxCamera` lists the V4L2 devices that deliver pictures and FFmpeg reads
  them with `v4l2`, in X11 and in Wayland. The FFmpeg in use needs that input and the
  `mjpeg` decoder.
- **Windows.** In an X11 session `X11Windows` lists them and `x11grab -window_id` captures
  one. In Wayland they are chosen in the system picker.
- **Computer sound.** `quicnet-screencast --audio` connects to the output of each program,
  except those of the QuicNet process tree, so the call is left out as in Windows. It needs
  PipeWire as the sound server; with PulseAudio alone the switch stays disabled. The output
  of effects and loopbacks is left out too, because their programs are already captured.
- **Remote control.** X11 uses XTest. In Wayland `LinuxRemoteInput` chooses by what was shared:
  - Hyprland, Sway and others with `zwlr_virtual_pointer_manager_v1` and
    `zwp_virtual_keyboard_manager_v1` (`WlrRemoteInput`): whole monitors only. A monitor that
    cannot be told apart from another one is not controllable. Keys are sent only while the
    shared monitor has the focus, which Hyprland and Sway tell; with other compositors and
    several monitors only the mouse works.
  - GNOME, KDE and others with the RemoteDesktop portal (`PortalRemoteInput`): the system
    asks for the picture and the input together, if control is allowed in the settings.
  - `waylandControl` in `media-capabilities` is false when the desktop offers neither.
  - Someone always has to choose the screen at the computer, so unattended access does not
    work, and `Ctrl + Alt + F12` does not end the control: use the button in QuicNet.

The viewer draws on an X11 child window of the QuicNet window. In a Wayland session the
window therefore runs through XWayland. Without XWayland, or in a browser, QuicNet can
share a screen but cannot show one.

Android bundles ARM64 FFmpeg libraries. MediaProjection or Camera2 supplies an
input Surface; FFmpeg owns the MediaCodec encoder. Component selection is explicit.
The Java MediaCodec API creates the persistent input surface; it does not encode
or decode frames outside FFmpeg. The settings hide what the Android adapter does not
apply: encoder choice, complexity, CRF and the computer sound switch (Android asks
about sound when sharing starts). Rate mode, keyframe interval and rate buffer do
apply. The offered size follows the phone's own display, not the WebView size.
FPS settings are targets; device camera modes and encoder capacity constrain them.

While a screen is shared, Android dims it but does not let it time out. Since Android 15
QPR1 the system ends every capture when the device locks, for example with the power
button, and an app cannot prevent it. The call continues, a notification explains the
pause, and QuicNet asks once for a new consent when the user returns to the unlocked app
(`WaitForReturnAsync`). A share the user stopped is never resumed.

`GET /api/voice/media-capabilities` returns capture availability, concrete native
encoders, display/source dimensions and application FPS/resolution choices.
`?refresh=1` repeats detection. `/api/voice/cameras` lists native camera sources.
Starting a screen or camera capture requires deliberate source selection and the
platform permission where applicable. Cancelling a pending start also stops any
capture that completes late.

Windows tries capture paths in order and keeps the first one that works. Monitors and
the whole desktop use `WindowsScreenReader` (D3D11 with NVENC or the Media Foundation encoder
of the graphics card, H.264 and HEVC only), then
desktop duplication through FFmpeg, then GDI. Windows are captured with GDI. Physical
source bounds are used before scaling. Output preserves aspect ratio without upscaling
or padding. Encoded output is 8-bit SDR 4:2:0.

The still images in the picker come from `WindowsSourcePreview` on Windows: a GDI copy
of at most 480×270, without starting a process for each one. Other platforms, and
sources it cannot read, use FFmpeg.

`shareAudio` in `native-start` adds the computer's sound to a shared screen. Only a
local request may ask for it, and the interface offers it only when
`systemAudioExcludesCall` is true in `media-capabilities`, so the call is not sent back
to its own participants. See [Shared audio](#shared-audio).

## Interface

The call settings (`call-settings.js`) have four tabs: audio, what is sent, what is
received and connection. Every change is saved at once. While something is being
shared, a bar offers to apply the changes to the live transmission or discard them.

`planTransmission()` in `call-screen-quality.js` is the only calculation of size, FPS,
codec, encoder and bitrate. The settings, the source picker and the start of a capture
all use it, so what is shown is what is sent. The priority decides the starting point:

| Priority | Result |
| --- | --- |
| `auto` | Size and FPS fit this computer and what the recipients can receive |
| `detail` | Original size at 30 FPS |
| `motion` | 1080p at 60 FPS |
| `custom` | The user's size, FPS and, if set by hand, bitrate |

The bitrate is always a ceiling. `rateControl` accepts:

- `cbr` spends the same on still and moving images.
- `vbr`, the interface default, spends less on still images.
- `crf` holds one quality (`quality`, 0–51) below the ceiling. Only libx264, libx265
  and NVENC support it. With any other encoder the capture uses `vbr`.

Each encoder in `media-capabilities` lists its `RateControls` and `Presets`; the
complexity slider moves through those presets. The rate buffer holds 16–250 ms.

When a contact configures the capture, `EncoderPresets` in the capabilities gives the same
list for each encoder, `EncoderPreset` in the current settings is the one in use, chosen or
automatic, and sending it back chooses one. `PresetFor` ignores a preset of another encoder.
With a peer that does not send the list, the interface offers the three levels of `Preset`
and says which preset of the encoder each one means.

`keyFrameIntervalMs` 0, the default, sends keyframes only when a receiver asks, joins or
loses data: at a fixed interval each one has to fit in the rate buffer, so a still image
blurs and sharpens again every time. The native Windows capture and Android MediaCodec support it. The
FFmpeg process cannot be asked for a keyframe, so there 0 means every 2000 ms with a buffer
of at least 200 ms, and receivers that cannot ask also get one every 2000 ms. Values from
250 to 5000 ms set a fixed interval.

When an administrator starts a capture without choosing, the sender tries the codecs that
its GPU encodes and the receiver's GPU decodes, in the order AV1, HEVC, H.264, and captures
the main monitor if there are several.

A codec chosen by the user is not silently replaced because a recipient cannot decode
it. The picker and the settings warn who will not see the video.

Reception is configured independently. The low-latency, balanced and smooth
presets use 0 ms / 4 units, 80 ms / 16 units and 350 ms / 64 units respectively.
Up to 150 ms the value is a maximum that adapts to the network; see [Latency](#latency).
The movie preset keeps 5 s in reserve.
Custom playback supports 0–500 ms and 2–96 queued units. The decoder can run in
automatic, hardware-only or software-only mode. Local preview bypasses the video
buffer. Shared audio follows the selected buffer with a 40 ms minimum and
its own clock. Microphone playout remains independent.

### Automatic frame rate

With the automatic priority the rate goes above 60 FPS (90, 120 or 144) only when everything on
the way can follow it. `automaticQuality()` in `call-screen-quality.js` decides:

- **The shared screen** refreshes that often. A window has no rate of its own and stays at 60.
- **The encoder** of the graphics card has 1.5 times the speed it needs. `FfmpegScreenEncoder.Speed.cs`
  measures each one at 1080p (`PixelRate`), in the background and only on a computer with a monitor
  above 60 Hz.
- **Everybody who watches** has a screen that refreshes that often and decodes that format with the
  graphics card. Android also announces what its decoder reaches. Less than 1 % of losses.

Without one of these facts, for example with an older version, the rate stays at 60. Each device
announces its screen in `displayFps` (frame 0x2B) and again when the window moves to another monitor.
The other person's computer sends `EncoderPixelRates` and `MaxFps` when its screen is requested.

If a viewer then shows clearly fewer pictures than it receives in three reports in a row, a
recommended rate (`AutomaticFps`) goes back to 60 for the rest of the share, and is not offered
again in that call. A rate chosen by hand is never changed. Only `WindowsScreenReader` can lower it
without a new start; other captures apply it the next time.

A phone that shares stays at 60 at most.

## Virtual screen

The capture source `virtual:1080x2400` asks for a desktop with that shape instead of a
monitor. `FfmpegScreenEncoder` shows it before capturing and hides it when the capture
stops, fails or changes to another source, so the monitors never stay off without a viewer.

| System | How |
| --- | --- |
| Windows | `WindowsVirtualScreen` turns on the monitor of [Virtual Display Driver](https://github.com/VirtualDrivers/Virtual-Display-Driver) as the only one. The change is not saved, so Windows goes back to its own arrangement. |
| Linux, X11 | `X11VirtualScreen` gives the desktop the requested size and scales it to the main monitor, like `xrandr --scale-from`. No driver. Servers without scaling (Xvfb, most virtual ones) do not offer it. |
| Linux, Wayland | Not available. |

- **Shapes.** Windows refuses a monitor with more than 100 sizes, so the driver offers a
  catalogue of 89: a short side of 1080 and ratios 2 % apart, both upright and lying.
  `ScreenShape.Closest` picks the nearest one, within 1.5 % of the device.
- **Guard.** Before changing anything a second process of QuicNet (`--virtual-screen guard`)
  receives the previous arrangement through a pipe. If QuicNet dies, the pipe closes and the
  guard restores the monitors.
- **Somebody at the computer.** `WindowsLocalPresence` listens to the physical mouse and keyboard
  while the screen is on. A key or 600 counts of mouse movement within a second bring the monitors
  back, end the remote control and leave the contact watching the main monitor. Injected input,
  including that of the contact, carries no device and does not count. Only that something was
  pressed is known, never which key. The first 1.5 seconds are ignored, because the devices
  connected to the monitors come back with them. Only Windows.
- **Silent viewer.** While the screen is on, a viewer that says nothing about the video for
  60 seconds (`ViewerSilence`) loses it, even if its call looks connected. From half of that time
  it is sent a key frame every 5 seconds, so one that can still see the picture answers.
- **Refusals.** Windows rejects every change while it is locked. `VirtualScreen` tries again each
  second until the monitors are back, and extends the desktop to all of them if the previous
  arrangement is no longer valid.
- **Driver.** The files in `native/virtual-screen` are embedded in the Windows build, signed by
  their authors and unmodified. `install-virtual-screen` opens a question on the controlled
  computer; only an accepted one starts the elevated `--virtual-screen install`, which copies
  them to `%ProgramFiles%\QuicNet\virtual-screen`, writable only by administrators.
- **Capabilities.** `VirtualScreen` is `ready`, `missing`, `asking` or absent. Older peers ignore it.
- **Control.** Changing the screen restarts the capture. The peer that asked for the change while
  controlling recovers the control without a new question, once and within 30 seconds.

`ReopeningScreenReader` keeps a transmission alive when Windows takes the picture away: the
administrator question, a locked computer or a rearranged graphics card. It reopens the capture
with increasing timestamps. It gives up after 15 seconds, or 130 while the protected desktop is
on screen, and ends the transmission if the monitor comes back with another size.

`--test-virtual-screen` uses a fake driver. `--test-virtual-screen-live` switches the real
monitors off for a few seconds and needs the driver; `--crash` checks the guard.
`--setup-virtual-screen [--remove]` installs or removes it and shows the administrator question.

## Shared audio

Audio shared with a screen always crosses the network as Opus, whichever capture
produced it (Windows process loopback, Android playback capture or the WebView).
It is stereo, 48 kHz, 20 ms per packet, encoded once for every viewer with the
Opus "audio" application (music and effects, not only speech). Nothing is negotiated:
an earlier version mixes it down to mono by itself.

The bitrate is its own setting, independent from the microphone: 24–256 kbps,
128 kbps by default, saved in the preferences and applied while sharing.

- `GET /api/voice/screen-share/audio-settings` returns `codec`, `bitrate`,
  `minimumBitrate`, `maximumBitrate`, `defaultBitrate`, `channels` and `frameMs`.
- `POST` to the same path with `{"bitrate": 64000}` changes it; values outside
  the limits are rejected with 400.
- Each entry of `activeCalls` in `/api/voice/state` has `screenAudioSupported`.

Wire format: each peer announces support with control frame `0x2F` (a version byte,
then the [loss protection](#loss-protection) flags). Audio uses frame type `0x30` with
`[0x02][sequence 2B][milliseconds 2B][Opus]`, little endian. The receiver
decodes it to interleaved stereo, conceals up to five missing packets and hands PCM to the interface.
A peer that does not announce support receives video but **no audio**: raw PCM
is never sent. Frame `0x23` (raw PCM) is still played when an older version
shares with this one.

## Delay panel

**Ver retardo**, in the menu of a video (right click or long press) and in the extra options of the
remote control, shows what each stage takes, the sum, and what to change about the slowest one.
`call-video-delay.js` asks once per second, only while it is open. It stays over the picture, because
the measurements stop when the picture is hidden.

Each side measures its own part, as the median of the last 256 pictures. The viewer adds `waitMs` and
`showMs` to its report (0x2E), and the sender answers with frame 0x33,
`{generation, encodeMs, queueMs, networkMs}`, to a viewer that announces `timingReportVersion` 1. With
an older version the missing part says **Sin medir** and the total is a minimum. `networkMs` is an
estimate: the confirmation time minus half a round trip. The refresh of the monitors is not counted.

## Loss protection

A sender can add data that lets the receiver rebuild what was lost without waiting for
a retransmission. Voice, screen audio and video are configured separately:

- `GET /api/voice/redundancy` returns `voice`, `screenAudio` and `video`.
- `POST` with any of them changes it. Values are `off`, `auto` (default), `medium` and
  `high`; anything else is rejected with 400. They are saved in the preferences.

`medium` and `high` always add one or two levels. `auto` adds one from 0.5% loss and two
from 3%, and goes down one level after 15 calm observations. For video on a route slower
than 80 ms the limits are 0.05% and 0.4%, because there a retransmission always cuts the
picture. For video, `auto` adds nothing while the path is congested, or when the receiver
has a fixed margin (more than 150 ms) that leaves enough time for a normal retransmission.

- **Voice:** the packet carries an Opus speech summary (DRED) of the previous 120 ms, in
  alternate packets with `medium` (about 17 kbps more) and in all with `high` (about 34).
  The voice is encoded once; the summary is removed for whoever does not need it. While the
  path is congested, `auto` stays at one level. A summary is only sent after 200 ms of
  continuous voice to that person, so it never describes speech from a mute.
- **Screen audio:** each packet repeats the previous one or two Opus frames
  (`RedundantAudioPacket.cs`, codec byte `0x03`). Summaries only model speech and would
  spoil music. Voice copies from earlier versions are still understood.
- **Video:** the unit is split into up to eight data shards plus one or two of parity
  (`VideoShards.cs`, frame `0x31`). Each shard has its own QUIC stream, and the sender
  resets the remaining ones as soon as enough were acknowledged.

The second byte of `0x2F` says what a peer understands: 1 voice copies, 2 screen audio
copies, 4 video shards. Nothing extra is sent to a peer that did not announce it, or
over a connection that is not native QUIC. The policy is in
`VoiceCallHandler.Redundancy.cs`, and the connection tab shows, for
each person, the delay, the loss and what is being added at that moment.

## Codec compatibility

The evidence distinguishes verified hardware, verified software,
unsupported and pending per participant and codec. A baseline result is supported
by real decoded synthetic frames at the displayed test dimensions, not an API
preference. It does not certify arbitrary profiles, resolution or FPS. Remote
results are peer announcements. Peer requests read the cached codec inventory without allocating decoder surfaces.
The final profile and effective playback are validated by the first real frames.
Concurrent call joins share one detection task; only explicit refresh repeats it.
Each codec shows two indicators: how this computer encodes it and how the recipients
decode it. The second one opens the detail of each participant. A peer authorized to adjust a remote transmission
can see the same evidence for that transmission's audience.

Native HWND/SurfaceView presentation is outside the WebView and above it. The header
controls lie over the picture: `overlays` in `POST /api/voice/native-video/layout` lists
up to 16 rectangles that are cut out of the native surface, so the controls stay visible
and receive the pointer, also in fullscreen. Dialogs hide video surfaces; ancestor clipping and device
pixel ratio are included in geometry updates. Hidden streams release decoding
resources and wait for a new keyframe when visible again.

## Protocol

No container travels over the network. Windows uses local Matroska/IVF parsers to
extract access units. Android receives packets from FFmpeg's encoder and retains
AVC/HEVC parameter sets or AV1 sequence headers for late joins.

Video payload: `[flags:1][metadata length:2 big endian][JSON][encoded access unit]`.
Metadata fields are codec string `c`, optional base64 configuration `d`, PTS in
microseconds `t`, producer generation `g`, width `w` and height `h`. The low flag
bit marks random access and bit 1 indicates metadata. Codec IDs are H264=1,
VP9=3, AV1=4 and HEVC=5. Windows AVC/HEVC use avcC/hvcC and corresponding length
prefixes; Android uses Annex B configuration and packets. FFmpeg accepts both.
AV1 uses low-overhead OBUs.

Control frames 0x27/0x28 request and reply to an exact decoder configuration
query, including cached diagnostic mode/reason. This is codec availability, not
a claim that the requested profile was decoded. Frame 0x2B announces native capabilities:
engine availability, supported/hardware codec masks and individual codec evidence.
The existing codec-mask announcement remains for older peers. Missing native
announcements are pending, never assumed to prove hardware support.

Negative/unknown profile checks are visible and do not change the sender's codec.
The existing per-peer gating skips undecodable video while announcements and voice
continue. Runtime automatic decoding can retry software on the next keyframe
following a hardware failure; hardware-only mode reports failure instead.

Each receiver owns its FFmpeg decoder and presentation context on one worker.
Queue overflow clears dependent compressed units and waits for a keyframe. The
queue also has a 16 MiB ceiling and a 2 MiB access-unit limit. Stale generations
are ignored. Decoded intermediate frames may be discarded before presentation.
On native QUIC with media streams negotiated, each video unit travels on a
cancellable unidirectional stream. The receiver's buffer is advertised as an
optional big-endian `uint16` in bytes 14–15 of the codec capability payload
(`0x24`). A sender without the extension uses its existing deadline. Updated
peers allow `250 ms + bufferMs + 2 RTT` for video delivery and wait up to
`max(bufferMs, min(400 ms, 20 ms + 1.5 RTT))` for a predecessor, so a retransmission
arrives in time on a distant route. A keyframe never waits. Keyframe recovery resumes
playback when dependencies are missing. Shared audio keeps a separate transport budget.

## Latency

What a picture goes through, and what keeps each step short:

1. **Capture.** With one monitor, `ddagrab` returns when Windows presents a change instead
   of on a fixed grid (`paced_timeout` in `patch_ffmpeg.py`). A still picture repeats at the
   requested cadence. Several monitors are composed on a grid.
2. **Gate.** Before each capture `ScreenFlow.Ready()` checks the queue of the network. If it
   is longer than 1.5 frames (at least 30 ms), nothing is captured until the excess drains:
   waiting before the capture sends a recent picture, waiting after it sends an old one.
3. **Encoding.** NVENC or Media Foundation without B-frames, on a thread of its own with the
   highest priority and, when Windows allows it, high priority on the GPU. The rate buffer is at most 40 ms while this computer
   is being controlled. Changing the rate does not restart the encoder with a keyframe.
4. **Queue.** `VideoQueueMonitor` compares how long the acknowledgements of each unit take
   with the fastest recent ones. The difference is what waits in the network. A unit that
   was overtaken by later ones is a loss, not a queue.
5. **Rate.** `ScreenBandwidthController` lowers the rate after 120 ms of lasting queue, to
   what the network has really delivered, and raises it in small steps. Below a third of the
   requested bitrate it lowers the FPS (down to 15) and then the bitrate (down to an eighth).
6. **Transport.** One stream per unit, the oldest with the highest priority, plus the
   [loss protection](#loss-protection).
7. **Playback.** `VideoPlayoutClock` waits only for the variation of the network, up to the
   chosen margin, and gives the delay back after a cut. A computer that is being controlled
   is shown on arrival, whatever the preference is (except the movie preset).

Steps 2, 3 and 5 need `WindowsScreenReader`. The FFmpeg process and Android MediaCodec keep
their rate; the rest applies to them too. With several viewers the slowest one lowers the
rate for everybody.

`--test-screen-latency` checks a narrow and a lossy network. To compare a change, use
`--benchmark-screen-latency [--network=lan|wifi|narrow|far|drop] [--seconds=14] [--trace]`:
real QUIC over simulated networks with synthetic pictures, without GPU. The
`--benchmark-screen-capture` option measures the capture and NVENC on the main monitor, or
Media Foundation with `--mf`.
Both need `--verbose` to print the table.


## Build and verification

`bash scripts/build-native-media.sh win-x64` or `android-arm64` cross-compiles the
pinned libraries. `--bridge-only` rebuilds the C++ bridge against an existing build.
`scripts/package-native-media-source.sh` prepares corresponding upstream sources,
patches, build instructions and redistribution licenses. The release publisher
includes that archive and verifies the existing signing identities.

Run on the PC:

```powershell
python native/media/test_decoder.py --render
dotnet run --project QuicPunchTests -c Release -- --test-native-video
dotnet run --project QuicPunchTests -c Release -- --test-platform-video
dotnet run --project QuicPunchTests -c Release -- --test-ffmpeg-screen
dotnet run --project QuicPunchTests -c Release -- --test-screen-latency
node scripts/test-web.mjs --web
node scripts/test-web.mjs --browser
```

The C ABI tests decode real samples and exercise native Windows presentation.
Managed tests cover all four software codecs, hardware evidence, buffering,
hidden/stop lifecycle, malformed input and native capture packetization roundtrips.
Browser suites test controls and geometry against simulated native APIs; they do
not prove native rendering. The isolated AOT release must decode all four codecs
using only its bundled libraries. Android package validation checks native
libraries and release signing; final device execution requires an authorized
Android device. Do not use the user's Quest devices.
