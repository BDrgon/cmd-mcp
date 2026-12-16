"""Run on an interactive Windows desktop with a built server executable."""
import json
import os
import pathlib
import subprocess
import sys

env = os.environ.copy()
env.pop('CMD_MCP_HTTP_PORT', None)
proc = subprocess.Popen([str(pathlib.Path(sys.argv[1]).resolve())], stdin=subprocess.PIPE,
                        stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, env=env)

def call(number, name, arguments):
    request = {'jsonrpc': '2.0', 'id': number, 'method': 'tools/call',
               'params': {'name': name, 'arguments': arguments}}
    proc.stdin.write(json.dumps(request) + '\n')
    proc.stdin.flush()
    result = json.loads(proc.stdout.readline())['result']
    if result.get('isError'):
        raise AssertionError(result)
    return json.loads(result['content'][0]['text'])

try:
    call(1, 'terminal_start', {'rows': 20})
    call(2, 'terminal_input', {'text': 'for /L %i in (1,1,4000) do @echo SCROLL_%i'})
    call(3, 'terminal_input', {'keys': ['enter']})
    result = call(4, 'terminal_wait', {'text': 'SCROLL_4000', 'timeout_ms': 10000})
    assert result['matched'], result
    result = call(5, 'terminal_read', {'history': 5000})
    history = '\n'.join(result['history'])
    assert 'SCROLL_1 ' in history, 'Early output was lost from scrollback'
    assert 'SCROLL_2000 ' in history, 'Middle output was lost from scrollback'
    print('Fast output preserved in scrollback')
    call(6, 'terminal_close', {})
finally:
    proc.stdin.close()
    proc.wait(timeout=10)
