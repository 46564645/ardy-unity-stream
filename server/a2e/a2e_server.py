# -*- coding: utf-8 -*-
"""LAM Audio2Expression local HTTP service: wav -> ARKit52 frame JSON.

Unity A2eLipSyncSource calls:
  POST /a2e  Content-Type: audio/wav  body=wav bytes
  -> 200 {names, metadata, frames:[{weights:[52]...}]}
The model stays resident in memory; synthesis is per-utterance offline
(not true streaming — the whole utterance is computed, then returned).
Requires the LAM Audio2Expression codebase + weights beside this file;
see docs/lipsync-setup.md.
"""LAM Audio2Expression 本地 HTTP 服务：wav -> ARKit52 bsData JSON。

Unity A2eLipSyncSource 调用：
  POST /a2e  Content-Type: audio/wav  body=wav bytes
  -> 200 {names, metadata, frames:[{weights:[52]...}]}
模型常驻显存，逐句离线合成（非真流式，整句算完再返回）。
"""
import os, sys, io, time

os.environ.setdefault("HF_HOME", os.path.join(os.path.dirname(os.path.abspath(__file__)), ".hf_cache"))
os.environ.setdefault("HF_HUB_OFFLINE", "1")
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

import numpy as np
import librosa
import soundfile as sf
from fastapi import FastAPI, Request
from fastapi.responses import JSONResponse
import uvicorn

from engines.defaults import default_argument_parser, default_config_parser, default_setup
from engines.infer import INFER
from models.utils import ARKitBlendShape

app = FastAPI()
_infer = None


def load_model():
    global _infer
    args = default_argument_parser().parse_args([])
    args.config_file = 'configs/lam_audio2exp_config_streaming.py'
    cfg = default_config_parser(args.config_file, args.options)
    cfg = default_setup(cfg)
    _infer = INFER.build(dict(type=cfg.infer.type, cfg=cfg))
    _infer.model.eval()
    print("[a2e] model loaded", flush=True)


@app.on_event("startup")
def _startup():
    load_model()


@app.get("/health")
def health():
    return {"ok": _infer is not None}


@app.post("/a2e")
async def a2e(request: Request):
    t0 = time.time()
    body = await request.body()
    if not body:
        return JSONResponse({"error": "empty body"}, status_code=400)

    audio, sr = sf.read(io.BytesIO(body), dtype="float32")
    if audio.ndim > 1:
        audio = audio.mean(axis=1)
    if sr != 16000:
        audio = librosa.resample(audio, orig_sr=sr, target_sr=16000)

    gap = 16000
    n = max(audio.shape[0] // gap + 1, 1)
    context = None
    exps = []
    for i in range(n):
        out, context = _infer.infer_streaming_audio(audio[i*gap:(i+1)*gap], 16000, context)
        if out is None:
            return JSONResponse({"error": "inference failed"}, status_code=500)
        exps.append(out["expression"])
    all_exp = np.concatenate(exps, axis=0)

    frames = [{"weights": [round(float(v), 4) for v in row]} for row in all_exp]
    data = {
        "names": ARKitBlendShape,
        "metadata": {"fps": 30.0, "frame_count": len(frames)},
        "frames": frames,
    }
    print("[a2e] %.1fs audio -> %d frames in %.2fs" % (len(audio)/16000, len(frames), time.time()-t0), flush=True)
    return data


if __name__ == "__main__":
    uvicorn.run(app, host="127.0.0.1", port=7860, log_level="warning")
