# Integration Guide: Assembling a Character

The order of operations that works. Total time for a rigged humanoid with
blendshapes: an afternoon, most of it authoring your param manifest.

## 0. Requirements

- Unity 2021.3+ (developed on 2022.3 LTS)
- Package: `com.unity.nuget.newtonsoft-json` (Unity registry — install first)
- A rigged humanoid with facial blendshapes. Works with ARKit-standard naming
  (ReadyPlayerMe, iPhone-capture-ready rigs) out of the box; anything else needs
  a mapping file, which is normal — the Daz example shows a real one.
- Optional, for neural lip-sync: a local GPU or CPU that can run the
  Audio2Expression-style service (see [lipsync-setup.md](lipsync-setup.md))
- Optional, for generative body motion: the ARDY streaming server
  (see [deployment.md](deployment.md))

## 1. Copy the layers in

```
unity/consistency/  →  Assets/EmbodiedHuman/Consistency/
unity/expression/   →  Assets/EmbodiedHuman/Expression/
unity/lipsync/      →  Assets/EmbodiedHuman/LipSync/      (optional)
unity/motion/       →  Assets/EmbodiedHuman/Motion/       (optional)
```

Data files go to StreamingAssets — they are runtime-hot-reloadable by design:

```
unity/consistency/data/personality.example.json   → StreamingAssets/personality.json
unity/consistency/data/emotion_map.example.json   → StreamingAssets/emotion_map.json
unity/expression/data/param_manifest.daz-example  → reference only — write YOURS as
                                                    StreamingAssets/param_manifest.json
unity/lipsync/data/arkit_map.identity.json        → StreamingAssets/a2e/arkit_map.json
                                                    (for ARKit-native rigs)
```

## 2. Component assembly per character

On the character **root**:

```
MorphArbiter              (one per character — mount explicitly, don't rely on auto-discovery)
AvatarParamApplier        (manifest file + actor id)
PersonalityDriver         (personality profile id)
BlinkController           (if eyelids are blendshapes)
FaceMicroMotionController (tune m_MorphPatterns to your rig's naming)
EyeMotionController       (if the rig has eye bones)
A2eLipSyncSource          (optional; needs the service)
MotionStreamReceiver      (optional; needs the motion server)
```

The one wiring rule: **everything that writes blendshapes goes through the
arbiter**. If you add your own writer (a cutscene system, a look-at-smile
trigger), use `MorphArbiter.SetWeight` on a channel — never
`renderer.SetBlendShapeWeight` directly.

## 3. Authoring your param manifest — the real work

`param_manifest.json` is the rig-independence layer: it maps semantic parameter
ids to whatever they physically mean on your character. Open
`param_manifest.daz-example.json` beside a text editor and write yours:

```jsonc
{
  "version": 3,
  "avatar": "my-character",
  "parameters": [
    {
      "id": "expr_smile",            // ids starting expr_ are transient emotions
      "type": "blendshape",          //   (attack-hold-release envelope)
      "range": [0, 1],
      "default": 0,
      "maxDelta": 1,
      "targets": [
        // ARKit-native rigs: mouthSmileLeft/Right.
        // Daz/others: whatever the smile shapes are called. Fan-out is fine —
        // one param can write many shapes at different weights.
        {"morph": "mouthSmileLeft",  "weight": 1.0},
        {"morph": "mouthSmileRight", "weight": 1.0},
        {"morph": "cheekSquintLeft", "weight": 0.4},   // a real smile involves the cheeks
        {"morph": "cheekSquintRight","weight": 0.4}
      ]
    },
    {
      "id": "brow_raise",
      "type": "blendshape",          // non-expr ids are persistent controls:
      "targets": [{"morph": "browInnerUp"}]   //   they lerp and stay
    }
  ]
}
```

What makes a good manifest — learned the hard way:

- **Expressions are fan-out recipes, not single shapes.** A smile that only
  writes `mouthSmile` reads as a ventriloquist dummy. Real expressions involve
  cheeks, eyes, brows at partial weights. Budget an hour per core expression
  with the character on screen.
- **`maxDelta` is the identity guard.** It clamps how far any write can push a
  param from its default — the character emotes but always stays recognizably
  itself. Start at 0.5-0.7 for strong expressions, tighten if the face creases.
- **`actors` is for multi-character casts.** Params listing actors only apply on
  those characters — use it when one character should never show contempt, or
  when an expression exists on only one rig.
- The example file's `bone`, `material`, `light`, `camera` types show the
  non-facial targets — yes, the same consistency pipeline can dim the lights or
  lean the camera with the emotion. Use sparingly; it's strong seasoning.

The emotion map then binds `EmotionSpec` keys to your expr ids — note the
`variants` arrays: several near-equivalent expressions per emotion, rotated by a
variation counter, because a face that smiles the *identical* smile forty times
in a conversation reads as mechanical. Small variety, same meaning.

## 4. Wiring the fan-out (your app layer)

The consistency layer has no opinions about your conversation loop. The minimal
glue in your chat/dialogue code:

```csharp
// 1. LLM reply arrives (streamed or whole)
string raw = llmReply;

// 2. Split display text from control block
string display, json, err;
HiddenJsonProtocol.TryExtract(raw, out display, out json, out err);

// 3. Parse payload against the manifest (validation + clamping)
ParamPayload payload;
ParamPayload.TryParse(json, applier.Manifest, out payload, out err);

// 4. Resolve once — this is the consistency decision point
EmotionResolver.Result intent = personalityDriver.Resolve(payload);

// 5. Fan out
//    voice: hand intent.Tts (vector + rate + pitch) to your TTS adapter
tts.Synthesize(display, voice, intent.Tts);
//    face: explicit params first, then emotion-resolved (explicit wins)
applier.Apply(payload.Params);
applier.Apply(intent.ExprParams);
//    baseline fade + body channel
personalityDriver.OnSpeechStart(intent, speechSeconds);
//    gesture: intent.Action goes to your motion layer

// 6. Lip-sync with prefetch (if using): when the clip is QUEUED, not when it plays
lipSync.Prefetch(clip);
//    ... later, when playback starts:
lipSync.PlayForClip(clip, audioSource);
```

## 5. Verification checklist

Test each layer independently before testing them together — compositional
systems debug badly end-to-end:

- [ ] `applier.Apply("expr_smile", 0.8f)` in a test script → face smiles, releases in ~1.4s
- [ ] Personality baseline visible at idle; fades during emotional speech; returns after
- [ ] Micro-motion visible on a silent resting face within 10s of watching
- [ ] Blink never freezes mid-close during emotional peaks (arbiter doing its job)
- [ ] Lip-sync: first syllable of every sentence is already accurate (prefetch working)
- [ ] The drop log (`payload.Dropped`) is empty or rare in real conversation
- [ ] Same sentence, two personalities → visibly different voice/face. **This is the consistency test.**

## 6. Degradation map — what fails how

Every optional piece fails quiet, never loud:

| missing piece | result |
|---|---|
| no personality.json | neutral profile, no baseline — face still emotes per-sentence |
| no emotion in LLM output | flat voice/face but coherent — prompt issue, check Dropped |
| no A2E service | volume-fallback mouth or still mouth — never wrong shapes |
| no body sink (IBodyEmotionSink) | body just runs its default behavior |
| no MorphArbiter | one is auto-added at runtime with a warning — but mount it yourself |
