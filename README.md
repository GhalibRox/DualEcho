<p align="center">
  <img src="docs/banner.svg" alt="DualEcho — two Echo speakers, one perfectly timed sound" width="100%">
</p>

<p align="center">
  <a href="https://github.com/GhalibRox/DualEcho/releases/latest"><img alt="Download" src="https://img.shields.io/badge/download-latest%20release-35D6FF?style=for-the-badge"></a>
  <img alt="Windows 10 / 11" src="https://img.shields.io/badge/Windows-10%20%2F%2011-6A7BFF?style=for-the-badge">
  <img alt="No install" src="https://img.shields.io/badge/install-none%20needed-00D2C8?style=for-the-badge">
  <img alt="MIT licence" src="https://img.shields.io/badge/licence-MIT-8A93A6?style=for-the-badge">
</p>

**DualEcho plays your PC's sound on two Bluetooth speakers at the same time** — built for an Echo Dot Max and an Echo Dot (5th gen) paired over Bluetooth.

Windows will happily pair with two speakers, but it only plays on one. DualEcho sends the sound to both, lines them up with a microphone so they sound like one speaker instead of an echo, and keeps them that way.

<p align="center">
  <img src="docs/window.png" alt="The DualEcho window" width="820">
</p>

## Why you'd want it

- **Both speakers, one sound.** Everything your PC plays — Spotify, games, films, the browser — comes out of both speakers together.
- **Lined up, not just "close".** Bluetooth speakers each add their own delay, and it changes every time they connect. DualEcho measures it with your microphone at every start and lines the pair up to within about 0.05 ms.
- **Stays lined up.** Two speakers drift apart slowly while they play. DualEcho learns how fast yours drift and corrects it as it goes.
- **A real stereo pair.** Put one speaker on the left and one on the right, or let both play everything.
- **One volume for both.** Link the volumes, and your keyboard's volume keys drive the speakers.
- **Made for films.** The sound's delay behind the picture is held at one round figure, so you set your video player's audio offset once and forget it.
- **Stays out of the way.** It lives in the notification tray, can start with Windows, and mutes your normal output while the speakers play.
- **Nothing to install.** One small program, no drivers, no account.

## Get it

1. Pair both speakers with Windows over Bluetooth (Settings → Bluetooth & devices).
2. Download **DualEcho.zip** from the [latest release](https://github.com/GhalibRox/DualEcho/releases/latest) and unzip it anywhere.
3. Run `DualEcho.exe` and press the power button.

You'll hear a few quiet chirps on each speaker for a few seconds. That's the line-up; a microphone has to be connected for it to work.

Windows may warn that the program is from an unknown publisher, because it isn't code-signed. The whole source is in this repository if you'd rather build it yourself.

## What's in it

| | |
|---|---|
| <img src="docs/tray-menu.png" alt="Tray menu" width="300"> | **Tray menu** — status, start and stop, re-sync, and a volume slider for all speakers, one right-click away. Closing the window keeps the music going here. |
| <img src="docs/lip-sync.png" alt="Lip-sync panel" width="300"> | **Lip-sync panel** — shows how far the sound trails the picture and the exact setting for VLC, MPC-HC and mpv to cancel it. |
| <img src="docs/settings.png" alt="Settings" width="300"> | **Settings** — start with Windows, play on launch, mute the normal output, volume keys, automatic line-up, and the steady lip-sync figure. |

## Watching video

Bluetooth speakers buffer the sound before they play it — about a third of a second on an Echo. No program on the PC can remove that, so the sound arrives after the picture. DualEcho measures the total and pads it to a round, steady figure (400 ms on the author's speakers). Tell your player to play the sound that much earlier:

| Player | Setting |
|---|---|
| VLC | Press `J` eight times, or Tools → Track Synchronization → −0.400 s |
| MPC-HC | Audio delay −400 ms |
| mpv | `--audio-delay=-0.400` |
| YouTube, Netflix and other browser video | Can't be shifted, so the sound stays behind the picture there |

Use the figure the Lip-sync panel shows for your own speakers.

## Good to know

- The line-up is exact where your microphone sits. Sit somewhere else and the speakers are off by the difference in distance, about 0.3 ms for every 10 cm.
- A virtual microphone (from headset software, for example) gives wrong readings. DualEcho listens on every microphone it finds and trusts the one that hears the chirps first, which is the real one.
- Over a long session the speakers' own delay creeps up, by roughly 40 ms an hour on the author's pair. DualEcho absorbs the first part of that; behaviour over several hours hasn't been measured.
- It was developed and measured on one setup: an Echo Dot Max and an Echo Dot (5th gen) on Windows 11. Other speakers should work, but haven't been tested.

## How it works

DualEcho records what Windows is playing (WASAPI loopback) and plays it again on each speaker, with each speaker's playback locked to that speaker's own clock. To line them up it plays short rising and falling sweeps on each speaker, listens for them with the microphone, and delays the faster speaker by the difference. While playing, it nudges the delays to cancel the drift it has learned for that pair, and re-checks quietly during a pause.

## Build it yourself

There is nothing to install: it builds with the C# compiler that ships with Windows.

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

That produces `DualEcho.exe` next to the source. The program is plain C# and WPF on .NET Framework 4.x, with no packages:

| File | What it holds |
|---|---|
| `Audio.cs` | Capture, the timing engine, the resampler, the microphone line-up |
| `App.cs` | The window, tray icon, settings and everything in between |
| `Ui.xaml`, `Tray.xaml` | The window and the tray menu |
| `images/` | Speaker pictures shown on the cards (optional — put your own `echo-dot-max.png` and `echo-dot.png` here) |

## Licence

[MIT](LICENSE).

DualEcho is an independent project. It is not affiliated with, endorsed by or sponsored by Amazon. Echo, Echo Dot and Alexa are trademarks of Amazon.com, Inc. or its affiliates.
