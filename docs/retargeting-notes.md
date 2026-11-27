# Retargeting Notes: SOMA-77 → Unity Humanoid

How `MotionStreamReceiver` turns ARDY's SOMA skeleton output into motion on an
arbitrary rigged character — and the failure modes you will hit if you try to do it
the obvious way.

## The obvious way, and why it fails

The obvious way is to copy rotations bone-by-name onto your character. It produces,
in roughly this order:

1. **Reversed knees and elbows.** SOMA is right-handed (character's left = +X);
   Unity is left-handed (character's right = +X). Rotations need a reflection
   conjugate `(x,y,z,w) → (x,−y,−z,w)`. Miss it and every hinge axis is inverted.
2. **Pitch/roll inversion on characters that don't face +Z.** Even with the
   handedness fix, bone-space rotations are expressed against the character's root
   orientation. If your scene rotates the character 180° (ours faces the camera),
   you must cancel that too. Miss either correction and limbs mirror across the body.
3. **The character fights itself.** Daz G8.x rigs have split twist bones
   (`lShldrTwist`, `lForearmTwist`, `lThighTwist`) plus intermediate bones no
   standard mapping covers. Meanwhile the underlying Animator is still playing its
   idle clip. Per-bone overwrites and the Animator re-write different bones every
   frame in opposite directions — visible as constant shivering in the arms.
4. **A broken neck.** SOMA has two neck bones (`Neck1`, `Neck2`); Mecanim Humanoid
   has one. Concatenating rotations by hand is easy to get wrong in exactly the
   cases that matter (looking down while turning).

## The working design: rebuild the source skeleton, use muscle space

`MotionStreamReceiver` never writes your character's bones directly. Instead:

1. At startup it builds a **hidden 77-joint SOMA skeleton** in memory, in the exact
   rest pose of the checkpoint (`soma_rest_pose.json` — the model's own skeleton
   definition, so there is nothing to calibrate).
2. Incoming packets write global rotations onto that skeleton only.
3. Unity's `HumanPoseHandler` copies the pose into **Mecanim muscle space** of a
   synthetic humanoid avatar, and a second handler plays that muscle pose out onto
   your real character.

This delegates every hard problem to the part of Unity designed to solve them:
handedness, axis conventions, twist distribution, neck-bone merging, and bone-length
differences are all handled by the muscle-space abstraction. Twist bones stop being
your problem because Unity allocates twist across whatever bones the target rig has.

Practical consequences:

- **Any Humanoid rig works** — Daz G8.x, ReadyPlayerMe, Mixamo — with no per-rig
  correction tables. We drive two materially different Daz characters off the same
  stream.
- **Your Animator can keep running.** Muscle retargeting composes with the existing
  controller instead of fighting it; when the stream drops, the character simply
  reverts to its animated idle, and re-locks when packets return.
- **Optional calibration**: for best fidelity, supply a T-pose-calibrated `Avatar`
  asset on the component (`m_RetargetAvatar`). Without it, the retarget still works
  but proportion differences leak through slightly.

## Execution order matters

The component runs at `-100`, before lip-sync (jaw bone), eye control, arm-drop
relaxation, and any overlay gesture layer. Later layers must be able to win:
lip-sync owns the jaw, eye control owns the gaze, the stream owns everything else.
If you add your own overlays, give them positive execution orders and let them
write after the stream.

## Jitter, dropouts, seams

- The receiver keeps a **0.4 s playback buffer**: packets are stamped by the
  server and played out on a timeline, so network jitter does not reach the limbs.
  0.4 s is a deliberate trade — large enough to absorb tunnel spikes, small enough
  to fit inside the instruction latency budget (see sync-patterns).
- When the stream drops, the character **holds the last pose** rather than snapping
  to rest — a frozen body reads as a pause; a snapped body reads as a crash.
  Reconnection re-heals mid-stream without a state reset.
- Injected gestures replan the autoregressive stream server-side; the seam where
  old and new motion meet is crossfaded server-side too, so the client never has
  to blend two streams.

## Wire protocol (v1, little-endian)

```
u32 magic 'ARDY' | u8 ver=1 | u8 jointCount | u16 flags | u32 frameId | f32 timeSec
[flags&1] 3×f32 root position (meters, SOMA space, y-up, +z forward)
jointCount × { u8 somaIndex | 4×f32 quat(x,y,z,w) }   — GLOBAL rotations
```

`somaIndex` indexes the 77-joint somaskel table in BVH order (`soma_bone_map.json`
maps them to `HumanBodyBones`; joints the model doesn't produce are simply absent).
Packets are length-prefixed on TCP and one-packet-per-datagram on UDP.
