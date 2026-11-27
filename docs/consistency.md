# The Consistency Layer

> One emotional state, three bodies of evidence.

This is the architectural heart of the repository. The motion streaming and the
lip-sync are useful components on their own — but the reason the character reads
as *one person* rather than a pile of animated parts is the layer described here.

## The problem everyone has seen

Digital humans look fake in a specific, hard-to-name way. Watch closely and you
can usually decompose it:

- The voice sounds amused. The face is neutral. The body is doing a generic idle.
- Or worse: the face smiles while the voice is flat and the body shrinks inward.
- Or the smile arrives a second after the joke lands, because some pipeline
  stage finished late.

Every modality is driven by a different subsystem with a different latency and,
usually, a different opinion about what emotion is being expressed — or no
opinion at all. Most production systems wire it like this:

```
LLM ──► TTS ──► audio ──────────────► (voice emotion: whatever prosody fell out)
LLM ──► sentiment? ──► dropdown of canned facial expressions
LLM ──► animation library ──► (body: disconnected canned clips)
```

Three weakly-coupled decisions, three independent failure modes, zero guarantee
they ever agree. Even when each piece is good, the composite is uncanny because
**humans read cross-modal inconsistency instantly** — it is one of the strongest
social signals we are wired to detect.

## The alternative: decide once, fan out

The architecture here makes emotion an **explicit control signal with a single
point of origin**, resolved before anything reaches the audience:

```
LLM reply ──► hidden JSON block ──► {emotion: {surprised: 0.8, happy: 0.3}, action: ...}
                        │
                        ▼
              EmotionResolver (× personality gains)
                        │
          ┌─────────────┼──────────────────┐
          ▼             ▼                  ▼
   EmotionSpec    ExprParams          IBodyEmotionSink
   (8-dim vec,    (expr_smile: 0.6)   .SetSpeechEmotion(
    rate, pitch)        │               dominant, strength)
          │             ▼                  │
          ▼      AvatarParamApplier        ▼
   TTS engine    → MorphArbiter.      body persona /
   emo vector         Expression       motion style
          │             │                  │
          ▼             ▼                  ▼
      voice prosody   facial expr     body language
      ─────────────── same emotion, same moment ───────────────
```

The key properties:

**1. One decision point.** The LLM emits an 8-dimensional emotion vector inside
a hidden JSON block appended to its reply (see [hidden-json-protocol.md](hidden-json-protocol.md)).
Everything downstream derives from that vector. No subsystem invents its own
emotion.

**2. Personality is a gain stage, not a switch.** `EmotionResolver` multiplies
each dimension by the active personality's gain before fan-out. A 0.8 `happy`
from the LLM becomes 0.4 for a reserved character and 1.0 (capped) for an
outgoing one — so the *same utterance* produces a different smile, a different
voice, and a different body on a different character. Personality is continuous,
not a dropdown of canned moods.

**3. The vector shape is the TTS emotion shape.** `EmotionSpec` uses the same
8-dimension ordering as IndexTTS2's `emo_vec`, so the voice channel consumes the
vector essentially without translation. Simpler TTS engines (Azure etc.) consume
only the dominant key mapped to a style — degrading gracefully, never diverging.

**4. Rate follows emotion for free.** The resolver nudges speech rate per
dominant emotion (anger/surprise faster, sadness/melancholy slower, scaled by
intensity). This costs nothing — no extra model — and is one of the highest-value
consistency cues, because rate shifts are audible within a single reply as the
emotion changes.

**5. The body is a consumer, not an afterthought.** `PersonalityDriver` forwards
`(dominant, strength, restoreAfter)` to any component implementing
`IBodyEmotionSink`. In the reference pipeline that's the ARDY motion stream's
persona driver — the body's motion style shifts with the same emotion that
bends the voice. If you use a different body system (Animator, canned clips,
nothing), implement the interface or don't: face and voice still agree.

## The second half: arbitration

Consistency of *intent* is worthless if the modalities fight at the write point.
Four independent systems want to write the same facial blendshapes every frame:

| writer | cadence | lifetime |
|---|---|---|
| neural lip-sync | 30 fps, speech-position-indexed | per utterance |
| blink | brief pulses every few seconds | ~0.4s |
| emotional expression | attack-hold-release envelope | ~1.4s per emotion event |
| personality baseline / idle micro-motion | continuous | permanent |

If each writes `SkinnedMeshRenderer` directly, whichever writes last in a frame
wins. The visible symptoms: the mouth freezes during emotional peaks, or the
expression flashes for one frame and vanishes under the lip writer.

`MorphArbiter` is the single write point. Sources never touch the renderer —
they register desired weights on their own **channel**, and the arbiter merges
channels once per frame in `LateUpdate`:

```
final weight per blendshape = max(Lip, Blink, Expression, Idle)     (default mode)
```

Why max rather than additive: the channels are semantically *competing claims on
the same muscle*, not independent deformations. During a big genuine smile, the
ambient micro-motion on the mouth corners should be covered, not summed — the
smile already contains that information. When the smile releases, the
micro-motion is still there, still small, and the face never passes through a
dead frame. (Additive-clamp mode is available for rigs where channels are
anatomically disjoint.)

Two details that took real debugging to learn:

- **Expression decay vs. envelopes.** Transient expressions play an explicit
  attack-hold-release envelope (~1.4s) written every frame — they don't rely on
  the arbiter's passive decay. The decay knob exists for hand-written one-shot
  writes that nobody revokes. Pick one strategy per writer; mixing them produces
  double-decay artifacts.
- **One arbiter per character, mounted explicitly.** Auto-discovery walks up the
  hierarchy and can bind to a disabled legacy component inside a prefab — writes
  then land in a channel that never flushes, and the face is silently dead.
  This cost us an exhibition day; the warning log is still in the code.

## What the emotion vector actually looks like

A real example, mid-conversation — the LLM replies to a surprising statement:

```json
{
  "emotion": {"surprised": 0.75, "happy": 0.35, "calm": 0.2},
  "action": "raises eyebrows and leans back slightly"
}
```

After `EmotionResolver` with the `outgoing` profile (happy gain 1.3, surprised 1.2):

| channel | receives | visible/audible result |
|---|---|---|
| TTS vector | surprised 0.9 (capped 1.0×gain), happy 0.45 | voice prosody widens, pitch lifts |
| speech rate | ×1.05 baseline, +0.3×(0.9−0.3) surprised bias ≈ ×1.24 | the sentence comes out noticeably quickened |
| face | `expr_surprise` 0.64 peak + `expr_smile` at half weight | eyebrows up, eyes wide, a smile bleeding through |
| body | `SetSpeechEmotion("surprised", 0.9, …)` | motion persona shifts energetic; gesture "raises eyebrows and leans back" fires in sync |

One decision, four synchronized consequences. The audience never sees the
plumbing — they just read *a person who is surprised*.

## Design rules if you extend this

1. **Never let a second emotion source in.** Sentiment analysis of the text,
   prosody analysis of the audio, mood inference anywhere downstream — each one
   is a new inconsistency generator. If the LLM's emotion read is wrong, fix the
   prompt, don't add a competing guesser.
2. **Personality stays multiplicative.** Additive personality offsets would
   create emotions the LLM never expressed; gains only reshape what exists.
3. **New writers get a channel or share one deliberately.** The arbitration only
   works because no writer bypasses it. The most tempting bypass ("I'll just
   write this one blendshape directly, it's only for a frame") is how the mouth
   freeze bugs come back.
4. **Degrade toward neutral, never toward noise.** Every stage of this pipeline
   can fail independently — no personality file, no emotion in the JSON, no
   body sink, no lip service — and each failure mode is "that channel goes quiet",
   never "that channel improvises". A quiet channel is invisible; an improvising
   one is uncanny.
