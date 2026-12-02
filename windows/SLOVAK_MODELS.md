# Slovak meetings: Parakeet Slovak and Parakeet Ultra

Amanu for Windows has two local Parakeet models that can write a Slovak
transcript:

| | Parakeet Ultra (`parakeet-ultra`) | Parakeet v3 Slovak (`parakeet-sk`) |
|---|---|---|
| What it is | A multilingual Parakeet, 25 European languages | KInIT's Slovak fine-tune of Parakeet TDT 0.6B v3 |
| Download | From Setup, a public file with a SHA-256 check (740 MB) | No public file. KInIT publishes only `.nemo` weights; the GGUF is converted by hand and travels with the setup guide (`Install-SlovakModel.cmd`) |
| Languages | Writes Slovak, Czech, English and the rest | Made for Slovak; English and other languages are not measured |

## Which model hears a meeting

The local model chosen in Setup (for example Ultra) is the default. Parakeet
Slovak takes its place only when its file is on the computer, and then:

| Meeting language setting | What happens |
|---|---|
| Detect automatically (empty) | The chosen model first hears a sample of each track: the whole track when it is 90 s or shorter, else three 30 s pieces spread over its speech (`SlovakRouting.SampleRanges`). If the sample reads as Slovak (`SlovakRouting.LooksSlovak`), Parakeet Slovak hears the whole meeting; otherwise the chosen model does. The check costs about 90 s of audio per track, about 3 % of a one-hour meeting. |
| Slovak (`sk`) | Parakeet Slovak hears every meeting, with no check, an English one too. |
| Any other language | The chosen model, with no check. |

There is no check, and no time spent on one, when:

- the Parakeet Slovak file is not on the computer;
- a cloud engine is in the plan (`auto` with a key, or a named cloud engine);
- somebody asked to re-transcribe one recording with a named engine;
- the chosen model already is Parakeet Slovak.

Each switch is one line in the recording's `transcribe.log` with its reason,
and the check's time is a `language` timing line there.

The Meeting language setting does not tell Parakeet which language it hears.
"Slovak" means Slovak and English, and two languages are never pinned
(`MeetingLanguages.Pin`), so Parakeet, Whisper, GigaAM and OpenAI get no
language and detect it themselves. Only AssemblyAI and Gemini are told the
expected languages. For Parakeet, therefore, **Detect automatically is the
right setting** when some meetings are in English: the Slovak ones still go to
Parakeet Slovak.

## How the two compare

There is no measurement of Parakeet Slovak against Parakeet Ultra on the same
recording. What exists:

**KInIT's model card** (WER %, lower is better; base Parakeet v3 in brackets;
the cards do not say how the text is normalized; full-size weights, not Q8_0):

| Test set | Parakeet Slovak | Base Parakeet v3 |
|---|---|---|
| Common Voice 24 (public) | 7.92 | 9.07 |
| KInIT internal (2/3 with added noise) | 6.62 | 24.32 |

The fine-tune gains a little on clean read speech and a great deal on noisy
speech. Ultra is a different model from base v3, and KInIT does not report it.

**Amanu's own runs** (`docs/roadmap-slack-summary.md`, steps 6 to 8, 2026-11-09).
Parakeet Slovak, Q8_0 on Vulkan, through the app's audio path, scored against a
Gemini silver reference (window 120-300 s):

| Recording | WER all (me, them) | Audio seconds per wall second |
|---|---|---|
| `2026.11.06-1021` | 29.6 % (47.9, 16.5) | 13 |
| `2026.11.06-1000` | 42.9 % (77.5, 26.1) | 13 |

It beat KInIT's Slovak Whisper (higher WER, 4 times slower) and Slovak Canary
(39.6 % and 48.1 %, a little slower), so it stayed the Slovak engine. Ultra was
not in these runs.

**Ultra on a Slovak meeting** (`amanu-gemini/compare/2026.11.05-1032`, a
57-minute Slovak call, run outside the app with `amanu_local.py`): Ultra
transcribed it in 454 s, 7.5 times real time, against 772 s for Canary 1B v2
(base). Its WER is not valid: the Gemini reference covered only part of the
call. Ultra and Canary differed in 28.6 % of their words. The transcript is
Slovak text, which is what the language check reads.

So the claim that Parakeet Slovak is better than Ultra on Slovak rests on
KInIT's noisy-speech result against base v3, not on a run of both models here.
To settle it, run both on `2026.11.06-1021` and `2026.11.06-1000` with the same
scorer as the table above.
