"""Run on an interactive Windows desktop with a built server executable."""
import json
import os
import pathlib
import shutil
import subprocess
import sys
import tempfile

secret = "test-secret-" + "x" * 32
env = os.environ.copy()
env["CMD_MCP_HTTP_TOKEN"] = secret
env.pop("CMD_MCP_HTTP_PORT", None)
proc = subprocess.Popen([str(pathlib.Path(sys.argv[1]).resolve())], stdin=subprocess.PIPE,
                        stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, env=env)

def call(number, name, arguments):
    request = {"jsonrpc": "2.0", "id": number, "method": "tools/call",
               "params": {"name": name, "arguments": arguments}}
    proc.stdin.write(json.dumps(request) + "\n")
    proc.stdin.flush()
    result = json.loads(proc.stdout.readline())["result"]
    if result.get("isError"):
        raise AssertionError(result)
    return result

try:
    with tempfile.TemporaryDirectory(prefix="cmd-mcp-test-") as directory:
        shutil.copyfile(os.environ["COMSPEC"], pathlib.Path(directory) / "test-shell.exe")
        for index in range(2):
            call(index * 3 + 1, "terminal_start", {
                "argv": ["test-shell.exe", "/d", "/c", "echo TOKEN_CHECK=%CMD_MCP_HTTP_TOKEN%"],
                "cwd": directory,
            })
            result = call(index * 3 + 2, "terminal_wait", {"text": "TOKEN_CHECK=", "timeout_ms": 5000})
            content = json.dumps(result)
            assert "TOKEN_CHECK=" in content and secret not in content, content
            call(index * 3 + 3, "terminal_close", {})
    print("Terminal environment and restart checks passed")
finally:
    proc.stdin.close()
    proc.wait(timeout=10)
