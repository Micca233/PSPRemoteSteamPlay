#!/usr/bin/env python3
"""Interop run: the bridge's Linux build against PspRemoteHost's gateway with Windows' own TLS (SChannel) and the
certificate PspRemoteHost makes. The Windows side is the manual test WanInteropManualTests; both share a directory.

usage: python3 psp/wan/test_interop.py <premo_wan posix binary> <shared directory, Linux path> <Windows host IPv4>
"""
import os
import subprocess
import sys
import tempfile
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from test_bridge import echo_stream, free_port, search, status, stop, wait_for  # noqa: E402


def main():
    binary, shared, host = os.path.abspath(sys.argv[1]), sys.argv[2], sys.argv[3]
    ready = os.path.join(shared, "ready.txt")
    wait_for(lambda: os.path.exists(ready) and len(open(ready).read().split()) == 2, 90,
             "the gateway (run WanInteropManualTests on Windows)")
    port, token = open(ready).read().split()
    ok = False
    try:
        with tempfile.TemporaryDirectory() as cfg:
            with open(os.path.join(cfg, "wan.txt"), "w") as f:
                f.write(f"{host}\n{token}\n{port}\npremo-gateway\n")
            with open(os.path.join(cfg, "pc.pem"), "w") as f:
                f.write(open(os.path.join(shared, "pc.pem")).read())
            local = free_port()
            proc = subprocess.Popen([binary], env=dict(os.environ, PREMO_WAN_DIR=cfg + "/", PREMO_WAN_LOCAL_PORT=str(local)))
            try:
                t0 = time.time()
                data, _ = search(local, 30)
                assert data and data.startswith(b"RESP"), f"no search answer\n{status(cfg)}"
                print(f"ok  search answered through the gateway's own TLS, the PC's certificate pinned ({time.time() - t0:.1f} s)")
                echo_stream(local, 512 * 1024)
                print("ok  512 KB stream both ways; the PSP side's half-close (close_notify) reached the PC, data after it came back")
                ok = True
            finally:
                stop(proc)
                if not ok:
                    print(status(cfg))
    finally:
        with open(os.path.join(shared, "done.txt"), "w") as f:
            f.write("PASS\n" if ok else "FAIL\n")
    print("PASS" if ok else "FAIL")
    sys.exit(0 if ok else 1)


if __name__ == "__main__":
    main()
