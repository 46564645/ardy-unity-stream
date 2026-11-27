# tcp_to_udp_relay.py — bridge: TCP (length-prefixed ARDYv1 datagrams) -> UDP
# Runs on the exhibit PC. The AutoDL box streams TCP into an ssh -R forwarded port;
# this relay converts each framed datagram back to UDP for MotionStreamReceiver.
#
#   PC:  ssh -f -N -R 6009:127.0.0.1:6009 -p PORT root@HOST
#        python tcp_to_udp_relay.py            # listens TCP 127.0.0.1:6009 -> UDP :6008
#   box: python ardy_stream.py --transport tcp --port 6009   (UNITY_HOST=127.0.0.1)
#
# Dual stream: second instance for character B —
#        python tcp_to_udp_relay.py --listen 127.0.0.1:6012 --udp 127.0.0.1:6009

import socket, struct, threading, sys, time, argparse

def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--listen", default="127.0.0.1:6009",
                    help="TCP listen host:port (the ssh -R forwarded port)")
    ap.add_argument("--udp", default="127.0.0.1:6008",
                    help="UDP target host:port (MotionStreamReceiver port)")
    args = ap.parse_args()
    lh, lp = args.listen.rsplit(":", 1)
    uh, up = args.udp.rsplit(":", 1)
    LISTEN = (lh, int(lp))
    UDP_TARGET = (uh, int(up))

    udp = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    srv.bind(LISTEN)
    srv.listen(4)
    print(f"[relay] TCP {LISTEN[0]}:{LISTEN[1]} -> UDP {UDP_TARGET[0]}:{UDP_TARGET[1]}",
          flush=True)

    def handle(conn):
        conn.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        buf = b""
        n = 0
        try:
            while True:
                chunk = conn.recv(65536)
                if not chunk:
                    break
                buf += chunk
                while len(buf) >= 2:
                    (plen,) = struct.unpack_from("<H", buf)
                    if len(buf) < 2 + plen:
                        break
                    pkt = buf[2:2 + plen]
                    buf = buf[2 + plen:]
                    udp.sendto(pkt, UDP_TARGET)
                    n += 1
                    if n % 300 == 0:
                        print(f"[relay] {n} pkts", flush=True)
        except Exception as e:
            print("[relay] conn err:", e)
        finally:
            conn.close()
            print("[relay] conn closed, pkts:", n, flush=True)

    while True:
        conn, addr = srv.accept()
        print("[relay] conn from", addr, flush=True)
        threading.Thread(target=handle, args=(conn,), daemon=True).start()

if __name__ == "__main__":
    main()
