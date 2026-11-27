# Deployment Guide

End-to-end setup from blank machines. Two sides: the GPU box (cloud) and the show
PC (where Unity runs). Tested on AutoDL (4090/24 GB) + Windows 11 show PC, but
nothing here is platform-specific beyond the NVIDIA + CUDA requirement.

## 1. GPU box

### 1.1 Environment

```bash
conda create -n ardy python=3.11 -y
/root/miniconda3/envs/ardy/bin/pip install torch --index-url https://download.pytorch.org/whl/cu126
```

### 1.2 ARDY

```bash
cd /root/autodl-tmp        # any large data disk
git clone https://github.com/nv-tlabs/ardy.git
# follow the repo README for pip deps; if the motion_correction C++
# extension fails to build, skip it — lazy loading means this service never imports it
```

- Checkpoint **ARDY-SOMA-RP-30FPS-Horizon60** downloads automatically from
  Hugging Face on first use (`CHECKPOINTS_DIR`). On hosts in China set
  `HF_ENDPOINT=https://hf-mirror.com` first.
- The text encoder needs local copies of `Meta-Llama-3-8B-Instruct` and the
  LLM2Vec `mntp` + `supervised` adapters (gated HF repos — accept the licenses with
  your HF account first). Layout expected by `start_motion.sh`:

```
models/Meta-Llama-3-8B-Instruct/             full weights + tokenizer
models/enc/McGill-NLP/LLM2Vec-Meta-Llama-3-8B-Instruct-mntp/
                                             weights (symlinked to the Llama copy)
                                             + config.json + tokenizer files
```

### 1.3 The streaming service

Copy `server/ardy_stream.py`, `server/start_motion.sh`, `server/persona.sh` and a
prompts file onto the box (`/root/autodl-tmp/` here), then:

```bash
bash start_motion.sh idle     # encoder ~3 min, then STREAMING on TCP 6009/6012
bash persona.sh NO 6010       # live-switch session A's persona
```

Reference numbers on one 4090: ~0.15 s per 60-frame generation step per session
(~10× real-time); two sessions + IndexTTS2 co-hosted fit in ~21.5/24 GB.

## 2. Show PC

### 2.1 Tunnel + relay

```bash
# key-based ssh alias recommended; adjust host
ssh -f -N -R 6009:127.0.0.1:6009 -R 6012:127.0.0.1:6012 \
    -L 6011:127.0.0.1:6011 -L 6014:127.0.0.1:6014 user@gpu-box

python bridge/tcp_to_udp_relay.py                                       # A: → UDP 6008
python bridge/tcp_to_udp_relay.py --listen 127.0.0.1:6012 --udp 127.0.0.1:6009   # B
```

Ports at a glance:

| port | direction | purpose |
|---|---|---|
| 6009/6012 TCP | box → PC | motion streams (via ssh -R, relayed to UDP 6008/6009) |
| 6011/6014 TCP | PC → box | control channels (`P:<persona>` / `T:<text>` line protocol) |
| 6008/6009 UDP | loopback | Unity receivers, one per character |

### 2.2 Unity

1. Copy `unity/MotionStreamReceiver.cs` into `Assets/` and the two JSONs
   (`soma_rest_pose.json`, `soma_bone_map.json`) into `Assets/StreamingAssets/`.
2. Add the component to any character with a Humanoid `Animator`. Set the port
   (6008 for A, 6009 for B).
3. Optional but recommended: bake a T-pose-calibrated `Avatar` for the rig and
   assign it to the component's retarget slot.
4. Play. The character should idle within seconds (the service streams its default
   persona immediately). If it doesn't move, check the relay log first — packets
   should be counting up continuously.

## 3. Cloud-clone migration pitfalls (we hit all of these)

Moving between cloned cloud instances is the normal way to upgrade GPUs or regions.
The data disk survives; these things don't:

- **Symlinks die in cloning** — the LLM2Vec encoder dir keeps Llama weights as
  symlinks, and clones copy the link, not the target. `start_motion.sh` self-heals
  the weight links at startup.
- **Tokenizer files can vanish entirely** — if the encoder fails with
  "you need sentencepiece or tiktoken", don't reinstall anything: check whether
  `tokenizer.json / tokenizer_config.json / special_tokens_map.json / config.json`
  exist in the mntp dir. If missing, re-download those four small files from the
  model's HF repo (hf-mirror works).
- **Virtualenvs don't migrate** if their base interpreter lived on the system disk.
  Re-create envs on the new box; the data disk only carries your own files.
- **Reference audio / voices folders can be silently empty after cloning.** If your
  pipeline uses voice clones, keep copies outside the cloud entirely — this is the
  one loss that is not re-downloadable.

## 4. Daily runbook

```
1. box:  bash start_motion.sh idle        # ~3 min encoder load
2. PC:   ssh tunnel + two relays          # seconds
3. PC:   Unity → Play
4. verify: relay log counting up; character idling; T:/P: control roundtrip
```

If the character freezes mid-show: relay log first, then tunnel liveness, then
`motion.log` on the box. The chain re-heals at every layer — restart whatever is
dead in any order.
