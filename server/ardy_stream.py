# ardy_stream.py — ARDY real-time motion -> ARDYv1 packets for Unity MotionStreamReceiver.
#
# Runs on the GPU box. Each Session (one per character) keeps its own
# autoregressive history; each step produces gen_horizon_len new frames which
# are paced out at the model's fps. Persona switching = hot-swap of a
# pre-encoded text embedding. Model weights and text embeddings are shared
# across sessions; generation steps are serialized on one lock.
#
#   usage: python ardy_stream.py [--model soma] [--port 6008] [--prompts motion_prompts.json]
#            [--session a:6009:6011] [--session b:6012:6014]
#
#   --session NAME:STREAM_PORT:CTRL_TCP_PORT[:PERSONA] (repeatable).
#   STREAM_PORT = TCP target on UNITY_HOST (reached via ssh -R backhaul);
#   CTRL_TCP_PORT = line-based TCP control ('P:<persona>' / 'T:<text>' per line);
#   UDP ctrl auto-binds STREAM_PORT+1. Without --session a single 'a' session
#   is built from --port/--ctrl-tcp-port/--persona (legacy mode).
#
# Protocol (little-endian, must match MotionStreamReceiver):
#   u32 'ARDY' | u8 ver=1 | u8 jointCount | u16 flags | u32 frameId | f32 timeSec
#   [flags&1] 3xf32 root position (meters, SOMA space)
#   jointCount x { u8 somaIndex | 4xf32 quat(x,y,z,w) }   — GLOBAL rotations
#
# somaIndex table = somaskel77 joint names (BVH order). We map the model skeleton's
# joint names onto it; joints the skeleton lacks are simply not sent.

import argparse
import json
import math
import os
import socket
import struct
import sys
import threading
import time

import numpy as np
import torch

# somaskel77 joint names — index MUST equal MotionStreamReceiver.Somaskel77Names
SOMASKEL77 = [
    "Root","Hips","Spine1","Spine2","Chest","Neck1","Neck2","Head",
    "HeadEnd","Jaw","LeftEye","RightEye",
    "LeftShoulder","LeftArm","LeftForeArm","LeftHand",
    "LeftHandThumb1","LeftHandThumb2","LeftHandThumb3","LeftHandThumbEnd",
    "LeftHandIndex1","LeftHandIndex2","LeftHandIndex3","LeftHandIndex4","LeftHandIndexEnd",
    "LeftHandMiddle1","LeftHandMiddle2","LeftHandMiddle3","LeftHandMiddle4","LeftHandMiddleEnd",
    "LeftHandRing1","LeftHandRing2","LeftHandRing3","LeftHandRing4","LeftHandRingEnd",
    "LeftHandPinky1","LeftHandPinky2","LeftHandPinky3","LeftHandPinky4","LeftHandPinkyEnd",
    "RightShoulder","RightArm","RightForeArm","RightHand",
    "RightHandThumb1","RightHandThumb2","RightHandThumb3","RightHandThumbEnd",
    "RightHandIndex1","RightHandIndex2","RightHandIndex3","RightHandIndex4","RightHandIndexEnd",
    "RightHandMiddle1","RightHandMiddle2","RightHandMiddle3","RightHandMiddle4","RightHandMiddleEnd",
    "RightHandRing1","RightHandRing2","RightHandRing3","RightHandRing4","RightHandRingEnd",
    "RightHandPinky1","RightHandPinky2","RightHandPinky3","RightHandPinky4","RightHandPinkyEnd",
    "LeftLeg","LeftShin","LeftFoot","LeftToeBase","LeftToeEnd",
    "RightLeg","RightShin","RightFoot","RightToeBase","RightToeEnd",
]
SOMA_IDX = {n: i for i, n in enumerate(SOMASKEL77)}

# 每步尾部丢弃帧数：卷积解码器右边界会把最后几帧拉坏，官方 demo 用 replan 阈值 4 丢弃它们。
BOUNDARY_DROP = 4
# 段间接缝过渡帧数：新段首帧与上一段末帧的差值在这里衰减到 0（inertialization）。
SEAM_FRAMES = 8
# 换句（清历史重生成）时的过渡更长：新旧姿态差得多，8 帧会像"抽搐"，20 帧≈0.67s 更像"换姿势"。
SEAM_FRAMES_VARIANT = 20

UNITY_HOST = os.environ.get("UNITY_HOST", "127.0.0.1")   # set to the exhibit PC's LAN IP


def _qmul(a, b):
    """Hamilton product for (x,y,z,w) quats broadcast over leading dims."""
    ax, ay, az, aw = a[..., 0], a[..., 1], a[..., 2], a[..., 3]
    bx, by, bz, bw = b[..., 0], b[..., 1], b[..., 2], b[..., 3]
    out = np.empty_like(a)
    out[..., 0] = aw * bx + ax * bw + ay * bz - az * by
    out[..., 1] = aw * by - ax * bz + ay * bw + az * bx
    out[..., 2] = aw * bz + ax * by - ay * bx + az * bw
    out[..., 3] = aw * bw - ax * bx - ay * by - az * bz
    return out


def _qinv(a):
    return np.concatenate([-a[..., :3], a[..., 3:]], axis=-1)


def _qnlerp(a, b, t):
    """Normalized lerp; sign-aligned, adequate for the small seam offsets."""
    d = np.sum(a * b, -1, keepdims=True)
    b = np.where(d < 0, -b, b)
    q = (1.0 - t) * a + t * b
    n = np.linalg.norm(q, axis=-1, keepdims=True)
    return q / np.maximum(n, 1e-8)


def rotmats_to_quat(mats):
    """[T,J,3,3] rotation matrices -> [T,J,4] quats (x,y,z,w), Shepperd's method."""
    T, J = mats.shape[0], mats.shape[1]
    q = np.zeros((T, J, 4), dtype=np.float32)
    m00, m01, m02 = mats[..., 0, 0], mats[..., 0, 1], mats[..., 0, 2]
    m10, m11, m12 = mats[..., 1, 0], mats[..., 1, 1], mats[..., 1, 2]
    m20, m21, m22 = mats[..., 2, 0], mats[..., 2, 1], mats[..., 2, 2]
    tr = m00 + m11 + m22
    # four branches
    c1 = tr > 0
    S = np.sqrt(np.maximum(tr + 1.0, 1e-8)) * 2
    q[..., 3] = np.where(c1, 0.25 * S, q[..., 3])
    q[..., 0] = np.where(c1, (m21 - m12) / S, q[..., 0])
    q[..., 1] = np.where(c1, (m02 - m20) / S, q[..., 1])
    q[..., 2] = np.where(c1, (m10 - m01) / S, q[..., 2])
    c2 = (~c1) & (m00 > m11) & (m00 > m22)
    S = np.sqrt(np.maximum(1.0 + m00 - m11 - m22, 1e-8)) * 2
    q[..., 3] = np.where(c2, (m21 - m12) / S, q[..., 3])
    q[..., 0] = np.where(c2, 0.25 * S, q[..., 0])
    q[..., 1] = np.where(c2, (m01 + m10) / S, q[..., 1])
    q[..., 2] = np.where(c2, (m02 + m20) / S, q[..., 2])
    c3 = (~c1) & (~c2) & (m11 > m22)
    S = np.sqrt(np.maximum(1.0 + m11 - m00 - m22, 1e-8)) * 2
    q[..., 3] = np.where(c3, (m02 - m20) / S, q[..., 3])
    q[..., 0] = np.where(c3, (m01 + m10) / S, q[..., 0])
    q[..., 1] = np.where(c3, 0.25 * S, q[..., 1])
    q[..., 2] = np.where(c3, (m12 + m21) / S, q[..., 2])
    c4 = (~c1) & (~c2) & (~c3)
    S = np.sqrt(np.maximum(1.0 + m22 - m00 - m11, 1e-8)) * 2
    q[..., 3] = np.where(c4, (m10 - m01) / S, q[..., 3])
    q[..., 0] = np.where(c4, (m02 + m20) / S, q[..., 0])
    q[..., 1] = np.where(c4, (m12 + m21) / S, q[..., 1])
    q[..., 2] = np.where(c4, 0.25 * S, q[..., 2])
    # normalize
    n = np.linalg.norm(q, axis=-1, keepdims=True)
    return q / np.maximum(n, 1e-8)


def pack_frame(fid, t, quats, joint_order, root_pos=None):
    """quats [J,4] in model skeleton order; joint_order = somaIndex per J (or -1)."""
    body = bytearray()
    flags = 1 if root_pos is not None else 0
    n = int((joint_order >= 0).sum())
    body += struct.pack("<4sBBHIf", b"ARDY", 1, n, flags, fid & 0xFFFFFFFF, t)
    if root_pos is not None:
        body += struct.pack("<3f", *root_pos)
    for j in range(quats.shape[0]):
        si = joint_order[j]
        if si < 0:
            continue
        x, y, z, w = quats[j]
        body += struct.pack("<B4f", si, x, y, z, w)
    return bytes(body)


class Session:
    """One character's generation/send state.

    Model weights and pre-encoded text embeddings are shared through the
    Streamer; everything persona/motion/IO related lives here so multiple
    characters can stream independently — each with its own autoregressive
    history, send queue, pacing, control port and output target.
    """

    def __init__(self, st, name, stream_port, ctrl_tcp_port, persona):
        self.st = st
        self.name = name
        self.args = st.args
        self.device = st.device
        self.initial_persona = persona
        self.targets = [(UNITY_HOST, stream_port)] + [
            (h.strip(), stream_port) for h in st.args.extra_host.split(",") if h.strip()
        ]
        self.ctrl_tcp_port = ctrl_tcp_port
        self.udp_ctrl_port = stream_port + 1
        try:
            self.ctrl_sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
            self.ctrl_sock.bind(("0.0.0.0", self.udp_ctrl_port))
            self.ctrl_sock.setblocking(False)
        except Exception as e:
            self.ctrl_sock = None
            print(f"[stream:{name}] udp ctrl bind :{self.udp_ctrl_port} failed: {e}",
                  flush=True)

        # persona state
        self.current_name = None
        self.current_prefix = ""
        self.current_variant = 0
        self.variant_since = 0.0
        self.reset_history = False
        self.next_seam_variant = False
        self.current_feat = None
        self.current_mask = None

        # motion/send state
        self.motion_tensor = None     # normalized motion history [1,T,D]
        self.frame_id = 0
        self.playhead = 0.0
        self.send_queue = []          # (quats, root_pos) decoded frames awaiting send
        self.queue_lock = threading.Lock()
        self.last_sent_q = None       # 上一段最后发出的全局四元数（接缝对齐用）

    # ---------- persona / prompts ----------
    def set_persona(self, model, name, idx=0):
        enc = self.st.embeddings.get(name)
        if not enc:
            print(f"[stream:{self.name}] unknown persona '{name}'", flush=True)
            return
        idx %= len(enc)
        text, feat, mask = enc[idx]
        self.current_name = name
        self.current_prefix = self.st.prefixes.get(name, "")
        self.current_variant = idx
        self.current_feat, self.current_mask = feat, mask
        self.variant_since = time.time()
        print(f"[stream:{self.name}] persona -> {name} v{idx}: {text}", flush=True)

    def _apply_switch(self):
        """Replan from now on prompt change:
        - reset history so the new prompt is not dragged back by old motion
          (gen_loop consumes reset_history and picks the longer seam blend);
        - flush already-generated queued frames so the switch is visible
          within one gen step instead of after ~2s of buffered old motion."""
        self.reset_history = True
        with self.queue_lock:
            dropped = len(self.send_queue)
            del self.send_queue[:]
        if dropped:
            print(f"[stream:{self.name}] prompt switch: flushed {dropped} queued frames",
                  flush=True)

    def maybe_cycle_variant(self):
        """Rotate to the next paraphrase of the current persona every --variant-seconds."""
        if self.args.variant_seconds <= 0 or self.current_name is None:
            return
        enc = self.st.embeddings.get(self.current_name)
        if not enc or len(enc) < 2:
            return
        if time.time() - self.variant_since < self.args.variant_seconds:
            return
        self.set_persona(None, self.current_name, self.current_variant + 1)
        # 换句时丢掉历史：否则 16 帧历史会把新提示词"拽"回旧动作，换句等于没换。
        # 段间接缝过渡（SEAM_FRAMES）负责把新动作平滑接上去。
        self._apply_switch()

    # ---------- control channel ----------
    def _apply_ctrl(self, msg, model):
        """Handle one control message ('P:<persona>' or 'T:<free text>')."""
        if msg.startswith("P:"):
            self.set_persona(model, msg[2:])
            self._apply_switch()
        elif msg.startswith("T:"):
            intent = msg[2:]
            if self.current_prefix:
                intent = f"{self.current_prefix} {intent}"
            print(f"[stream:{self.name}] text intent -> {intent[:90]}", flush=True)
            feat, mask = model._encode_text([intent])
            self.current_name = "free"
            self.current_variant = 0
            self.current_feat, self.current_mask = feat, mask
            self._apply_switch()

    def ctrl_loop(self, model):
        if self.ctrl_sock is None:
            return
        while not self.st.stop:
            try:
                data, _ = self.ctrl_sock.recvfrom(4096)
            except BlockingIOError:
                time.sleep(0.05)
                continue
            except Exception:
                continue
            try:
                msg = data.decode("utf-8", "replace").strip()
            except Exception:
                continue
            self._apply_ctrl(msg, model)

    def ctrl_tcp_loop(self, model):
        """Line-based TCP control channel (ssh -L only forwards TCP, not UDP)."""
        srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        srv.bind(("0.0.0.0", self.ctrl_tcp_port))
        srv.listen(4)
        srv.settimeout(1.0)
        print(f"[stream:{self.name}] tcp control listening :{self.ctrl_tcp_port}",
              flush=True)
        while not self.st.stop:
            try:
                conn, addr = srv.accept()
            except socket.timeout:
                continue
            except Exception:
                continue
            threading.Thread(target=self._ctrl_conn, args=(conn, model),
                             daemon=True).start()

    def _ctrl_conn(self, conn, model):
        buf = b""
        try:
            while not self.st.stop:
                chunk = conn.recv(1024)
                if not chunk:
                    break
                buf += chunk
                while b"\n" in buf:
                    line, buf = buf.split(b"\n", 1)
                    msg = line.decode("utf-8", "replace").strip()
                    if msg:
                        self._apply_ctrl(msg, model)
        except Exception:
            pass
        finally:
            try:
                conn.close()
            except Exception:
                pass

    # ---------- generation ----------
    def _history(self, hist_crop, ntok):
        """Return (history_tensor, history_len) cropped per demo rules."""
        mt = self.motion_tensor
        if mt is None or mt.shape[1] < ntok:
            return None, 0
        hist_end = mt.shape[1] - 1
        hist_len = min(hist_end + 1, hist_crop) // ntok * ntok
        if hist_len <= 0:
            return None, 0
        hist_start = hist_end - hist_len + 1
        return mt[:, hist_start:hist_end + 1], hist_len

    def gen_loop(self, model):
        motion_rep = model.motion_rep
        ntok = model.num_frames_per_token
        horizon = model.gen_horizon_len
        fps = float(getattr(motion_rep, "fps", 30.0))
        max_window = (int(10 * fps) // ntok) * ntok          # 10s trained window
        # 官方 demo 默认 history_crop = 1 token（4 帧）：小窗口换人格/约束适应更快，
        # 也避免 _encode_init_history 取窗口首帧算 first_heading_angle 时基准跳变。
        hist_crop = max(ntok, (int(self.args.history_frames) // ntok) * ntok)
        max_keep = max_window + horizon                     # cap history memory
        steps = self.args.diffusion_steps
        cfg = (self.args.cfg_text, self.args.cfg_constraint)
        tag = f"[stream:{self.name}]"
        print(f"{tag} gen loop: fps={fps} horizon={horizon} ntok={ntok} "
              f"hist_crop={hist_crop} steps={steps}", flush=True)

        while not self.st.stop:
            with self.st.gen_lock:
                self.maybe_cycle_variant()
                if self.reset_history:
                    self.reset_history = False
                    self.motion_tensor = None
                    self.next_seam_variant = True
                    print(f"{tag} history cleared for variant switch", flush=True)
                hist, hist_len = self._history(hist_crop, ntok)
                num_frames = hist_len + horizon
                t0 = time.time()
                with torch.no_grad():
                    samples = model.autoregressive_step(
                        num_frames=num_frames,
                        num_denoising_steps=steps,
                        motion_mask=None,
                        observed_motion=None,
                        cfg_weight=cfg,
                        texts=None,
                        text_feat=self.current_feat,
                        text_pad_mask=self.current_mask,
                        init_history_sequence=hist,
                        init_global_translation=None if hist is not None
                            else torch.zeros(1, motion_rep.nfeats_dict[motion_rep.root_pos_name],
                                             device=self.device),
                        init_first_heading_angle=None if hist is not None
                            else torch.zeros(1, device=self.device),
                    )
                    out = motion_rep.inverse(motion_rep.unnormalize(samples),
                                             is_normalized=False)
                gen_t = time.time() - t0

                # model skeleton (30) -> somaskel77 output space
                try:
                    out = model.skeleton.output_to_SOMASkeleton77(out)
                except Exception:
                    pass

                # new frames = the horizon tail of this window
                if self.motion_tensor is None:
                    new_rots = out["global_rot_mats"][0]
                    new_root = out["root_positions"][0]
                else:
                    new_rots = out["global_rot_mats"][0, hist_len:]
                    new_root = out["root_positions"][0, hist_len:]

                # commit history: append generated horizon, cap to keep window
                if self.motion_tensor is None:
                    self.motion_tensor = samples.clone()
                else:
                    keep = self.motion_tensor.shape[1] - 1
                    self.motion_tensor = torch.cat(
                        [self.motion_tensor[:, :keep + 1], samples[:, hist_len:]], dim=1)
                # 丢掉本步尾部受卷积右边界影响的帧：下一段从这里之前接续，不再发这些帧
                drop = min(BOUNDARY_DROP, max(0, self.motion_tensor.shape[1] - ntok))
                if drop > 0:
                    self.motion_tensor = self.motion_tensor[:, :-drop]
                if self.motion_tensor.shape[1] > max_keep:
                    self.motion_tensor = self.motion_tensor[:, -max_keep:]

                # 只发送未丢弃的部分
                send_n = max(1, new_rots.shape[0] - BOUNDARY_DROP)
                quats = rotmats_to_quat(new_rots[:send_n].cpu().numpy())
                roots = new_root[:send_n].cpu().numpy()

                # 接缝过渡：新段首帧与上一段末帧的差值在 SEAM 帧内衰减到 0
                seam = SEAM_FRAMES_VARIANT if self.next_seam_variant else SEAM_FRAMES
                self.next_seam_variant = False
                if self.last_sent_q is not None:
                    off0 = _qmul(self.last_sent_q[None], _qinv(quats[:1]))
                    k = min(seam, quats.shape[0])
                    for j in range(k):
                        t = (j + 1) / float(seam)
                        quats[j] = _qmul(_qnlerp(off0, np.array([0, 0, 0, 1], np.float32), t)[0], quats[j])
                self.last_sent_q = quats[-1].copy()

                with self.queue_lock:
                    for i in range(quats.shape[0]):
                        self.send_queue.append((quats[i], roots[i]))
                qd = len(self.send_queue)
                print(f"{tag} step {gen_t:.2f}s -> +{quats.shape[0]}f "
                      f"(queue {qd}, hist {hist_len}, dropped {BOUNDARY_DROP})",
                      flush=True)

            # if generation is way ahead of playback, idle a moment — MUST stay
            # outside gen_lock: holding the shared model lock while waiting for
            # the send queue to drain would starve the other session(s).
            while len(self.send_queue) > int(fps * 2) and not self.st.stop:
                time.sleep(0.05)

    # ---------- pacing / send ----------
    def _tcp_open(self):
        """Connect TCP to first target; returns socket or None."""
        host, port = self.targets[0]
        try:
            s = socket.create_connection((host, port), timeout=5)
            s.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
            print(f"[stream:{self.name}] tcp -> {host}:{port} connected", flush=True)
            return s
        except Exception as e:
            print(f"[stream:{self.name}] tcp connect fail {host}:{port}: {e}",
                  flush=True)
            return None

    def send_loop(self, joint_order):
        dt = 1.0 / self.args.fps
        use_tcp = self.args.transport == "tcp"
        tcp = self._tcp_open() if use_tcp else None
        last = time.time()
        while not self.st.stop:
            with self.queue_lock:
                if self.send_queue:
                    quats, root = self.send_queue.pop(0)
                else:
                    quats = None
            if quats is None:
                time.sleep(0.002)
                continue
            pkt = pack_frame(self.frame_id, self.playhead, quats, joint_order,
                             root if self.args.send_root else None)
            if use_tcp:
                if tcp is None:
                    tcp = self._tcp_open()
                    if tcp is None:
                        time.sleep(0.5)
                        continue
                try:
                    tcp.sendall(struct.pack("<H", len(pkt)) + pkt)
                except Exception:
                    try: tcp.close()
                    except Exception: pass
                    tcp = None
                    continue
            else:
                for tgt in self.targets:
                    try:
                        self.st.sock.sendto(pkt, tgt)
                    except Exception:
                        pass
            self.frame_id += 1
            self.playhead += dt
            # steady pacing (don't drift with scheduling jitter)
            last += dt
            sleep_t = last - time.time()
            if sleep_t > 0:
                time.sleep(sleep_t)
            else:
                last = time.time()


class Streamer:
    """Shared context: model, text embeddings, the model-call lock and the
    process-wide stop flag. Per-character state lives in Session objects."""

    def __init__(self, args):
        self.args = args
        self.device = "cuda:0" if torch.cuda.is_available() else "cpu"
        self.sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.embeddings = {}
        self.prompts = {}
        self.prefixes = {}
        self.gen_lock = threading.Lock()
        self.stop = False
        self.sessions = self._make_sessions()

    def _make_sessions(self):
        specs = list(self.args.session or [])
        if not specs:
            specs = [f"a:{self.args.port}:{self.args.ctrl_tcp_port}:{self.args.persona}"]
        out = []
        for spec in specs:
            p = spec.split(":")
            if len(p) < 3:
                print(f"[stream] bad --session spec '{spec}', "
                      f"want NAME:STREAM_PORT:CTRL_TCP_PORT[:PERSONA]", flush=True)
                continue
            try:
                out.append(Session(self, p[0], int(p[1]), int(p[2]),
                                   p[3] if len(p) > 3 else self.args.persona))
            except Exception as e:
                print(f"[stream] session '{spec}' failed: {e}", flush=True)
        if not out:
            print("[stream] no sessions configured — falling back to defaults",
                  flush=True)
            out.append(Session(self, "a", self.args.port, self.args.ctrl_tcp_port,
                               self.args.persona))
        return out

    # ---------- shared persona / prompts ----------
    def load_prompts(self, path):
        """Load persona -> list of paraphrase prompts.

        Each entry is either a plain string or {"base": ..., "variants": [...],
        "prefix": ...}. 'prefix' (stable character identity) is prepended to every
        variant text AND to free-text T: intents while that persona is active.
        All variants are pre-encoded at startup; the generator rotates through them
        on a timer so a long idle does not lock into one repeating motion.
        """
        with open(path, encoding="utf-8") as f:
            cfg = json.load(f)
        self.prompts = {}
        self.prefixes = {}
        for name, spec in {**cfg.get("octants", {}), **cfg.get("modes", {})}.items():
            prefix = ""
            if isinstance(spec, str):
                texts = [spec]
            else:
                prefix = (spec.get("prefix") or "").strip()
                texts = [spec.get("base", "")] + list(spec.get("variants", []))
            texts = [t for t in texts if t]
            if texts:
                if prefix:
                    texts = [f"{prefix} {t}" for t in texts]
                    self.prefixes[name] = prefix
                self.prompts[name] = texts
        total = sum(len(v) for v in self.prompts.values())
        print(f"[stream] {len(self.prompts)} prompts loaded ({total} variants)",
              flush=True)

    def encode_all(self, model):
        for name, texts in list(self.prompts.items()):
            enc = []
            for t in texts:
                feat, mask = model._encode_text([t])
                enc.append((t, feat, mask))
            self.embeddings[name] = enc
            print(f"[stream] encoded '{name}' x{len(enc)}", flush=True)

    def run(self, model):
        self.model = model
        # output space is somaskel77 (see output_to_SOMASkeleton77 in gen loop):
        # joint order = sk.somaskel77.bone_order_names -> somaIndex
        s77 = getattr(model.skeleton, "somaskel77", None)
        skel_names = list(getattr(s77, "bone_order_names", SOMASKEL77)) if s77 is not None \
            else list(getattr(model.skeleton, "bone_order_names", []))
        joint_order = np.array([SOMA_IDX.get(n, -1) for n in skel_names],
                               dtype=np.int64)
        missing = [n for n, i in zip(skel_names, joint_order) if i < 0]
        print(f"[stream] skeleton {len(skel_names)} joints, "
              f"unmapped: {missing[:8]}{'...' if len(missing) > 8 else ''}",
              flush=True)

        self.load_prompts(self.args.prompts)
        if getattr(model, "text_encoder", None) is not None:
            self.encode_all(model)
        else:
            feat = torch.zeros(1, 8, 4096, device=self.device)
            mask = torch.ones(1, 8, dtype=torch.bool, device=self.device)
            for s in self.sessions:
                s.current_feat, s.current_mask = feat, mask
                s.current_name = "zero"

        for s in self.sessions:
            if s.current_feat is None and self.embeddings:
                s.set_persona(model, s.initial_persona)
                if s.current_feat is None:
                    s.set_persona(model, next(iter(self.embeddings)))
            threading.Thread(target=s.ctrl_loop, args=(model,), daemon=True).start()
            threading.Thread(target=s.ctrl_tcp_loop, args=(model,), daemon=True).start()
            threading.Thread(target=s.send_loop, args=(joint_order,), daemon=True).start()
            threading.Thread(target=s.gen_loop, args=(model,), daemon=True).start()
            print(f"[stream:{s.name}] session up: stream->{s.targets[0][0]}:"
                  f"{s.targets[0][1]} ctrl_tcp:{s.ctrl_tcp_port} "
                  f"persona:{s.initial_persona}", flush=True)

        while not self.stop:
            time.sleep(0.5)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--model", default="soma")
    ap.add_argument("--port", type=int, default=6008)
    ap.add_argument("--extra-host", default="")
    ap.add_argument("--prompts", default="motion_prompts.json")
    ap.add_argument("--persona", default="idle")
    ap.add_argument("--session", action="append", default=[],
                    metavar="NAME:STREAM_PORT:CTRL_TCP_PORT[:PERSONA]",
                    help="per-character session; repeatable. Stream port = TCP "
                         "target on UNITY_HOST (ssh -R backhaul), ctrl port = "
                         "line-based TCP control ('P:<persona>'/'T:<text>'). "
                         "UDP ctrl auto-binds STREAM_PORT+1. "
                         "Without --session, a single 'a' session is built from "
                         "--port/--ctrl-tcp-port/--persona (legacy mode).")
    ap.add_argument("--fps", type=float, default=30.0)
    ap.add_argument("--diffusion-steps", type=int, default=None)
    ap.add_argument("--cfg-text", type=float, default=2.0)
    ap.add_argument("--cfg-constraint", type=float, default=2.0)
    ap.add_argument("--history-frames", type=int, default=16,
                    help="history frames per autoregressive step (multiple of the model token size); "
                         "official demo default is 1 token (4) — small adapts faster, large is smoother")
    ap.add_argument("--variant-seconds", type=float, default=12.0,
                    help="rotate to the next paraphrase of the current persona every N seconds "
                         "(0 disables); keeps long idles from repeating one motion")
    ap.add_argument("--ctrl-tcp-port", type=int, default=6011,
                    help="line-based TCP control port ('P:<persona>' / 'T:<text>' per line); "
                         "needed because ssh -L only forwards TCP, not UDP")
    ap.add_argument("--send-root", action="store_true",
                    help="include root position (Unity pins it by default anyway)")
    ap.add_argument("--transport", choices=["udp", "tcp"], default="udp",
                    help="tcp = length-prefixed datagrams, for ssh -R tunnels")
    ap.add_argument("--no-text-encoder", action="store_true",
                    help="run with a zero embedding (pipeline test only)")
    args = ap.parse_args()

    os.environ.setdefault("HF_ENDPOINT", "https://hf-mirror.com")
    os.environ.setdefault("TEXT_ENCODERS_DIR", "/root/autodl-tmp/models/enc")
    os.environ.setdefault("TEXT_ENCODER_MODE", "local")

    from ardy.model.load_model import load_model

    st = Streamer(args)
    if args.no_text_encoder:
        model = load_model(args.model, device=st.device, text_encoder=False)
    else:
        model = load_model(args.model, device=st.device, text_encoder_mode="local")

    steps = args.diffusion_steps or 10   # config.yaml: num_base_steps=10
    args.diffusion_steps = steps
    print(f"[stream] model loaded, denoise steps={steps}", flush=True)
    st.run(model)


if __name__ == "__main__":
    main()
