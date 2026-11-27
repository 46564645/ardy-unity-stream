# Architecture and Design Decisions

The streaming service exists because interactive motion generation has requirements
a research demo never faces: multiple characters at once, uninterrupted continuous
output, interruptions mid-motion, and a control surface simple enough for a game
engine to drive. Each piece of the design answers one of those.

## Sessions: isolated state, shared weights

Each character is a `Session` (`name:stream_port:ctrl_port:persona`) with its own
autoregressive history, output queue, and pacing clock. Model weights, the text
encoder, and the encoded persona embeddings are shared. Generation steps are
serialized on a single lock because the GPU is shared — at ~0.15 s per step with
each step yielding 2 s of motion (60 frames at 30 fps), even four sessions use
under 10% of the available generation capacity. The lock is never the bottleneck;
it exists so no session can starve another by flooding.

## Two control channels, because they differ in cadence

- **`P:<persona>` — baseline temperament.** Slow cadence (seconds to minutes between
  changes). Implemented as hot-swap of a pre-encoded text embedding. The personas
  are encoded once at startup because encoding costs seconds and you cannot pay that
  mid-show. Each persona carries a *prefix* (stable identity, prepended to every
  encoded text including free-text gestures) plus rotating paraphrase variants, so
  a long idle never freezes into one looping motion but never drifts out of character.
- **`T:<text>` — gestural intent.** Fast cadence, unpredictable timing, tied to
  speech. Implemented as *flush and replan*: the queued-but-unplayed frames are
  discarded, the new prompt embedding is spliced in with history context, and
  generation resumes immediately. This is why gesture latency is dominated by one
  diffusion step (~0.3 s) rather than whatever backlog existed.

The split matters most when they interact: an injected gesture should not permanently
hijack the character. After a `T:` intent plays out, the stream settles back onto the
active persona — the character nods *and remains itself*.

## Autoregressive memory is a tunable trade-off

`history_crop` controls how many frames of prior motion condition each step. The
official demo defaults to one token (4 frames): small memory adapts faster to new
instructions but can wobble; larger memory is smoother but sluggish at seams. We run
slightly above the demo default and validate by watching seams, not by measuring
loss. If your motions look twitchy at persona switches, this is the knob.

## Transport: TCP across the internet, UDP on the last mile

```
box ──TCP──▶ ssh -R tunnel ──TCP──▶ relay ──UDP──▶ Unity
```

- TCP across the tunnel because the tunnel *is* TCP and because a dropped motion
  frame must not become a reordered one — ARDY frames are consumed in order.
- UDP for the loopback last mile because it removes head-of-line blocking from the
  equation entirely, and because Unity-side receive loops for datagrams are trivially
  non-blocking. On loopback there is no loss to worry about.
- The relay is deliberately stupid: length-prefixed TCP datagrams in, raw datagrams
  out, no state, no reassembly logic beyond the frame boundary. It can restart in
  milliseconds and the stream re-heals — every layer of this system is designed to
  be restartable mid-show without a reset ritual.

## What the server does not do

- **No rendering, no retargeting.** The stream speaks SOMA joint rotations;
  everything rig-specific lives client-side in `MotionStreamReceiver`. One stream
  can drive a Daz character and a Mixamo character simultaneously.
- **No lips, no face.** Facial animation is a separate concern (we use LAM
  Audio2Expression driven by the TTS audio, merged in a blendshape arbiter client-side).
  Body and face pipelines deliberately share nothing but the clock.
- **No choreography engine.** When to gesture is a scheduling problem (see
  sync-patterns); what the service guarantees is only that an instruction accepted
  now becomes visible in ~1.1 s, every time.
