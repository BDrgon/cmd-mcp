"""Run on an interactive Windows desktop with a built server executable."""
import json
import os
import pathlib
import shutil
import subprocess
import sys
import tempfile

MODE_CHECK = r'''
import ctypes, sys
from ctypes import wintypes
k = ctypes.WinDLL("kernel32", use_last_error=True)
k.CreateFileW.restype = wintypes.HANDLE
k.CreateFileW.argtypes = [wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD, ctypes.c_void_p, wintypes.DWORD, wintypes.DWORD, wintypes.HANDLE]
k.GetConsoleMode.argtypes = [wintypes.HANDLE, ctypes.POINTER(wintypes.DWORD)]
k.CloseHandle.argtypes = [wintypes.HANDLE]
k.FreeConsole()
if not k.AttachConsole(int(sys.argv[1])):
    raise ctypes.WinError(ctypes.get_last_error())
title = ctypes.create_unicode_buffer(512)
if not k.GetConsoleTitleW(title, len(title)):
    raise ctypes.WinError(ctypes.get_last_error())
assert title.value == 'cmd-mcp - test-shell.exe', title.value
h = k.CreateFileW("CONIN$", 0x80000000, 3, None, 3, 0, None)
if h == wintypes.HANDLE(-1).value:
    raise ctypes.WinError(ctypes.get_last_error())
mode = wintypes.DWORD()
if not k.GetConsoleMode(h, ctypes.byref(mode)):
    raise ctypes.WinError(ctypes.get_last_error())
assert mode.value & 0x80 and not mode.value & 0x40, hex(mode.value)
k.CloseHandle(h)
k.FreeConsole()
'''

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
            subprocess.run([sys.executable, "-c", MODE_CHECK, str(proc.pid)], check=True)
            result = call(index * 3 + 2, "terminal_wait", {"text": "TOKEN_CHECK=", "timeout_ms": 5000})
            content = json.dumps(result)
            assert "TOKEN_CHECK=" in content and secret not in content, content
            call(index * 3 + 3, "terminal_close", {})
    print("Terminal environment and restart checks passed")
finally:
    proc.stdin.close()
    proc.wait(timeout=10)
