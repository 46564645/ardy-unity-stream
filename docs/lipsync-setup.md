# Neural Lip-Sync Setup

Audio in, ARKit-52 blendshape frames out, exact from the first syllable.
This layer is model-agnostic — anything that turns wav into per-frame ARKit
weights behind the tiny HTTP contract works. The reference implementation uses
NVIDIA's LAM Audio2Expression.

## The contract (the only fixed part)

```
POST http://127.0.0.1:7860/a2e
Content-Type: audio/wav
<body: wav bytes>

200 OK
{
  "names": ["browDownLeft", ...52 ARKit channels...],
  "metadata": {"fps": 30.0, "frame_count": N},
  "frames": [{"weights": [0.001, ...52 floats...]}, ...]
}
```

`server/a2e/a2e_server.py` is a ~90-line FastAPI reference implementation around
LAM. Swap the model behind it freely — NVIDIA Audio2Face SDK, a custom-trained
model, a cloud endpoint proxied to localhost — the Unity side neither knows nor
cares, as long as the JSON shape holds.

## Setting up the reference service (LAM)

1. Get the LAM Audio2Expression codebase and weights:
   [github.com/aigc3d/LAM_Audio2Expression](https://github.com/aigc3d/LAM_Audio2Expression)
   (weights via HuggingFace — follow their README; honor the model license)
2. Place `a2e_server.py` at the repo root (it imports `engines`/`models` from LAM)
3. Python environment: `torch`, `torchaudio`, `librosa`, `soundfile`, `fastapi`,
   `uvicorn` plus LAM's own requirements. **Pin `transformers==4.36.x`** —
   5.x breaks the model's config loading.
4. GPU optional: measured CPU inference ≈ 0.5s for a 4-second clip — more than
   fast enough because of the prefetch design (see below). GPU makes it ~0.1s.
5. Run: `python a2e_server.py` → verify `curl http://127.0.0.1:7860/health`

## The timing design — read this before judging the mouth

The naive integration analyzes audio when playback starts. That costs the first
0.5-1s of every sentence to a volume-driven fallback mouth — and the first
syllables are exactly where the audience's eyes are. The result reads as
"lip-sync is off" even when the model is perfect.

**The fix is scheduling, not a better model:** analysis depends only on the
audio content, so run it early.

```
clip queued ──► lipSync.Prefetch(clip)      (typically 0.5-3s before playback)
                     │
      playback starts ──► lipSync.PlayForClip(clip, source)
                     │    frames already cached → exact from frame one
```

Measured on the reference installation: frame data ready 0.02-0.4s before
playback start on the overwhelming majority of clips. The volume-fallback period
is effectively eliminated in pipelined playback, and the service being serial
(serving one character at a time) is never visible because analysis overlaps
other clips' playback.

Fallback behavior when the service is down or slow: your volume-driven component
(whatever you wire in `m_FallbackDrivers`) owns the mouth — the face degrades
to "less accurate", never to "wrong".

## The mapping file — ARKit52 to your rig

`StreamingAssets/a2e/arkit_map.json` translates network output to your rig's
blendshape names:

- **ARKit-native rig** (ReadyPlayerMe etc.): copy `arkit_map.identity.json` as-is.
- **Anything else**: write the mapping — `arkit_map.daz-example.json` is a real
  one for a Daz FaceGen rig showing fan-out, grouping and debias.

Format:

```jsonc
{
  "jaw": {
    "shape": "jawOpen",          // the rig's jaw shape (or bone-morph)
    "gain": 1.0,
    "debias": true,              // subtract the clip's mean — see below
    "compensate": [              // extra channels folded into the jaw signal
      {"channel": "mouthLowerDownLeft",  "weight": 0.4},
      {"channel": "mouthLowerDownRight", "weight": 0.4}
    ]
  },
  "debias": ["mouthClose", "mouthRollLower", ...],
  "channels": [
    {"arkit": "jawOpen",       "shape": "jawOpen",        "group": "jaw"},
    {"arkit": "mouthSmileLeft","shape": "mouthSmileLeft", "group": "mouth"},
    {"arkit": "browInnerUp",   "shape": "browInnerUp",    "group": "brow"},
    {"arkit": "eyeBlinkLeft",  "shape": "eyeBlinkLeft",   "group": "eye"}
    // ... empty shape "" means: consume the channel but drive nothing
  ]
}
```

Two non-obvious entries:

- **`debias`**: some network outputs rest at nonzero values — the neutral mouth
  of the training data isn't your rig's neutral. Subtracting the per-clip mean
  recenters them. If your character's mouth looks slightly pursed when silent,
  the channel causing it belongs in this list.
- **`jaw.compensate`**: ARKit's `jawOpen` alone under-drives open vowels on many
  rigs; folding in the lower-lip channels at partial weight produces a fuller,
  more legible open mouth.

## Unity-side wiring

1. `A2eLipSyncSource` on the character root, `m_Renderer` = face mesh
2. Assign the character's `MorphArbiter` **explicitly** (see the warning in
   consistency.md about auto-discovery binding to disabled prefab arbiters)
3. `m_FallbackDrivers` — your volume-driven jaw/lip components, if any
4. Channel toggles: leave `DriveEyes` off if you run `EyeMotionController` —
   two owners of the eye channels will fight. The network's eye output is
   speech-correlated but not gaze-aware; procedural gaze wins.
5. Call `Prefetch` when queuing clips and `PlayForClip` at playback start.
