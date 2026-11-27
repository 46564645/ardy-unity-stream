# Sync Patterns: Aligning Generated Motion with Speech

This document is the engineering core of the repository. It explains how we keep
text-injected gestures, TTS speech, and lip-sync aligned within ±0.3 s of each other
in a system where every stage has seconds of latency — without training anything.

The patterns are implementation-independent. Our reference implementation is Unity +
ARDY + IndexTTS2 + LAM Audio2Expression, but the design applies to any
LLM → TTS → gesture-generation digital-human pipeline.

## 1. The problem

A conversational digital human is three independent generators glued together:

- an **LLM** writing lines (2–8 s per reply),
- a **TTS** synthesizing speech sentence by sentence (our IndexTTS2: 5–7 s per sentence
  on one 4090, serial — slower than playback),
- a **motion generator** producing body movement continuously, into which you inject
  gesture instructions (`T:nods head once`) at the moments you want them seen.

Naive wiring — "when sentence N starts playing, fire gesture N" — fails visibly.
Audiences read gesture–voice mismatches of even half a second as *wrong*, long before
they can articulate why.

## 2. Measure the budget first

The motion instruction path has a latency that is large but — crucially — **almost
constant**. Measured on our production chain (cloud GPU, SSH tunnel, Windows show PC):

| Segment | Cost | Why it's stable |
|---|---|---|
| Flush + replan + first generated frame | ~0.3 s | one diffusion step (~0.15 s/60-frame step) plus prompt splice; no queue buildup because steps are serialized on a lock |
| Network (cloud → SSH tunnel → show PC) | ~0.2 s | broadband jitter is ±50 ms at most |
| Jitter buffer in the receiver | 0.4 s | a fixed design constant — you choose it |
| Seam crossfade before the new motion is readable | ~0.2 s | blend time you also choose |
| **Total instruction→onset** | **≈ 1.1 s** | variance across a full show day: ±0.1 s |

Because the total is stable, you don't need prediction — you need a **schedule**.

## 3. The scheduling rules

Everything follows from one observation: **gesture onset must coincide with the onset
of the sentence it belongs to, and both must be placed on one clock.**

### Rule 1 — Continuous playback: fire exactly L seconds before sentence start

When sentence N is playing, the start time of sentence N+1 is known exactly
(clip end + inter-sentence gap). Fire gesture N+1 at `start(N+1) − L`, where L is
your measured budget (ours: 1.1 s). Not "about L" — a hardcoded generous lead
(1.8 s+) lands the gesture in the tail of the *previous* sentence, which reads worse
than late.

### Rule 2 — Starved or first sentences: fire immediately, hold the voice for L

Sometimes sentence N+1's audio isn't even ready when N ends (TTS is slower than
playback — a physical gap you cannot schedule away). The old behavior — fire the
gesture when the clip finally starts — makes the gesture L seconds late, always.

The fix exploits the fact that **a pause already exists**: when the clip arrives,
fire the gesture immediately and *hold voice onset for L seconds*. Gesture and voice
then land together, inside a pause that was going to happen anyway. The audience
reads a gesture blooming during a natural speaking pause as intentional rhythm.
Cost: nothing — the dead time is reused, not extended.

### Rule 3 — Never pre-trigger across speakers

Cross-speaker pre-triggering (firing the next speaker's first gesture while the
current one is still talking) was our worst regression: at any lead long enough to
matter, the gesture reads as the *current* speaker twitching inexplicably. Speaker
changes already carry a deliberate breathing gap (~1 s in our director) — use Rule 2
inside that gap instead.

### Rule 4 — Pipelined generation, gated playback

Scheduling only works if the assets exist early enough to schedule. Our roundtable
orchestrator therefore decouples generation from playback:

```
speaker A reply done (text)
   ├─→ start A playback ─────────────────────┐
   └─→ immediately start B's LLM+TTS ────────│─ hidden under A's playback
A's audio ends → floor passes → B starts  ←───┘  gap ≈ breathing pause only
```

Generation of the next turn hides inside playback of the current one; a floor-control
gate guarantees audio never overlaps. Measured effect: cross-speaker dead air dropped
from ~10 s (full LLM+TTS latency exposed at every handoff) to ~1.1 s (the intentional
breathing gap). The same applies within one speaker: synthesize sentence N+1 while N plays.

### Rule 5 — Prefetch anything that only depends on content, not timing

Lip-sync analysis (LAM A2E) maps a wav to blendshape frames and takes ~0.5 s per clip.
Fired at playback start, it leaves the first half-second of every sentence to a
volume-driven fallback — visibly wrong, exactly where the audience looks first.

But the analysis depends only on the audio content, so it can run the moment the clip
is *queued*, not when it starts. With a small prefetch cache keyed by clip, frames are
in place before the first syllable; measured readiness now coincides with playback
start within one frame in the common case. Same pattern applies to anything else
content-addressable in your pipeline.

## 4. What we tried that does not work (negative results, measured)

- **Concurrent TTS synthesis** on one saturated GPU: 3-way parallelism made each
  sentence 3–4× slower (compute-bound, near-OOM at 23/24 GB). Serialization is not the
  bottleneck; the autoregressive decode is.
- **Reducing beam search width** (`num_beams` 3→1): no measurable difference at small
  batch — the decode is memory-bandwidth/latency-bound, not beam-width-bound.
- **torch.compile**: the vendor only wraps the mel/vocoder stages; the dominant GPT
  autoregressive part is untouched.
- **Guessing leads generously** (1.8–2.8 s fixed prefire): produces the "randomly
  wrong" look — early gestures landing in the previous sentence, and inconsistent
  behavior between continuous and starved sentences.

The only remaining real fix for intra-speaker gaps (synthesis slower than playback)
is streaming TTS output — synthesize and play in chunks. We documented but did not
implement it; it is a half-day change on both server and client sides.

## 5. Gesture content selection: function keys, not free text

One more layer above timing: *what* gesture to fire. Letting the LLM write free-form
motion descriptions hallucinates actions the skeleton cannot do (hand-holding,
finger detail, locomotion through furniture). What worked:

- a **curated atom library**: communicative functions (affirm / deny / emphasize /
  question / depict / enumerate / yield …) × a few vetted ARDY phrasings each —
  vetted meaning: in-place, mid-amplitude, no finger dependency, no self-contact
- the LLM (a small cheap one is fine — we use Qwen-plus) picks **function keys**,
  given the sentence plus one line of conversational context ("Really?" as
  challenge vs. delight is undecidable without it)
- the final phrasing choice is deterministic code: cooldown-aware random rotation
  inside the function, spacing rules (expressive personas may gesture on adjacent
  sentences, reserved ones every other), density caps

A wrong function key reads as a slightly odd choice; a hallucinated free-text motion
reads as a broken puppet. Constraining the failure mode matters more than optimizing
the average case — a principle that shaped most decisions in this project.
