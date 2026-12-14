#!/usr/bin/env python3
"""Offline test of the WAN bridge core (bridge.c) built for Linux with plat_posix.c.

Stands in for everything around it: a DNS server, Tailscale Funnel (TLS with an intermediate CA,
session tickets) plus the gateway protocol, and a PREMO backend that echoes and then sends "TAIL"
after the PSP side half-closes. Plays the PSP's Remote Play against the bridge's loopback port.

usage: python3 psp/wan/test_bridge.py <path to the premo_wan posix binary>
"""
import os
import signal
import socket
import ssl
import struct
import subprocess
import sys
import tempfile
import threading
import time

HOST = "pc.example-tailnet.ts.net"
TOKEN = "0123456789abcdef" * 4
RESP = b"RESP" + bytes([1, 4, 92, 1, 0, 0]) + bytes(range(6)) + b"PC".ljust(128, b"\0") + b"NPXS01003_00"
assert len(RESP) == 156


def free_port(kind=socket.SOCK_STREAM):
    with socket.socket(socket.AF_INET, kind) as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


def openssl(*args, cwd):
    subprocess.run(["openssl", *args], cwd=cwd, check=True, capture_output=True)


def make_pki(d):
    """root -> intermediate -> leaf for HOST, all ECDSA P-256 like the Let's Encrypt certificates Funnel uses."""
    for name in ("root", "inter", "leaf"):
        openssl("ecparam", "-name", "prime256v1", "-genkey", "-noout", "-out", f"{name}.key", cwd=d)
    openssl("req", "-x509", "-new", "-key", "root.key", "-subj", "/CN=Test Root", "-days", "30", "-out", "root.pem",
            "-addext", "basicConstraints=critical,CA:TRUE", "-addext", "keyUsage=critical,keyCertSign,cRLSign", cwd=d)
    with open(os.path.join(d, "inter.ext"), "w") as f:
        f.write("basicConstraints=critical,CA:TRUE,pathlen:0\nkeyUsage=critical,keyCertSign,cRLSign\n")
    openssl("req", "-new", "-key", "inter.key", "-subj", "/CN=Test Intermediate", "-out", "inter.csr", cwd=d)
    openssl("x509", "-req", "-in", "inter.csr", "-CA", "root.pem", "-CAkey", "root.key", "-CAcreateserial",
            "-days", "30", "-extfile", "inter.ext", "-out", "inter.pem", cwd=d)
    with open(os.path.join(d, "leaf.ext"), "w") as f:
        f.write(f"subjectAltName=DNS:{HOST}\nextendedKeyUsage=serverAuth\nkeyUsage=critical,digitalSignature\n")
    openssl("req", "-new", "-key", "leaf.key", "-subj", f"/CN={HOST}", "-out", "leaf.csr", cwd=d)
    openssl("x509", "-req", "-in", "leaf.csr", "-CA", "inter.pem", "-CAkey", "inter.key", "-CAcreateserial",
            "-days", "30", "-extfile", "leaf.ext", "-out", "leaf.pem", cwd=d)
    with open(os.path.join(d, "chain.pem"), "w") as out:
        for name in ("leaf.pem", "inter.pem"):
            out.write(open(os.path.join(d, name)).read())


def make_self_signed(d):
    """The PC's own certificate for a self-configured server, as PspRemoteHost makes it (WanSetup.EnsureCertificate)."""
    openssl("req", "-x509", "-newkey", "ec", "-pkeyopt", "ec_paramgen_curve:prime256v1", "-nodes",
            "-keyout", "leaf.key", "-out", "chain.pem", "-days", "30", "-subj", "/CN=premo-gateway",
            "-addext", "subjectAltName=DNS:premo-gateway", "-addext", "keyUsage=critical,digitalSignature",
            "-addext", "extendedKeyUsage=serverAuth", "-addext", "basicConstraints=critical,CA:FALSE", cwd=d)


class Dns(threading.Thread):
    """Answers every A query with a CNAME and then 127.0.0.1 (exercises name compression and record skipping)."""

    def __init__(self):
        super().__init__(daemon=True)
        self.sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.sock.bind(("127.0.0.1", 0))
        self.port = self.sock.getsockname()[1]
        self.queries = 0

    def run(self):
        while True:
            q, addr = self.sock.recvfrom(512)
            self.queries += 1
            end = 12
            while q[end]:
                end += 1 + q[end]
            question = q[12:end + 5]
            target = b"\x05relay\x07example\x00"
            cname = b"\xc0\x0c" + struct.pack(">HHIH", 5, 1, 60, len(target)) + target
            a = b"\xc0\x0c" + struct.pack(">HHIH", 1, 1, 60, 4) + bytes([127, 0, 0, 1])
            header = q[:2] + struct.pack(">HHHHH", 0x8180, 1, 2, 0, 0)
            self.sock.sendto(header + question + cname + a, addr)


class Backend(threading.Thread):
    """PREMO stand-in: echoes; after the client half-closes, sends TAIL and closes."""

    def __init__(self):
        super().__init__(daemon=True)
        self.sock = socket.socket()
        self.sock.bind(("127.0.0.1", 0))
        self.sock.listen(16)
        self.port = self.sock.getsockname()[1]

    def run(self):
        while True:
            c, _ = self.sock.accept()
            threading.Thread(target=self.serve, args=(c,), daemon=True).start()

    @staticmethod
    def serve(c):
        with c:
            while True:
                data = c.recv(65536)
                if not data:
                    break
                c.sendall(data)
            c.sendall(b"TAIL")


class Funnel(threading.Thread):
    """TLS terminator + gateway protocol, as Tailscale Funnel and WanGateway together. Every new connection waits
    RELAY_DELAY before its TLS handshake, like the round trips through the real Funnel relay."""

    RELAY_DELAY = 0.6

    def __init__(self, pki, backend_port):
        super().__init__(daemon=True)
        self.ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        self.ctx.load_cert_chain(os.path.join(pki, "chain.pem"), os.path.join(pki, "leaf.key"))
        self.sock = socket.socket()
        self.sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        self.sock.bind(("127.0.0.1", 0))
        self.sock.listen(32)
        self.port = self.sock.getsockname()[1]
        self.backend_port = backend_port
        self.frames = []
        self.reused = []
        self.lock = threading.Lock()

    def run(self):
        while True:
            raw, _ = self.sock.accept()
            threading.Thread(target=self.serve, args=(raw,), daemon=True).start()

    def serve(self, raw):
        time.sleep(self.RELAY_DELAY)
        try:
            tls = self.ctx.wrap_socket(raw, server_side=True)
        except (ssl.SSLError, OSError):
            raw.close()
            return
        with tls:
            frame = b""
            while len(frame) < 70:
                chunk = tls.recv(70 - len(frame))
                if not chunk:
                    return
                frame += chunk
            with self.lock:
                self.frames.append(frame)
                self.reused.append(tls.session_reused)
            if frame[:4] != b"PRW1" or frame[5:69].decode() != TOKEN or frame[69:] != b"\n":
                return
            op = frame[4:5]
            if op == b"P":  # a ready connection: waits for its operation byte
                op = tls.recv(1)
            if op == b"D":
                tls.sendall(RESP)
                return
            if op != b"T":
                return
            tls.sendall(b"\x01")
            back = socket.create_connection(("127.0.0.1", self.backend_port))

            def down():
                try:
                    while True:
                        data = back.recv(65536)
                        if not data:
                            break
                        tls.sendall(data)
                    socket.socket.shutdown(tls, socket.SHUT_WR)  # TCP FIN without close_notify, keep TLS readable
                except OSError:
                    pass  # the PSP side already closed without waiting for the end (the ready-connection check does)

            t = threading.Thread(target=down, daemon=True)
            t.start()
            while True:
                data = tls.recv(65536)
                if not data:  # close_notify from the bridge
                    back.shutdown(socket.SHUT_WR)
                    break
                back.sendall(data)
            t.join(20)
            back.close()


FAKETIME_LIB = "/usr/lib/x86_64-linux-gnu/faketime/libfaketime.so.1"


def start_bridge(binary, cfg_dir, local_port, dns_port, internet_route=True):
    """Runs the bridge with its clock 3 hours behind, like a PSP whose time zone is set wrong: the test certificates
    were issued a moment ago, so they are "not yet valid" for it and must be accepted anyway."""
    assert os.path.exists(FAKETIME_LIB), "apt-get install faketime"
    env = dict(os.environ, PREMO_WAN_DIR=cfg_dir + "/", PREMO_WAN_LOCAL_PORT=str(local_port),
               PREMO_WAN_DNS=f"127.0.0.1:{dns_port}",
               LD_PRELOAD=FAKETIME_LIB, FAKETIME="-3h", FAKETIME_DONT_FAKE_MONOTONIC="1",
               PREMO_WAN_ROUTE_HOST="10.9.9.9",  # the self-test must move the route to an address that arrives
               PREMO_WAN_ROUTE_SELECTED="1" if internet_route else "0")
    return subprocess.Popen([binary], env=env)


def search(local_port, seconds):
    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as s:
        s.settimeout(0.5)
        deadline = time.time() + seconds
        while time.time() < deadline:
            s.sendto(b"SRCH", ("127.0.0.1", local_port))
            try:
                data, src = s.recvfrom(1500)
                return data, src
            except socket.timeout:
                pass
    return None, None


def recv_all(s, timeout):
    s.settimeout(timeout)
    out = bytearray()
    while True:
        data = s.recv(65536)
        if not data:
            return bytes(out)
        out += data


def echo_stream(local_port, size):
    payload = os.urandom(size)
    s = socket.create_connection(("127.0.0.1", local_port), timeout=20)
    result = {}

    def reader():
        result["data"] = recv_all(s, 30)

    t = threading.Thread(target=reader)
    t.start()
    s.sendall(payload)
    s.shutdown(socket.SHUT_WR)
    t.join(40)
    s.close()
    assert result.get("data") == payload + b"TAIL", f"echo of {size} bytes came back as {len(result.get('data', b''))}"


def status(cfg_dir):
    try:
        return open(os.path.join(cfg_dir, "wan-status.txt")).read()
    except OSError:
        return ""


def wait_for(pred, seconds, what):
    deadline = time.time() + seconds
    while time.time() < deadline:
        if pred():
            return
        time.sleep(0.1)
    raise AssertionError(f"timed out waiting for {what}")


def stop(proc):
    proc.send_signal(signal.SIGTERM)
    proc.wait(10)


def main():
    binary = os.path.abspath(sys.argv[1])
    with tempfile.TemporaryDirectory() as d:
        pki = os.path.join(d, "pki")
        os.mkdir(pki)
        make_pki(pki)
        dns, backend = Dns(), Backend()
        dns.start()
        backend.start()
        funnel = Funnel(pki, backend.port)
        funnel.start()

        cfg = os.path.join(d, "cfg")
        os.mkdir(cfg)
        with open(os.path.join(cfg, "roots.pem"), "w") as f:
            f.write(open(os.path.join(pki, "root.pem")).read())
        with open(os.path.join(cfg, "wan.txt"), "w") as f:
            f.write(f"{HOST.upper()}\r\n{TOKEN}\r\n{funnel.port}\r\n")  # case and CRLF are tolerated

        local = free_port()
        proc = start_bridge(binary, cfg, local, dns.port)
        try:
            data, src = search(local, 20)
            assert data == RESP, f"search answer: {data!r}"
            assert src[1] == local, "the answer must come from the PREMO port"
            assert funnel.frames[0] == b"PRW1D" + TOKEN.encode() + b"\n", funnel.frames[:1]
            print("ok  search answered with the host answer fetched over TLS")
            clock = "PSP clock: " + time.strftime("%Y-%m-%d", time.gmtime(time.time() - 3 * 3600))
            wait_for(lambda: clock in status(cfg), 5, "the clock line in the status file")
            print("ok  certificates issued just now accepted by a clock 3 hours behind; the clock is in the status file")

            wait_for(lambda: "search now goes to 127.0.0.1" in status(cfg), 5, "the route moved to loopback")
            assert "self-test: 127.0.0.1 delivered" in status(cfg), status(cfg)
            assert "Remote Play searches 127.0.0.1" in status(cfg), status(cfg)
            print("ok  self-test: loopback delivered, the route was moved from 10.9.9.9 to 127.0.0.1")

            with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as other:  # another device on the Wi-Fi
                other.bind(("127.0.0.2", 0))
                other.settimeout(1)
                other.sendto(b"SRCH", ("127.0.0.1", local))
                try:
                    other.recvfrom(1500)
                    raise AssertionError("a search from another address was answered")
                except socket.timeout:
                    pass
            wait_for(lambda: "ignored a datagram from 127.0.0.2" in status(cfg), 5, "the ignored search")
            print("ok  a search from another address is ignored")

            echo_stream(local, 2 * 1024 * 1024)
            print("ok  2 MB stream relayed both ways; PSP half-close reached the host, host data after it came back")

            threads = [threading.Thread(target=echo_stream, args=(local, 256 * 1024)) for _ in range(4)]
            for t in threads:
                t.start()
            for t in threads:
                t.join(60)
            print("ok  4 concurrent streams")

            assert sum(funnel.reused[1:]) >= len(funnel.reused) - 2, f"session reuse {funnel.reused}"
            print(f"ok  TLS sessions resumed: {sum(funnel.reused)} of {len(funnel.reused)} connections")

            time.sleep(1.5)  # the status file is rewritten at most once a second: let it catch up with the streams above
            wait_for(lambda: "ready connections: 2" in status(cfg), 15, "two ready connections")
            s = socket.create_connection(("127.0.0.1", local), timeout=10)
            t0 = time.time()
            s.sendall(b"ping")
            first = s.recv(4)
            took = time.time() - t0
            s.close()
            assert first == b"ping", first
            assert took < Funnel.RELAY_DELAY / 2, f"a stream on a ready connection took {took:.2f} s\n{status(cfg)}"
            print(f"ok  stream on a ready connection answered in {took * 1000:.0f} ms (a new connection costs {Funnel.RELAY_DELAY * 1000:.0f} ms more)")

            idle = [socket.create_connection(("127.0.0.1", local)) for _ in range(6)]
            wait_for(lambda: "6 open" in status(cfg), 10, "six open streams")
            extra = socket.create_connection(("127.0.0.1", local))
            assert recv_all(extra, 5) == b"", "a seventh stream must be closed at once"
            extra.close()
            for s in idle:
                s.close()
            wait_for(lambda: "0 open" in status(cfg), 15, "streams to close")
            echo_stream(local, 1024)
            print("ok  stream limit enforced and released")

            wait_for(lambda: "state: ready" in status(cfg), 5, "ready state")
            assert TOKEN not in status(cfg), "the key must not appear in the status file"
        finally:
            stop(proc)
        assert "state: stopped" in status(cfg), status(cfg)
        print("ok  stops on request and says so")

        os.remove(os.path.join(cfg, "wan-status.txt"))
        local = free_port()
        proc = start_bridge(binary, cfg, local, dns.port, internet_route=False)
        try:
            wait_for(lambda: "host answer cached: yes" in status(cfg), 20, "the host answer")
            data, _ = search(local, 3)
            assert data is None, "a search of the private-network route must be left to the PC on the Wi-Fi"
            wait_for(lambda: "private-network searches left to the PC" in status(cfg), 5, "the private search count")
        finally:
            stop(proc)
        print("ok  \"via private network\" chosen: its searches are not answered")

        frames_before = len(funnel.frames)
        with open(os.path.join(cfg, "wan.txt"), "w") as f:
            f.write(f"other.example-tailnet.ts.net\n{TOKEN}\n{funnel.port}\n")
        os.remove(os.path.join(cfg, "wan-status.txt"))
        local = free_port()
        proc = start_bridge(binary, cfg, local, dns.port)
        try:
            data, _ = search(local, 6)
            assert data is None, "a certificate for another name must not be accepted"
            assert len(funnel.frames) == frames_before, "the key must not be sent before the certificate checked out"
            wait_for(lambda: "certificate rejected" in status(cfg), 5, "certificate error in the status file")
        finally:
            stop(proc)
        print("ok  wrong certificate name: nothing sent, error reported")

        own = os.path.join(d, "own")
        os.mkdir(own)
        make_self_signed(own)
        server = Funnel(own, backend.port)  # a server of the user's own that forwards TCP to the PC
        server.start()
        with open(os.path.join(cfg, "pc.pem"), "w") as f:
            f.write(open(os.path.join(own, "chain.pem")).read())
        with open(os.path.join(cfg, "wan.txt"), "w") as f:
            f.write(f"127.0.0.1\n{TOKEN}\n{server.port}\npremo-gateway\n")
        os.remove(os.path.join(cfg, "wan-status.txt"))
        queries = dns.queries
        local = free_port()
        proc = start_bridge(binary, cfg, local, dns.port)
        try:
            data, _ = search(local, 20)
            assert data == RESP, f"search answer: {data!r}"
            assert dns.queries == queries, "an address needs no DNS lookup"
            echo_stream(local, 256 * 1024)
            assert "the PC's own certificate" in status(cfg), status(cfg)
        finally:
            stop(proc)
        print("ok  self-configured server: IPv4 address without DNS, the PC's own certificate (pc.pem), stream relayed")

        frames_before = len(funnel.frames)
        with open(os.path.join(cfg, "wan.txt"), "w") as f:
            f.write(f"127.0.0.1\n{TOKEN}\n{funnel.port}\n{HOST}\n")
        os.remove(os.path.join(cfg, "wan-status.txt"))
        local = free_port()
        proc = start_bridge(binary, cfg, local, dns.port)
        try:
            data, _ = search(local, 6)
            assert data is None, "with pc.pem a publicly trusted certificate must not be accepted"
            assert len(funnel.frames) == frames_before, "the key must not be sent to it"
            wait_for(lambda: "certificate rejected" in status(cfg), 5, "certificate error in the status file")
        finally:
            stop(proc)
        print("ok  with pc.pem only the PC's own certificate is trusted")
    print("PASS")


if __name__ == "__main__":
    main()
