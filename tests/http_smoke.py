"""Check bridge access without opening a terminal window."""
import http.client
import os
import socket
import subprocess
import sys
import time

exe = sys.argv[1]
token = "0123456789abcdef" * 3
with socket.socket() as sock:
    sock.bind(("127.0.0.1", 0))
    port = sock.getsockname()[1]

def start(extra):
    env = os.environ.copy()
    env.pop("CMD_MCP_HTTP_PORT", None)
    env.pop("CMD_MCP_HTTP_TOKEN", None)
    env.update(extra)
    return subprocess.Popen([exe], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE, env=env)

def request(headers=None):
    conn = http.client.HTTPConnection("127.0.0.1", port, timeout=1)
    try:
        conn.request("GET", "/health", headers=headers or {})
        response = conn.getresponse()
        response.read()
        return response.status
    finally:
        conn.close()

def stop(proc):
    proc.stdin.close()
    proc.wait(timeout=10)
    if proc.returncode:
        raise RuntimeError(proc.stderr.read().decode(errors="replace"))

proc = start({})
try:
    time.sleep(0.5)
    try:
        request()
        raise AssertionError("bridge started by default")
    except (ConnectionRefusedError, ConnectionResetError, TimeoutError):
        pass
finally:
    stop(proc)

proc = start({"CMD_MCP_HTTP_PORT": str(port), "CMD_MCP_HTTP_TOKEN": token})
try:
    for attempt in range(50):
        try:
            status = request()
            break
        except (ConnectionRefusedError, ConnectionResetError, TimeoutError):
            time.sleep(0.1)
    else:
        raise AssertionError("bridge did not start")
    assert status == 401, status
    assert request({"Authorization": "Bearer wrong"}) == 401
    assert request({"Authorization": "Bearer " + token, "Origin": "https://example.com"}) == 403
    assert request({"Authorization": "Bearer " + token, "Host": "example.com"}) == 403
    assert request({"Authorization": "Bearer " + token}) == 200
    stalled = []
    try:
        for _ in range(16):
            conn = socket.create_connection(("127.0.0.1", port), timeout=2)
            conn.sendall(b"GET /health HTTP/1.1\r\nHost: localhost\r\n")
            stalled.append(conn)
        time.sleep(7)
        assert request({"Authorization": "Bearer " + token}) == 200
    finally:
        for conn in stalled:
            conn.close()
    print("HTTP bridge access checks passed")
finally:
    stop(proc)
