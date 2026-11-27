# embodied-human

**One emotional state, three bodies of evidence — a consistency layer for real-time digital humans in Unity, plus the production pipeline that serves it.**

Digital humans look fake in a way everyone recognizes and few can name. Decompose it and it's almost always the same thing: **the voice sounds amused, the face is neutral, and the body is doing a generic idle** — three weakly-coupled subsystems with three independent opinions (or no opinion) about what emotion is being expressed. Humans read cross-modal inconsistency instantly; it's one of the strongest social signals we're wired to detect.

This repository implements the alternative: emotion is an **explicit control signal decided once per utterance and fanned out** — the same 8-dimensional vector drives TTS prosody, facial expression, and body language simultaneously, with an arbitration layer that keeps generated, procedural, and hand-authored animation from ever fighting each other.

Built for *《间隙》 (The Gap)*, a Pepper's Ghost installation where two life-size avatars hold real-time LLM-driven conversations with exhibition audiences — every voice inflection, facial expression, and gesture generated live, synchronized within ±0.3 s, on stage, continuously, for hours.

## The architecture in one picture

```
LLM reply ──► hidden JSON block ──► {emotion: {surprised: .8, happy: .3}, action: ...}
                        │
                        ▼
              EmotionResolver × personality gains     ← one decision point
                        │
          ┌─────────────┼──────────────────┐
          ▼             ▼                  ▼
      voice         face               body
   EmotionSpec   ExprParams →      IBodyEmotionSink
   → TTS emo     MorphArbiter      → motion persona
     vector      .Expression         (ARDY stream)
                        ▲
   lip-sync / blink / micro-motion / idle baseline
   all write through MorphArbiter channels — never the mesh
```

Read the deep dive: **[docs/consistency.md](docs/consistency.md)** — including why personality is a gain stage rather than a mood dropdown, why channels compose by max rather than sum, and the failure modes that taught us.

## What's in the box

### The consistency layer — `unity/consistency/`
The soul of the repo. Pure C# at its core, testable outside Unity.

| piece | what it does |
|---|---|
| `EmotionSpec` | The shared currency: 8-dim emotion vector + rate + pitch, in IndexTTS2's `emo_vec` ordering — consumed by voice, face and body alike |
| `EmotionResolver` | Emotion × personality resolution: per-dimension gains, dominant+runner-up expression blending, emotion-driven speech-rate bias |
| `HiddenJsonProtocol` + `ParamPayload` | The wire format for LLM emotional intent + paranoid defensive parsing (LLMs mangle JSON in exactly five ways; all five are handled) |
| `PersonalityConfig` + `PersonalityDriver` | Hot-reloadable personality profiles: baseline expressions, emotion gains, voice habits. The same sentence becomes a different person |
| `IBodyEmotionSink` | The body channel interface — one method between your motion system and emotional consistency |

### The expression layer — `unity/expression/`

| piece | what it does |
|---|---|
| `MorphArbiter` | **The single write point for all facial blendshapes.** Lip/blink/expression/idle channels merged once per frame — the end of mouth-freezes-during-smile bugs |
| `AvatarParamApplier` + `ParamManifest` | Rig-independence muscle: semantic params (`expr_smile`) map to whatever they mean on *your* rig — blendshape fan-out recipes, bones, materials, even lights and camera. Transient expression envelopes, cross-character expression claiming, sparse lerp transitions |
| `BlinkController` / `FaceMicroMotionController` / `EyeMotionController` | The ambient layer that makes a resting face alive: procedural blinks, subtle random facial pulses, and physiologically-modeled eye motion (tremor, drift, saccades with undershoot+correction, occasional zoning out) |

### The lip-sync layer — `unity/lipsync/` + `server/a2e/`
Neural audio→ARKit52 lip-sync with the timing insight that matters more than the model: **analysis depends only on the audio, so run it when the clip is queued, not when it plays** — the first syllable is exact instead of a second of volume-driven flapping. Includes the FastAPI reference server (LAM Audio2Expression), an identity map for ARKit-native rigs, and a real Daz mapping example. See [docs/lipsync-setup.md](docs/lipsync-setup.md).

### The body layer — `server/` + `bridge/` + `unity/motion/`
Production-grade real-time text-driven motion streaming on NVIDIA [ARDY](https://github.com/nv-tlabs/ardy): multi-session continuous motion service, persona hot-switching, gesture injection that flushes and replans mid-stream, jitter-buffered muscle-space retargeting onto any Humanoid rig. The full engineering story — measured latency budgets, retargeting minefields, deterministic gesture scheduling — lives in [docs/architecture.md](docs/architecture.md), [docs/sync-patterns.md](docs/sync-patterns.md), and [docs/retargeting-notes.md](docs/retargeting-notes.md).

## Why "consistency" beats "quality"

Every individual component here has a better-funded competitor somewhere. The reason the composite works is upstream of all of them:

1. **One emotion source, ever.** No sentiment analysis of the text, no prosody inference downstream — each would be a new inconsistency generator. If the LLM's read is wrong, fix the prompt.
2. **Personality is multiplicative.** Gains reshape the LLM's vector before fan-out; they never invent emotion. A reserved character receiving `happy: 0.8` expresses `0.4` — in voice, face *and* body at once.
3. **Degrade toward neutral, never toward noise.** Every stage can fail independently — no personality file, no lip service, no body sink — and each failure is "that channel goes quiet", never "that channel improvises". A quiet channel is invisible; an improvising one is uncanny.
4. **Measured, not guessed.** Gesture onset within ±0.3 s of voice onset comes from a decomposed latency budget (0.3 flush + 0.2 network + 0.4 jitter + 0.2 seam), not a magic constant. Same for lip-sync prefetch. The docs publish the numbers including the wrong paths we measured and abandoned.

## Quickstart

The layers compose but don't require each other — take what you need:

**Face only** (smallest useful subset): copy `unity/expression/` + `unity/consistency/`, mount `MorphArbiter` + `AvatarParamApplier` + `BlinkController` + `FaceMicroMotionController` on any blendshaped humanoid, write a manifest. An afternoon. → [docs/integration-guide.md](docs/integration-guide.md)

**Add lip-sync**: run `server/a2e/a2e_server.py` against a LAM install, copy `unity/lipsync/`, point at the identity map (ARKit rigs) or write your own mapping. → [docs/lipsync-setup.md](docs/lipsync-setup.md)

**Add generative body motion**: the ARDY streaming server on a CUDA box, relay on the show PC, `MotionStreamReceiver` on your character.

```bash
# GPU box:
python server/ardy_stream.py --model soma --transport tcp \
  --session "a:6009:6011:idle" --prompts server/motion_prompts.example.json
# Show PC:
python bridge/tcp_to_udp_relay.py
# Drive it live:
echo "T:nods head once" | nc 127.0.0.1 6011
```

→ [docs/deployment.md](docs/deployment.md)

**Wire the consistency fan-out**: twenty lines in your dialogue layer — see the copy-paste block in [docs/integration-guide.md](docs/integration-guide.md#4-wiring-the-fan-out-your-app-layer).

## Repository layout

```
unity/
  consistency/   emotion resolution, personality, hidden-JSON protocol (+ example data)
  expression/    morph arbitration, param applier, ambient face motion
  lipsync/       neural lip-sync source + ARKit mapping (+ identity & Daz example maps)
  motion/        motion stream receiver + SOMA skeleton data
server/
  ardy_stream.py + persona library     generative body motion service
  a2e/a2e_server.py                    audio→ARKit52 lip-sync service
bridge/          TCP→UDP relay + local launcher
docs/
  consistency.md            ★ the architectural heart — start here
  integration-guide.md      assembly order, manifest authoring, verification checklist
  hidden-json-protocol.md   the LLM emotion wire format + defensive parsing
  lipsync-setup.md          lip service setup + the prefetch timing design
  architecture.md           body streaming design decisions
  sync-patterns.md          measured latency budgets + deterministic scheduling
  retargeting-notes.md      SOMA→Unity minefield documentation
  deployment.md             blank-environment runbooks
```

## Citing and licenses

- Code here is MIT (see [LICENSE](LICENSE)). A link back is appreciated if it ends up in research or a publication.
- ARDY is © NVIDIA Corporation — [nv-tlabs/ardy](https://github.com/nv-tlabs/ardy); checkpoints under the NVIDIA Open Model License, never bundled here. Cite the paper if you use the models.
- LAM Audio2Expression is © its authors — [aigc3d/LAM_Audio2Expression](https://github.com/aigc3d/LAM_Audio2Expression); same deal: weights and their license live there, not here.
- `unity/motion/soma_rest_pose.json` / `soma_bone_map.json` derive from ARDY checkpoint skeleton definitions, redistributed under the same terms.

## Status

Extracted from a working exhibition installation, November 2026. Documented to portfolio depth and runnable as-is — but it is a reference implementation, not a maintained framework: the interfaces are the ones the installation needed. The one thing deliberately absent is project-specific content — character models, voice clones, exhibition scripts. Bring your own rig; the consistency comes with.
