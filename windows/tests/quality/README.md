# Quality suite

Measures transcription accuracy and echo removal without anybody checking text by
hand. Every score comes from public Slovak test sets with exact transcripts, or from
calls `quality.py` mixes itself, so it knows every word said and every sample of echo
and noise it added.

```
py quality.py prepare     # once: downloads about 1.2 GB, builds 98 test recordings
py quality.py all --modes all --yes   # run + report + check; about 3 hours on a Ryzen 7 5800H
```

Close Amanu first. The suite runs `artifacts\publish\Amanu.exe --measure-transcription`
(or `--exe <path>`) on each recording, so it tests the whole pipeline the app uses:
decode, echo removal, level normalization, the local engine and the transcript echo
filter. It needs Python 3 with `numpy`, `scipy`, `soundfile`, `pyarrow` and `rapidfuzz`.

Data and runs live in `%USERPROFILE%\Amanu Quality Set` (`AMANU_QUALITY_SET` moves it),
never in the repository. A run resumes where it stopped: `py quality.py run --name <run>`.
`--only <regex>` runs some recordings only.

`run` prints its plan (jobs, hours, echo models) before it starts. It needs `--modes a,b`
(or `--modes all`) whenever echo calls are in the plan, and `--yes` for a plan longer than an
hour: both stopped runs that would have spent hours on models nobody needed. After each
job, `run` saves the signal scores to `audio-metrics.json` and deletes the cleaned mic copy,
so a run stays small and can be scored again after any cleanup; `--keep-audio` keeps the
copies for a study that reads them.

## What it measures

| Recordings | Source | Score |
|---|---|---|
| `asr-fleurs-*` | FLEURS Slovak test, 792 read sentences (CC BY 4.0) | WER and CER on clean speech |
| `asr-voxpopuli-*` | VoxPopuli Slovak test, 604 parliament segments (CC0) | WER and CER on clean, partly spontaneous speech |
| `echo-*` | Mixed calls, see below | WER of my words, echo words leaked into my text, echo removed, my voice level in double talk |
| `aec-real` | 40 far-end clips from the Microsoft AEC Challenge ICASSP 2022 test set, recorded on real devices | Echo removed on real hardware |

WER is words wrong per 100 reference words; CER the same for characters. Both texts are
lower-cased and stripped of punctuation first.

### The mixed calls

"Me" speaks ten FLEURS sentences into the mic and "them" eight other sentences on the call
track, in five blocks: them alone, me alone, both at once, them alone, me alone. Their
voice reaches the mic again through a soft-clipping speaker, a computed room (80 ms
latency and 0.30 s reverb in room A, 180 ms and 0.55 s in room B) and is mixed in at a
fixed level against my voice (SER +5, −5 and −15 dB; lower is louder echo). Real noise
from DEMAND is added at a fixed level against my voice (SNR none, 20, 10, 5, 0 and
−5 dB; lower is louder noise): office and cafeteria over the whole grid, street and
living room at four points. Each call runs with echo removal off and with `sonora`,
`fast` and `thorough`; `off` is the floor every remover must beat.

Scores for a mixed call:

- **My WER**, and **echo words**: words from their sentences that turn up in my transcript.
- **Echo removed** (ERLE): how much quieter the parts where only they talk became. Noise
  stays in, so this is capped by the noise floor.
- **My voice in double talk**: how loud my own voice still is where both talk, in dB
  (0 is best), and how much cleaner it got (SI-SDR gain).
- **Where it breaks**: the noise level at which my WER first passes 1.5 × its clean value
  plus 5 points.

## Two languages in one call

The suite's calls hold one language each. This was measured beside it in December 2026, with
FLEURS sentences of both languages joined into calls (Parakeet, wrong words per 100):

| Track | Before | After |
|---|---|---|
| Slovak and English mixed, 677 words, Parakeet Slovak | 50.1 | 7.2 |
| Slovak only, 755 words | 7.0 | 7.0 |
| English only, 762 words, Parakeet Ultra | 5.9 | 5.9 |
| Slovak in café noise as loud as the speaker | 85.0 | 17.0 |
| English in the same noise | 69.2 | 20.1 |

- **Mixed** (`MixedLanguage.cs`): in a 60 s chunk Parakeet settles on one language and writes nothing for
  the other. A chunk with over 5 % of its speech without a word, or a mean token sureness under 0.95, is
  heard again in pieces cut at pauses, and an unsure piece is heard by the other model too. Cutting every
  chunk made English worse (4.2 to 5.4). A sureness limit of 0.97 heard half the minutes of 33 real ones
  again for no gain; the limits here start in about one of five.
- **Noise** (`SilenceSkip.cs`): the skip took speech for silence when it stood under 6 dB over the noise.
- **Speed** (`SpeechEngineWorker.cs`): the model is loaded once per track, not once per piece. A real
  9-minute call took 87 s instead of 146 s, with the same words. `AMANU_ASR_WORKER=0` goes back to
  transcribe-cli.
- **VoxLock** (voice isolation, Apache-2.0) was tried and left out: with one other person talking near the
  microphone it cut English from 98 to 21 and Slovak from 55 to 41, but in café noise it was worse than
  nothing (Slovak 61 to 73), and it needs almost half the length of the call on this CPU.

## Regression check

`py quality.py check` compares the last run with `baseline.json` and exits 1 when clean
WER rose by more than 1 point, mixed-call WER by more than 2 points, echo words by more
than 10, or echo removed fell by more than 3 dB. `--update-baseline` makes the last run
the new baseline; do that only on purpose, after reading its report.

## Licenses of the data

The data is downloaded, never committed. FLEURS: CC BY 4.0. VoxPopuli: CC0 (European
Parliament legal notice). DEMAND: Creative Commons (the Zenodo page states both CC BY 4.0
and CC BY-SA 3.0). AEC Challenge clips: the terms of the Microsoft AEC Challenge.
