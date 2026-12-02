"""Linux integration tests for the outbound connector. Requires openssh-server/client and OpenSSL."""
import getpass
import http.client
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import shutil
import signal
import socket
import ssl
import subprocess
import tempfile
import threading
import time
import unittest

PROJECT = Path(__file__).resolve().parents[2] / "src/SqlObserver.Connectivity"


def port():
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        return sock.getsockname()[1]


def wait_for(predicate, timeout=12):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if predicate():
            return
        time.sleep(0.1)
    raise AssertionError("timed out waiting for " + predicate.__name__)


class Api(BaseHTTPRequestHandler):
    def do_POST(self):
        if self.headers["Authorization"] != "Bearer synthetic" or self.path != "/mcp":
            self.send_error(403)
            return
        body = self.rfile.read(int(self.headers["Content-Length"]))
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.end_headers()
        self.wfile.write(b"data: " + body + b"\n\n")

    def log_message(self, *args):
        pass


class TunnelTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.agent = os.environ.get("CONNECTOR_BINARY")
        if not cls.agent:
            build = tempfile.TemporaryDirectory()
            cls.addClassCleanup(build.cleanup)
            cls.agent = str(Path(build.name) / "connector")
            subprocess.run(["go", "build", "-mod=readonly", "-o", cls.agent, "."], cwd=PROJECT, check=True)

    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name)
        self.jump_port = port()
        self.remote_port = port()
        self.env = dict(os.environ, SSH_HOST="127.0.0.1", SSH_USER=getpass.getuser(),
                        SSH_PORT=str(self.jump_port), SSH_PRIVATE_BIND_IP="127.0.0.1",
                        SSH_PRIVATE_BIND_PORT=str(self.remote_port), UPSTREAM_HOST="127.0.0.1",
                        TUNNEL_STATUS_FILE=str(self.root / "status"), TUNNEL_MAX_CONNECTIONS="16",
                        SSH_KEY_FILE=str(self.root / "client"), SSH_KNOWN_HOSTS_FILE=str(self.root / "hosts"))
        for name in ("client", "host", "other"):
            self.command("ssh-keygen", "-q", "-t", "ed25519", "-N", "", "-f", name)
        self.pin_host("host")
        client_key = (self.root / "client.pub").read_text()
        (self.root / "authorized").write_text(
            f'restrict,port-forwarding,permitlisten="127.0.0.1:{self.remote_port}" {client_key}')
        config = f"""
ListenAddress 127.0.0.1
Port {self.jump_port}
HostKey {self.root}/host
PidFile {self.root}/sshd.pid
AuthorizedKeysFile {self.root}/authorized
StrictModes no
PubkeyAuthentication yes
PasswordAuthentication no
KbdInteractiveAuthentication no
UsePAM no
AllowTcpForwarding remote
GatewayPorts clientspecified
MaxSessions 0
PermitListen 127.0.0.1:{self.remote_port}
"""
        (self.root / "sshd.conf").write_text(config)
        self.sshd = self.start(shutil.which("sshd") or "/usr/sbin/sshd",
                               "-D", "-e", "-f", str(self.root / "sshd.conf"))
        def ssh_ready():
            if self.sshd.poll() is not None:
                self.fail((self.root / "sshd.log").read_text())
            try:
                with socket.create_connection(("127.0.0.1", self.jump_port), timeout=1):
                    return True
            except OSError:
                return False
        wait_for(ssh_ready)
        self.command("openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "1",
                     "-subj", "/CN=localhost", "-addext", "subjectAltName=DNS:localhost",
                     "-keyout", "tls.key", "-out", "tls.pem")
        api = ThreadingHTTPServer(("127.0.0.1", 0), Api)
        context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        context.load_cert_chain(self.root / "tls.pem", self.root / "tls.key")
        api.socket = context.wrap_socket(api.socket, server_side=True)
        self.env["UPSTREAM_PORT"] = str(api.server_port)
        thread = threading.Thread(target=api.serve_forever, daemon=True)
        thread.start()
        self.addCleanup(api.server_close)
        self.addCleanup(api.shutdown)

    def command(self, *args):
        subprocess.run(args, cwd=self.root, check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)

    def pin_host(self, key):
        (self.root / "hosts").write_text(
            f"[127.0.0.1]:{self.jump_port} " + (self.root / f"{key}.pub").read_text())

    def start(self, executable, *args):
        name = "sshd" if executable.endswith("sshd") else "connector"
        with open(self.root / f"{name}.log", "a") as log:
            process = subprocess.Popen([executable, *args], env=self.env, start_new_session=True,
                                       cwd=self.root, stdout=log, stderr=log)
        def terminate():
            if process.poll() is None:
                process.terminate()
                try:
                    process.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    os.killpg(process.pid, signal.SIGKILL)
                    process.wait()
        self.addCleanup(terminate)
        return process

    def ready(self):
        return subprocess.run([self.agent, "--healthcheck"], env=self.env).returncode == 0

    def request(self):
        context = ssl.create_default_context(cafile=str(self.root / "tls.pem"))
        client = http.client.HTTPSConnection("localhost", self.remote_port, timeout=3, context=context)
        try:
            body = json.dumps({"jsonrpc": "2.0", "id": 1, "method": "tools/list"})
            client.request("POST", "/mcp", body, headers={"Authorization": "Bearer synthetic"})
            response = client.getresponse()
            self.assertEqual(response.status, 200)
            self.assertEqual(response.getheader("Content-Type"), "text/event-stream")
            self.assertEqual(response.read().decode(), f"data: {body}\n\n")
        finally:
            client.close()

    def test_forward_tls_and_reconnect(self):
        agent = self.start(self.agent)
        wait_for(self.ready)
        self.request()
        # A validated end-to-end TLS session requires the upstream certificate name.
        with self.assertRaises(ssl.SSLCertVerificationError):
            http.client.HTTPSConnection("127.0.0.1", self.remote_port, timeout=3,
                context=ssl.create_default_context(cafile=str(self.root / "tls.pem"))).connect()
        # Interrupt the remote transport while keeping the authorized listener available.
        # sshd forks a separate session (and may spawn an unprivileged child).
        def disconnect_children(parent):
            result = subprocess.run(["pgrep", "-P", str(parent)], capture_output=True, text=True)
            for pid in map(int, result.stdout.split()):
                disconnect_children(pid)
                try:
                    os.kill(pid, signal.SIGKILL)
                except ProcessLookupError:
                    pass
        disconnect_children(self.sshd.pid)
        wait_for(lambda: "ssh_reconnecting" in (self.root / "connector.log").read_text())
        wait_for(self.ready)
        self.request()
        agent.terminate()
        self.assertEqual(agent.wait(5), 0)
        self.assertFalse(self.ready())

    def test_connection_limit(self):
        self.env["TUNNEL_MAX_CONNECTIONS"] = "1"
        self.start(self.agent)
        wait_for(self.ready)
        # A completed handshake guarantees that the first stream occupies the single slot.
        held = http.client.HTTPSConnection("localhost", self.remote_port, timeout=3,
            context=ssl.create_default_context(cafile=str(self.root / "tls.pem")))
        held.connect()
        try:
            with self.assertRaises((ConnectionError, ssl.SSLError)):
                self.request()
            self.assertIn("connection_limit", (self.root / "connector.log").read_text())
        finally:
            held.close()

    def test_untrusted_jump_host(self):
        self.pin_host("other")
        self.start(self.agent)
        wait_for(lambda: "ssh_reconnecting" in (self.root / "connector.log").read_text())
        self.assertFalse(self.ready())
        with self.assertRaises(OSError):
            socket.create_connection(("127.0.0.1", self.remote_port), timeout=1)

    def test_wildcard_listener_rejected_before_connect(self):
        self.env["SSH_PRIVATE_BIND_IP"] = "0.0.0.0"
        agent = self.start(self.agent)
        self.assertEqual(agent.wait(timeout=3), 1)
        self.assertIn("startup_failed", (self.root / "connector.log").read_text())
        self.assertFalse(self.ready())

    def test_disallowed_listener(self):
        self.env["SSH_PRIVATE_BIND_PORT"] = str(port())
        self.start(self.agent)
        wait_for(lambda: "ssh_reconnecting" in (self.root / "connector.log").read_text())
        self.assertFalse(self.ready())


if __name__ == "__main__":
    unittest.main(verbosity=2)
