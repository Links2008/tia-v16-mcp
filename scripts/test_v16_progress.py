"""Check the real stdio pipeline with a slow synthetic adapter, no TIA process."""
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
from tempfile import TemporaryDirectory

host = Path(sys.argv[1]).resolve()
fixture = Path(__file__).resolve().parent / 'fixtures' / 'SiemensMCPServer.Mcp.Fixture.csproj'
with TemporaryDirectory(prefix='v16-progress-') as directory:
    root = Path(directory)
    server = root / 'fixture'
    shutil.copytree(host.parent, server)
    assert not list(server.rglob('Siemens.Engineering*.dll'))
    subprocess.run(['dotnet', 'build', str(fixture), '-c', 'Release', '-p:HostDirectory=' + str(host.parent),
                    '-o', str(server), '--nologo', '-v', 'quiet'], check=True, timeout=90)
    exe = server / 'SiemensMCPServer.Mcp.Fixture.exe'
    shutil.copyfile(host.with_suffix('.exe.config'), exe.with_suffix('.exe.config'))
    (root / 'heartbeat-attach').touch()
    args = {'processId': 4242, 'expectedProjectPath': str(root / 'FixtureProject.ap15_1')}
    packets = [
        {'id': 1, 'method': 'initialize', 'params': {'protocolVersion': '2025-11-25', 'capabilities': {},
         'clientInfo': {'name': 'heartbeat-test', 'version': '1'}}},
        {'method': 'notifications/initialized', 'params': {}},
        {'id': 2, 'method': 'tools/call', 'params': {'name': 'tia_attach', 'arguments': args,
         '_meta': {'progressToken': 'test-token'}}},
        {'id': 3, 'method': 'tools/call', 'params': {'name': 'tia_attach', 'arguments': args}},
    ]
    import queue
    import threading
    inbox = queue.Queue()
    with (root / 'stderr.log').open('wb') as errors:
        process = subprocess.Popen([str(exe), '--artifact-root=' + str(root / 'artifacts'),
                                    '--settings-file=' + str(root / 'settings.json')],
                                   stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=errors,
                                   env={**os.environ, 'SIEMENS_FIXTURE_STATE': directory},
                                   creationflags=subprocess.CREATE_NO_WINDOW)
        def receive():
            for raw in process.stdout:
                inbox.put(json.loads(raw))
            inbox.put(None)

        threading.Thread(target=receive, daemon=True).start()
        try:
            for packet in packets:
                process.stdin.write((json.dumps({'jsonrpc': '2.0', **packet}) + '\n').encode())
                process.stdin.flush()
                if 'id' not in packet:
                    continue
                progress = []
                while True:
                    r = inbox.get(timeout=35)
                    assert r is not None, (root / 'stderr.log').read_text('utf-8', errors='replace')
                    if r.get('method') == 'notifications/progress':
                        progress.append(r['params'])
                    if r.get('id') == packet['id']:
                        assert 'result' in r and not r['result'].get('isError'), r
                        break
                if packet['id'] == 2:
                    assert any('Still waiting' in p.get('message', '') for p in progress), progress
                    assert all(p['progressToken'] == 'test-token' for p in progress)
                    assert [p['progress'] for p in progress] == sorted({p['progress'] for p in progress})
                if packet['id'] == 3:
                    assert not progress, progress
        finally:
            process.stdin.close()
            try:
                process.wait(timeout=15)
            except subprocess.TimeoutExpired:
                process.kill()
                process.wait(timeout=10)
                raise
    print('Progress token and no-token calls passed')
