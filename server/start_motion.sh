#!/bin/bash
# start_motion.sh — one-command ARDY real-time motion stream, dual session (runs on the AutoDL box)
# usage: bash /root/autodl-tmp/start_motion.sh [persona]   (default: idle)
# personas: PA NO LM JK HI FG DE BC listening idle fallback  (see motion_prompts.json)
# sessions: a -> stream TCP 6009 / ctrl TCP 6011 (UDP ctrl 6010)
#           b -> stream TCP 6012 / ctrl TCP 6014 (UDP ctrl 6013)
set -u
PERSONA="${1:-idle}"
LOG=/root/autodl-tmp/motion.log
PY=/root/miniconda3/envs/ardy/bin/python

export CHECKPOINTS_DIR=/root/autodl-tmp/checkpoints
export PYTHONPATH=/root/autodl-tmp/ardy
export UNITY_HOST=127.0.0.1
export TEXT_ENCODERS_DIR=/root/autodl-tmp/models/enc
export TEXT_ENCODER_MODE=local
export HF_ENDPOINT=https://hf-mirror.com

# 克隆/迁移后编码器目录里的软链会丢（只复制了链接本身），这里自愈一次
ENC=/root/autodl-tmp/models/enc/McGill-NLP/LLM2Vec-Meta-Llama-3-8B-Instruct-mntp
LLAMA=/root/autodl-tmp/models/Meta-Llama-3-8B-Instruct
if [ -d "$ENC" ] && [ -d "$LLAMA" ]; then
  for f in model-00001-of-00004.safetensors model-00002-of-00004.safetensors \
           model-00003-of-00004.safetensors model-00004-of-00004.safetensors \
           model.safetensors.index.json generation_config.json; do
    [ -e "$ENC/$f" ] || ln -sf "$LLAMA/$f" "$ENC/$f"
  done
fi

pkill -f 'ardy_stream.py' 2>/dev/null; sleep 2

setsid nohup $PY /root/autodl-tmp/ardy_stream.py \
  --model soma --transport tcp \
  --session "a:6009:6011:$PERSONA" --session "b:6012:6014:$PERSONA" \
  --prompts /root/autodl-tmp/motion_prompts.json \
  > "$LOG" 2>&1 < /dev/null &

echo "[start] PID $!  log: $LOG"
echo "[start] loading text encoder (~3min) + encoding prompts once (shared); waiting for first frames..."
for i in $(seq 1 72); do
  sleep 5
  if grep -q '\[stream:[ab]\] step' "$LOG" 2>/dev/null; then
    echo "[start] STREAMING — packets flowing to tunnel ports 6009 (A) / 6012 (B)"
    grep 'persona ->' "$LOG" | tail -2
    echo "[start] switch persona A: bash /root/autodl-tmp/persona.sh NO 6010"
    echo "[start] switch persona B: bash /root/autodl-tmp/persona.sh NO 6013"
    exit 0
  fi
  if ! pgrep -f 'ardy_stream.py' >/dev/null 2>&1; then
    echo "[start] FAILED — last log:"; tail -15 "$LOG"; exit 1
  fi
done
echo "[start] timeout — inspect $LOG"; exit 1
