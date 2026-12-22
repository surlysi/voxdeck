# VoxDeck

A live voice changer, mic cleaner and audio mixer for Windows.

- **Noise cancel, echo cancel and room echo** sliders for your mic
- **29 voices**: women, men, kids, characters and places, plus any you save yourself
- **Mic profiles**, including a podcast-style studio sound
- **Mixer**: 5 inputs to 4 outputs, with recording and feedback protection
- **Simple by default.** *Show advanced* opens every control

## Install

Download `VoxDeck-Setup` from [Releases](../../releases) and run it. It needs 64-bit Windows 10 (1809) or later. The setup isn't code-signed, so Windows may show a SmartScreen warning.

## Use it in Discord, games or OBS

1. Install [VB-Cable](https://vb-audio.com/Cable/) and restart your PC.
2. In VoxDeck, turn on **Send my voice to apps**.
3. In the other app, choose **CABLE Output** as the microphone, and turn off its own noise suppression.

VoxDeck has to stay open while you talk.

## Good to know

- Cleaning and changing a voice adds a delay, roughly 0.1 to 0.2 seconds. That is fine for chat, but distracting if you listen to yourself live. Use **Test my voice** instead.
- Echo cancel is for speakers. With headphones, leave it at 0.
- Voices are made by reshaping your own voice, so they follow how you speak. They do not imitate specific people.
- Settings are stored in `Documents\VoxDeck`.

## Build

With the .NET 10 SDK:

```powershell
.\setup\build.ps1
```

`VoxDeck.exe --selftest` runs the sound tests. `VoxDeck.exe --render in.wav out.wav "Podcast Studio" "Woman"` processes a file.

| File | What it does |
|---|---|
| `Engine.cs` | Devices, routing, recording |
| `Cleanup.cs` | Echo cancelling, steady noise, room echo |
| `Denoise.cs` | RNNoise neural noise removal |
| `Shifter.cs` | Voice changer |
| `Dsp.cs` | Gate, tone, loudness, clock-drift correction |
| `Params.cs` | Every control, and the built-in voices |

## Licence

[MIT](LICENSE). Bundled components are listed in [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt).
