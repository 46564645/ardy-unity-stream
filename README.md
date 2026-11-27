# ardy-unity-stream

**Production-grade real-time text-driven motion streaming for Unity digital humans, built on NVIDIA [ARDY](https://github.com/nv-tlabs/ardy).**

ARDY is an autoregressive motion diffusion model (SIGGRAPH) that generates human motion interactively from free-text prompts. Out of the box it is a research demo: you type a prompt, watch a skeleton move in a visualizer. This repository is the engineering layer that turns it into a **continuous motion service** driving rigged characters inside a live Unity installation — the kind of system you need for digital humans, virtual hosts, and exhibition pieces.

It was built for *《间隙》 (The Gap)*, a Pepper's Ghost digital-human installation where two life-size avatars hold a real-time LLM-driven roundtable conversation with the audience — every gesture they make is generated live by ARDY, synchronized to synthesized speech within ±0.3 s.

## What you get

| Piece | What it does |
|---|---|
| `server/ardy_stream.py` | Multi-session motion streaming service: one GPU serves several characters, each with isolated autoregressive state, hot-swappable persona embeddings, and free-text gesture injection that flushes and replans mid-stream |
| `bridge/tcp_to_udp_relay.py` | Tiny bridge that adapts the stream for SSH-tunnel-friendly transport back to the machine running Unity |
| `unity/MotionStreamReceiver.cs` | Unity-side receiver: jitter-buffered packet timeline, SOMA-77 skeleton reconstruction, Mecanim muscle-space retargeting onto your own character (Daz, ReadyPlayerMe, Mixamo — any Humanoid rig) |
| `server/motion_prompts.example.json` | A battle-tested persona prompt library: IPC octant personality spaces mapped to ARDY prompt phrasing that actually produces readable body language |
| `docs/` | The engineering knowledge: architecture, measured latency budgets, retargeting pitfalls, deployment runbooks, and the sync patterns for aligning generated motion with TTS speech and lip-sync |

## Why this is not just a wrapper

The research demo hides three problems that only appear when you run this on stage, continuously, in front of an audience. This repo is mostly about solving them:

**1. Gestures must land on the sentence they belong to — measured, not guessed.**
A text instruction like "nods head once" travels a pipeline with a latency that is *constant but large*: flush+regeneration (~0.3 s) + network (~0.2 s) + jitter buffer (0.4 s) + seam crossfade (~0.2 s) ≈ **1.1 s** end-to-end. If you fire the instruction when the sentence starts playing, the gesture is always a second late; if you fire it a fixed 1.8–2.8 s early (the intuitive fix), it lands on the *previous* sentence and looks randomly wrong. The correct design is deterministic scheduling against the playback clock — see [docs/sync-patterns.md](docs/sync-patterns.md), which documents the full measured budget and the scheduling rules that hold gesture onset within ±0.3 s of voice onset.

**2. Continuous motion must survive interruptions gracefully.**
Speech-driven gesture is not a playlist — instructions arrive at unpredictable moments while the character is mid-motion. The service treats each `T:` instruction as a *replanning intent*: it flushes the autoregressive queue, splices the new prompt embedding in with history context, and crossfades at the seam, so a nod interrupts an idle sway without teleporting limbs. Persona switching (the character's baseline temperament) is a separate channel from gesture injection, because they have different cadences.

**3. Retargeting SOMA skeletons onto real rigs is a minefield.**
SOMA is right-handed, Unity is left-handed; Daz rigs have split twist bones and unmapped intermediates; SOMA has two neck bones where Mecanim has one; naïve per-bone copying produces reversed knees, floating arms, and characters fighting their own idle animation. `MotionStreamReceiver` sidesteps all of it by rebuilding a runtime SOMA skeleton and using Unity's `HumanPoseHandler` muscle space — the long version, with the failure modes we hit, is in [docs/retargeting-notes.md](docs/retargeting-notes.md).

## Architecture

```
            GPU box (e.g. one RTX 4090)                      Show PC
 ┌──────────────────────────────────┐          ┌─────────────────────────────┐
 │  ardy_stream.py                  │          │  tcp_to_udp_relay.py        │
 │   session A ── TCP 6009 ────────╮│  ssh -R  │   TCP 6009 → UDP 6008 ─┐    │
 │   session B ── TCP 6012 ────────╯│◄──tunnel─│   TCP 6012 → UDP 6009 ─┤    │
 │   ctrl  A 6011 / B 6014 ◄────────│◄──ssh -L─│                        │    │
 │   personas pre-encoded ×11       │          │  Unity                 │    │
 └──────────────────────────────────┘          │   MotionStreamReceiver ◄┘    │
        generation ~0.15 s/step                │   (jitter buf → HumanPose-  │
        ≈ 10× real-time per session            │    Handler muscle retarget) │
                                               └─────────────────────────────┘
```

- **Why TCP over an SSH reverse tunnel, then UDP locally?** The GPU box is a rented cloud instance behind NAT; the show PC is behind another NAT. TCP survives the tunnel; UDP is what you want on the loopback last mile (no head-of-line blocking for a real-time stream). The relay is 60 lines and stateless — restart it any time, the stream re-heals.
- **Why pre-encoded personas?** Encoding a text prompt with the LLM2Vec encoder costs seconds. Eleven personality baselines (IPC octants + idle + listening) are encoded once at startup; switching the character's temperament is then a control packet, not a reload.
- **Why one lock for generation steps?** Sessions share the GPU. Steps are ~0.15 s for 60 frames at 30 fps, i.e. 10× real-time — two sessions fit trivially on one 4090 with TTS co-hosted (~21.5 GB / 24 GB total).

## Quickstart

Prerequisites: a CUDA GPU box (≥ 24 GB recommended if you co-host TTS; ~16 GB for motion alone) and a Windows/Linux/macOS machine running Unity 2022.3+.

```bash
# 1. GPU box — install ARDY per nv-tlabs/ardy, then:
python ardy_stream.py --model soma --transport tcp \
  --session "a:6009:6011:idle" --session "b:6012:6014:idle" \
  --prompts motion_prompts.example.json
#    encoder loads in ~3 min; personas pre-encode; streams start

# 2. Show PC — tunnel + relay (or use bridge/start_local.ps1)
ssh -f -N -R 6009:127.0.0.1:6009 -R 6012:127.0.0.1:6012 \
    -L 6011:127.0.0.1:6011 -L 6014:127.0.0.1:6014 user@gpu-box
python tcp_to_udp_relay.py                                          # A: → UDP 6008
python tcp_to_udp_relay.py --listen 127.0.0.1:6012 --udp 127.0.0.1:6009  # B: → UDP 6009

# 3. Unity — drop MotionStreamReceiver.cs + the two JSONs into your project,
#    put the component on any Humanoid character, set port 6008, Play.
```

Then drive it live:

```bash
echo "T:nods head once" | nc 127.0.0.1 6011      # inject a gesture on character A
echo "P:NO"          | nc 127.0.0.1 6011          # switch A's baseline persona
```

Full setup (including checkpoint/encoder download notes and the clone-migration pitfalls we hit on cloud instances) is in [docs/deployment.md](docs/deployment.md).

## Repository layout

```
server/    GPU-side streaming service + persona library + ops scripts
bridge/    TCP→UDP relay + local launcher for the show PC
unity/     MotionStreamReceiver.cs + SOMA skeleton data (rest pose, bone map)
docs/      architecture · sync patterns (incl. the measured latency budget) · retargeting notes · deployment
```

## Citing and licenses

- Code in this repository is MIT-licensed (see [LICENSE](LICENSE)). If you use it in research or a publication, a link back is appreciated.
- ARDY itself is © NVIDIA Corporation — [nv-tlabs/ardy](https://github.com/nv-tlabs/ardy). Model checkpoints are distributed separately under the [NVIDIA Open Model License](https://www.nvidia.com/); this repository never bundles weights. Please cite the ARDY paper if you use the models.
- `unity/soma_rest_pose.json` / `soma_bone_map.json` are derived from the checkpoint assets' skeleton definition, redistributed here for convenience under the same terms.
- The persona prompt library uses the IPC (Interpersonal Circumplex) octant framing; phrasing follows the BONES-SEED annotation style ARDY was trained on.

## Status

Extracted from a working exhibition installation in November 2026. It is documented to portfolio depth and runnable as-is, but it is not a maintained framework: interfaces are the ones our installation needed, not a stable public API. Issues and PRs are welcome; response latency is best-effort. The one thing we deliberately did **not** include is project-specific content (character models, voice clones, scripts) — bring your own rig.
