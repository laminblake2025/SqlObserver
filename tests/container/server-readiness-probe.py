"""Qualify the published Server --healthcheck entrypoint on a disposable Linux runner."""

from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import os
import subprocess
import sys
import threading
import time


class Endpoint(BaseHTTPRequestHandler):
    def do_GET(self):
        self.server.paths.append(self.path)
        if self.server.status == 0:
            self.server.finished.wait(10)
            return
        self.send_response(self.server.status)
        if self.server.status == 307:
            self.send_header("Location", "/redirected")
        self.end_headers()

    def log_message(self, *_):
        pass


def run(command):
    env = os.environ.copy()
    for key in ("HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "http_proxy", "https_proxy", "all_proxy"):
        env[key] = "http://127.0.0.1:1"
    env.update(NO_PROXY="", no_proxy="")
    start = time.monotonic()
    result = subprocess.run(command, env=env, capture_output=True, text=True, timeout=9)
    return result.returncode, time.monotonic() - start


def main():
    command = [*sys.argv[1:], "--healthcheck"]
    if len(command) < 2:
        raise SystemExit("Usage: server-readiness-probe.py dotnet PATH/SqlObserver.Server.dll")
    with ThreadingHTTPServer(("127.0.0.1", 9000), Endpoint) as fixture:
        fixture.finished = threading.Event()
        fixture.paths = []
        thread = threading.Thread(target=fixture.serve_forever)
        thread.start()
        try:
            for status, expected in [(204, 0), (503, 1), (307, 1), (0, 1)]:
                fixture.status = status
                fixture.paths.clear()
                code, seconds = run(command)
                assert (code, fixture.paths) == (expected, ["/health/ready"]), (status, code, fixture.paths)
                if status == 0:
                    assert 3.5 <= seconds < 7, seconds
                print(f"HTTP {status or 'stall'} -> exit {code} ({seconds:.2f}s)")
        finally:
            fixture.finished.set()
            fixture.shutdown()
            thread.join()
    code, _ = run(command)
    assert code == 1, code
    print("Refused connection -> exit 1")


if __name__ == "__main__":
    main()
