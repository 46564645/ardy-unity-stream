#!/bin/bash
# persona.sh — switch ARDY persona live on one session
# usage: bash persona.sh NO [CTRL_UDP_PORT]     (default port 6010 = session A)
#        bash persona.sh NO 6013                (session B)
# personas: PA NO LM JK HI FG DE BC listening idle fallback
PORT="${2:-6010}"
/root/miniconda3/envs/ardy/bin/python -c "import socket,sys; s=socket.socket(socket.AF_INET,socket.SOCK_DGRAM); s.sendto(('P:'+sys.argv[1]).encode(),('127.0.0.1',int(sys.argv[2]))); print('persona ->', sys.argv[1], 'port', sys.argv[2])" "$1" "$PORT"
tail -4 /root/autodl-tmp/motion.log | grep -E 'persona ->|flushed' | tail -2 || true
