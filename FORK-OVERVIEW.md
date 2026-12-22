# Amanu fork: offline echo removal and faster Windows transcription

A fork of [gsamat/amanu](https://github.com/gsamat/amanu) ("Records and transcribes online meetings"). It adds offline echo removal, more local Parakeet models, mixed-language calls, Gemini as an optional cloud engine and faster, measured transcription to the Windows app.

Fork: [Palo007/amanu](https://github.com/Palo007/amanu), branch `master`. Fork version: **0.9.1** (upstream is 0.6.x).

## Get it

Download the Windows portable zip from [Releases](https://github.com/Palo007/amanu/releases/latest), unzip it and run `Amanu.exe`. It has no installer and no auto-update.

Or build from source:

```powershell
dotnet publish windows\src\Amanu.App\Amanu.App.csproj -c Release -r win-x64 --self-contained true --property:Version=0.9.1 -o windows\artifacts\publish
```

Run `windows\artifacts\publish\Amanu.exe`. Fork builds are not code-signed, so Windows SmartScreen may warn you.

## What is in this fork's master

- Upstream `master` (Windows 0.6.6 links only) does not hold the Windows source. The Windows app lives on upstream's Windows development branch. This fork's `master` includes that work (about 98 commits by the upstream author), merged with upstream `master` up to Windows 0.6.6.
- The items below are new in this fork. Newest first: [0.9.1](#091), [0.9.0](#090), [0.8.0](#080-speed-and-quality-round); the tables describe the first round, 0.7.0.
- Upstream's own `FORK.md` (the history from quill) is unchanged. This file is separate.

## What this fork adds

### Offline echo removal (LocalVQE)

Since 0.9.0 the default is the echo solver, not LocalVQE. See [windows/ECHO_REMOVAL.md](windows/ECHO_REMOVAL.md).

| Item | Benefit | Platform | Where |
|---|---|---|---|
| Echo removal before transcription | Your mic track is cleaned of the other side's voice. Fewer double words in the transcript. | Windows (ported from the macOS feature) | `windows/src/Amanu.Core/Processing/EchoCancellation.cs`, `windows/src/Amanu.App/OfflineEchoAudio.cs` |
| Setting `offline_echo_cancellation`, on by default | You can turn it off. It falls back to the raw mic if it fails. | Windows | `windows/src/Amanu.Core/Configuration/` |
| Delay estimated over the whole file first | Fixes a wrong delay lock on real recordings. Echo fell to -70.9 dB (was -52.7 to -54.9 dB without it). | Windows | `EchoCancellation.cs` |
| Bundled `liblocalvqe.dll` and model | Works offline. No download. Model is checked by SHA-256. | Windows | `windows/native/localvqe/` (patch, rebuild steps, licenses in `windows/Licenses/`) |
| Library is never unloaded | Fixes a freeze: the queue stuck on "transcribing..." at 0% CPU after echo removal. | Windows | `EchoCancellation.cs` |

### Local models

| Item | Benefit | Platform | Where |
|---|---|---|---|
| `parakeet-ultra` engine (downloaded) | Another local Parakeet model to choose. | Windows | `windows/src/Amanu.Core/Processing/LocalModels.cs`, `windows/src/Amanu.App/ModelManager.cs` |
| `parakeet-sk` engine (KInIT Slovak fine-tune) | Local Slovak transcription. Needs a locally converted model file. | Windows | same files |

### Transcription speed (measured)

| Item | Benefit | Platform | Where |
|---|---|---|---|
| Per-stage timings in `transcribe.log` | You can see where the time goes: decode, echo removal, ASR per track. | Windows | `windows/src/Amanu.App/ProcessingCoordinator.cs` |
| `Amanu.exe --measure-transcription` and `Measure-Transcription.ps1` | Repeat a run on a copy of a recording. Prints timings, words and WER. | Windows | `windows/scripts/Measure-Transcription.ps1`, `windows/src/Amanu.App/MeasureTranscription.cs` |
| Explicit thread count and BelowNormal priority | ASR is faster because batch work no longer loses CPU to other apps. | Windows | `windows/src/Amanu.App/TranscriptionServices.cs` |
| Mic and call tracks transcribed at the same time | ASR is faster: two tracks with half the threads each. Live speech still stops both. | Windows | `windows/src/Amanu.App/TranscriptionServices.cs` |
| GPU (Vulkan) transcription with CPU fallback | ASR runs on the GPU when `local-runtime` has `ggml-vulkan.dll` (official transcribe.cpp v0.1.3 module, pinned hash, +74 MB). A failed GPU run is done again on the CPU. `AMANU_ASR_BACKEND=cpu` turns it off. | Windows | `TranscriptionServices.cs`, `windows/scripts/Build-LocalRuntime.ps1` |

Measured on a 14-minute call (CPU only, same words in the output):

| Step | ASR time | Total |
|---|---|---|
| Step 0 (Idle priority, CLI default threads) | 238.7 s | 362.9 s |
| Step 1 (16 threads, BelowNormal) | 199.0 s (about -17 %) | 319.9 s |
| Step 2 (both tracks at once, 8 + 8 threads) | **162.7 s** (about -32 % vs step 0) | 285.9 s |
| Step 7 (GPU, integrated AMD Radeon, tracks one after the other) | 124.6 s | 243.4 s |
| Step 7 + step 2 (GPU, both tracks at once) | **100.1 s** (about -58 % vs step 0) | 222.7 s |

Another call: ASR 259.4 s → 238.8 s (step 1) → 218.0 s (step 2), about -16 % in all. Numbers move about 10 % between runs. Details: [docs/roadmap-speed.md](docs/roadmap-speed.md). Source review: [docs/reviews/](docs/reviews/).

Quality check on a quiet speaker (one minute, hand-checked): Parakeet had 0.0 % WER over 152 words.

### Speech level normalization (off by default)

| Item | Benefit | Platform | Where |
|---|---|---|---|
| Setting `transcription.level_normalization` (`auto` / `off`, default `off`) | With `auto`, a copy of each track is brought toward −20 dBFS by a slow AGC before recognition: quiet speakers up (max +20 dB), loud ones down (max −12 dB), silence held, peak limiter. Use it on a recording where quiet words are lost, then transcribe it again. The recording is not changed. | Windows | `windows/src/Amanu.Core/Processing/SpeechLevels.cs`, `windows/src/Amanu.App/LevelAudio.cs` |
| Levels in `processing.json` and `transcribe.log` | Floor, speech level before and after, and gain range per track. | Windows | `ProcessingCoordinator.cs` |
| `Measure-Transcription.ps1 -LevelNormalization auto` | Compare WER with and without it on a copy, without a change to `config.json`. | Windows | `windows/scripts/Measure-Transcription.ps1` |

No recording found so far loses quiet words, so it stays off by default. See step 4 in [docs/roadmap-speed.md](docs/roadmap-speed.md).

### UI

| Item | Benefit | Platform | Where |
|---|---|---|---|
| Recordings window changes | Small fixes to the recordings list. The commit has no description. | Windows | `windows/src/Amanu.App/RecordingsWindow.cs` |

### Tests and tools

| Item | Benefit | Platform | Where |
|---|---|---|---|
| Echo removal tests | Guards the echo code. | Windows | `windows/tests/Amanu.Core.Tests/OfflineEchoTests.cs` |
| ASR thread test | Guards the thread-count rule and the even split between tracks. | Windows | `windows/tests/Amanu.Live.Tests/LocalAsrThreadsTests.cs` |
| Measure script with reference scoring | Scores a transcript against a reference. Supports one-speaker references and `-ScoreOnly`. | Windows | `windows/scripts/Measure-Transcription.ps1` |

## Who should use it

- You record calls on Windows and want echo removed offline.
- You want local Parakeet, including Slovak.
- You want to measure and tune transcription speed.

## Who should stay on upstream

- You use macOS. This fork adds nothing for macOS (the echo feature already exists there).
- You want a signed installer and auto-update. Upstream ships them. This fork ships only an unsigned portable zip.
- You want the most tested build. Upstream's releases are validated on clean installs.

## Status

| Area | State |
|---|---|
| Echo removal, model choice, timings, thread setting | Done and measured on two real recordings (2026-11-06). All 211 Windows tests pass. |
| Roadmap steps 0, 1, 2 and 7 (measure, threads, both tracks in parallel, GPU) | Done. All 232 Windows tests pass. |
| Roadmap step 4 (level normalization) | Built, off by default. |
| Roadmap step 3 | Open: system track during echo removal. |
| Skip silence (0.8.0) and one model load per track (0.9.0) | Done. |
| Release builds | Windows portable zip on GitHub since 0.7.0. No signing, no auto-update. `windows/scripts/Build-Share.ps1` can also pack an installer to hand to a friend. |
| Wider hardware testing | Measured on one PC (Ryzen 7 5800H). Not tested elsewhere. |

## 0.9.1

- The tray menu stays open when an Amanu window is in the foreground. Before, it closed at once, and Quit was out of reach. See `windows/src/Amanu.App/TrayIconService.cs`.

## 0.9.0

| Item | Benefit | Where |
|---|---|---|
| Echo menu with two choices, Best and Fast | Best keeps most of your words. Fast needs about a fifth of the time. | [windows/ECHO_REMOVAL.md](windows/ECHO_REMOVAL.md) |
| Mixed-language calls | An unsure part is heard again with the other Parakeet model. | `windows/src/Amanu.Core/Processing/MixedLanguage.cs` |
| Slovak calls go to Parakeet Slovak by themselves | No need to change the model for each call. | [windows/SLOVAK_MODELS.md](windows/SLOVAK_MODELS.md) |
| The call app's own sound is recorded too | The other side is kept when the call plays on another device. | `windows/src/Amanu.App/` |
| Gemini, optional | Cloud engine for the final transcript, and the default engine for live captions. Needs your own key and sends audio to Google. | `windows/src/Amanu.Core/Processing/` |
| Glass look, themes, caption bar | Captions stay visible over the call. | `windows/src/Amanu.App/` |
| Summaries again, for Slack, with a people list | Compare engines, paste into Slack, get full names. | `windows/src/Amanu.App/` |
| Test suite for transcription quality | Changes are scored, not guessed. | [windows/tests/quality/README.md](windows/tests/quality/README.md) |

Changed defaults and known limits: [windows/RELEASE_NOTES.md](windows/RELEASE_NOTES.md).

## 0.8.0 (speed and quality round)

- Skip long silence before ASR (Parakeet): ASR about 14-18 % faster. Off switch: `AMANU_SKIP_SILENCE=0`.
- Custom words: `%LOCALAPPDATA%\Amanu Data\custom-words.txt`, one entry per line. Empty list = no change. Sent to AssemblyAI and ElevenLabs; strict post-ASR fix for local/OpenAI. Raw text kept in `transcript.raw.json`.
- Off by default, opt-in switches: `AMANU_PAUSE_CUTS=1` (fails quiet-speaker test), `AMANU_ASR_OVERLAP=1` (no gain), `AMANU_ECHO_WORKERS=8` (faster echo, audio differs), `AMANU_ECHO_THREADS`.
- Details and numbers: `docs/roadmap-speed.md`.
