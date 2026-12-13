"""大型模拟工程、同连接并发和持续压力；不连接博途或实体 PLC。"""
import argparse
from collections import Counter
from concurrent.futures import Future, ThreadPoolExecutor
import copy
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import threading
import time
from urllib.parse import quote
import xml.etree.ElementTree as ET

import test_mock_protocol as protocol


class StressClient(protocol.MockClient):
    def __init__(self, workspace, allow_writes=True):
        self.mux_lock = threading.Lock()
        self.pending = {}
        self.dispatcher = None
        self.records = []
        self.phase = 'startup'
        self.timeout = 120
        super().__init__(workspace, allow_writes)

    def _route(self, message):
        if 'id' not in message:
            return
        with self.mux_lock:
            entry = self.pending.pop(message['id'], None)
            if entry is not None:
                future, meta = entry
                if meta is not None:
                    self.records.append({**meta, 'seconds': time.monotonic() - meta['started'],
                                         'error': 'error' in message or bool(message.get('result', {}).get('isError'))})
        if entry is not None and not future.done():
            future.set_result(message)

    def _fail_pending(self, error):
        with self.mux_lock:
            outstanding = list(self.pending.values())
            self.pending.clear()
        for future, meta in outstanding:
            if not future.done():
                future.set_exception(error)

    def _dispatch(self):
        try:
            while True:
                message = self.messages.get()
                if message is None:
                    raise EOFError('模拟宿主关闭了 stdio')
                if isinstance(message, Exception):
                    raise message
                self._route(message)
        except Exception as error:
            self._fail_pending(error)

    def request(self, method, params, notification=False):
        with self.mux_lock:
            if self.dispatcher is None:
                self.dispatcher = threading.Thread(target=self._dispatch, daemon=True)
                self.dispatcher.start()
            self.next_id += 1
            identifier = self.next_id
            packet = {'jsonrpc': '2.0', 'method': method, 'params': params}
            future = Future()
            if not notification:
                packet['id'] = identifier
                meta = {'tool': params['name'], 'started': time.monotonic(), 'phase': self.phase} if method == 'tools/call' else None
                self.pending[identifier] = (future, meta)
            try:
                self.process.stdin.write((json.dumps(packet, ensure_ascii=False) + '\n').encode('utf-8'))
                self.process.stdin.flush()
            except Exception:
                self.pending.pop(identifier, None)
                raise
        return identifier, future

    def send(self, method, params, notification=False):
        _, future = self.request(method, params, notification)
        if notification:
            return None
        response = future.result(self.timeout)
        result = response.get('result', {'isError': True, 'content': [{'text': json.dumps(response.get('error'), ensure_ascii=False)}]})
        return result


def attach(client):
    process = client.call('tia_list_processes')[0]
    client.call('tia_attach', processId=process['processId'], expectedProjectPath=process['projectPath'])
    return process['projectPath']


def self_test():
    client = StressClient.__new__(StressClient)
    client.mux_lock = threading.Lock()
    client.records = []
    a, b = Future(), Future()
    client.pending = {1: (a, None), 2: (b, None)}
    client._route({'id': 2, 'result': 'second'})
    assert b.result() == {'id': 2, 'result': 'second'} and not a.done()
    client._route({'method': 'notifications/progress'})
    client._route({'id': 1, 'result': 'first'})
    assert a.result()['result'] == 'first' and not client.pending
    c = Future(); client.pending[3] = (c, None)
    client._fail_pending(EOFError('closed'))
    assert isinstance(c.exception(), EOFError) and not client.pending


def make_large_state(seed, resources, controls):
    state = copy.deepcopy(seed)
    templates = state['resources']
    scl = next(r for r in templates if r['format'] == 'scl')
    screen = next(r for r in templates if r['nativeType'].endswith('.Screen.Screen'))
    additional = resources - len(templates)
    screens = min(400, max(1, additional // 4))
    blocks = additional - screens
    for index in range(blocks):
        item = copy.deepcopy(scl)
        item['name'] = f'FC_Stress_{index:04d}'
        item['path'] = 'p:BlockGroup/p:Blocks/n:' + quote(item['name'], safe='')
        item['content'] = f'FUNCTION "{item["name"]}" : Void\n// 大型合成工程 {index}\nBEGIN\n    ;\nEND_FUNCTION\n'
        item['isConsistent'] = False
        templates.append(item)
    for index in range(screens):
        item = copy.deepcopy(screen)
        item['name'] = f'StressScreen_{index:04d}'
        item['path'] = 'p:ScreenFolder/p:Screens/n:' + item['name']
        document = ET.fromstring(item['content'])
        fields = document.find('./Hmi.Screen.Screen/AttributeList')
        fields.find('Name').text = item['name']
        fields.find('Number').text = str(index + 2)
        container = document.find('.//Hmi.Screen.ScreenLayer/ObjectList')
        prototype = copy.deepcopy(container.find('Hmi.Screen.IOField'))
        container.clear()
        for control_index in range(controls):
            control = copy.deepcopy(prototype)
            control.set('ID', format(control_index + 2, 'X'))
            attrs = control.find('AttributeList')
            attrs.find('Name').text = f'Field_{control_index}'
            attrs.find('Left').text = str((control_index % 8) * 95)
            attrs.find('Top').text = str((control_index // 8) * 35)
            attrs.find('Width').text = '90'
            container.append(control)
        item['content'] = ET.tostring(document, encoding='unicode')
        item['isConsistent'] = False
        templates.append(item)
    assert len(templates) == resources
    assert len({(r['targetId'], r['path']) for r in templates}) == resources
    assert sum(len(r['content']) for r in templates) <= 16 * 1024 * 1024
    state['name'] = '大型压力测试合成工程'
    return state, {'resources': resources, 'addedPlcBlocks': blocks, 'addedScreens': screens,
                   'controlsPerAddedScreen': controls, 'totalContentCharacters': sum(len(r['content']) for r in templates)}


def metrics(pid):
    powershell = shutil.which('pwsh.exe') or 'powershell.exe'
    script = f"$p = Get-Process -Id {int(pid)} -ErrorAction Stop; [pscustomobject]@{{pid=$p.Id;workingSet=$p.WorkingSet64;privateBytes=$p.PrivateMemorySize64;handles=$p.HandleCount;threads=$p.Threads.Count;cpuSeconds=$p.CPU}} | ConvertTo-Json -Compress"
    result = subprocess.run([powershell, '-NoProfile', '-Command', script], capture_output=True, text=True, encoding='utf-8', timeout=15,
                            creationflags=subprocess.CREATE_NO_WINDOW if os.name == 'nt' else 0)
    if result.returncode:
        raise RuntimeError(result.stderr)
    return json.loads(result.stdout)


def lower_priority(pid):
    powershell = shutil.which('pwsh.exe') or 'powershell.exe'
    subprocess.run([powershell, '-NoProfile', '-Command', f"(Get-Process -Id {int(pid)}).PriorityClass = 'BelowNormal'"],
                   capture_output=True, timeout=15, creationflags=subprocess.CREATE_NO_WINDOW if os.name == 'nt' else 0, check=True)


def result_data(response):
    if 'error' in response:
        return None, json.dumps(response['error'])
    result = response['result']
    if result.get('isError'):
        return None, '\n'.join(c.get('text', '') for c in result.get('content', []))
    wrapped = result['structuredContent']['result']
    assert wrapped['simulation'] is True and wrapped['nativeCompileVerified'] is False
    return wrapped['data'], None


def concurrent_wave(client, count, heavy=False):
    pending = []
    for index in range(count):
        if heavy:
            name, arguments = 'plc_read_object', {'plcId': 'PLC_1', 'path': ''}
        else:
            name, arguments = 'tia_read_extension', {'module': 'plc', 'operation': 'inspect_source', 'argumentsJson': json.dumps({
                'name': f'request_{index}', 'language': 'SCL', 'code': '// unique 中文 ' + str(index), 'allowBlockReplacement': False})}
        started = time.monotonic()
        _, future = client.request('tools/call', {'name': name, 'arguments': arguments})
        pending.append((index, started, future))
    latencies, accepted, rejected = [], 0, 0
    for index, started, future in pending:
        data, error = result_data(future.result(120))
        latencies.append(time.monotonic() - started)
        if error:
            assert 'queue is full' in error, error
            rejected += 1
        else:
            accepted += 1
            if not heavy:
                assert data['source']['name'] == f'request_{index}'
    return {'sent': count, 'accepted': accepted, 'expectedOverloadRejections': rejected, 'maximumRoundTripSeconds': round(max(latencies), 4)}


def read(client, path=''):
    return client.call('plc_read_object', plcId='PLC_1', path=path)


def edit_source(client, path, code):
    before = read(client, path)
    old = next(v['value'] for v in before['state']['attributes'] if v['name'] == 'SourceCode')
    plan = client.call('plc_preview_object_edits', plcId='PLC_1', path=path, expectedFingerprint=before['fingerprint'],
                       edits=[{'attribute': 'SourceCode', 'expectedValue': old, 'newValue': code}])
    return client.call('plc_apply_object_plan', planId=plan['planId'], candidateSha256=plan['candidateSha256'])


def write_race(client, path, block_name):
    before = read(client, path)
    old = next(v['value'] for v in before['state']['attributes'] if v['name'] == 'SourceCode')
    plans = [client.call('plc_preview_object_edits', plcId='PLC_1', path=path, expectedFingerprint=before['fingerprint'],
                         edits=[{'attribute': 'SourceCode', 'expectedValue': old,
                                 'newValue': f'FUNCTION "{block_name}" : Void\nBEGIN\n// race {i}\nEND_FUNCTION'}]) for i in range(2)]
    pending = [client.request('tools/call', {'name': 'plc_apply_object_plan', 'arguments': {
        'planId': p['planId'], 'candidateSha256': p['candidateSha256']}})[1] for p in plans]
    results = [result_data(f.result(120)) for f in pending]
    assert sum(error is None for _, error in results) == 1
    return {'applied': 1, 'staleRejected': 1}


def edit_hmi(client, index):
    path = 'p:ScreenFolder/p:Screens/n:Main'
    before = client.call('hmi_read_classic_resource', hmiId='HMI_1', path=path)
    old = ET.fromstring(before['xml']).find('./Hmi.Screen.Screen/AttributeList/BackColor').text
    plan = client.call('tia_preview_extension', module='comfort', operation='edit_xml', targetId='HMI_1', path=path,
        expectedFingerprint=before['fingerprint'], argumentsJson=json.dumps({'edits': [{
            'xPath': '/Document/Hmi.Screen.Screen/AttributeList/BackColor', 'expectedValue': old, 'newValue': str(index + 1)}]}))
    client.call('tia_apply_extension_plan', planId=plan['planId'], candidateSha256=plan['candidateSha256'])


def summarize(records):
    values = sorted(row['seconds'] for row in records)
    return {'calls': len(values), 'errors': sum(row['error'] for row in records),
            'p50Milliseconds': round(values[len(values) // 2] * 1000, 3) if values else 0,
            'p95Milliseconds': round(values[min(len(values) - 1, int(len(values) * .95))] * 1000, 3) if values else 0,
            'maximumMilliseconds': round(max(values) * 1000, 3) if values else 0,
            'byTool': dict(Counter(row['tool'] for row in records)),
            'byPhase': dict(Counter(row['phase'] for row in records)),
            'errorsByPhase': dict(Counter(row['phase'] for row in records if row['error']))}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('executable', type=Path, nargs='?')
    parser.add_argument('--run-root', type=Path)
    parser.add_argument('--resources', type=int, default=2000)
    parser.add_argument('--controls', type=int, default=40)
    parser.add_argument('--duration-seconds', type=int, default=900)
    parser.add_argument('--parallelism', type=int, default=8)
    parser.add_argument('--self-test', action='store_true')
    options = parser.parse_args()
    self_test()
    if options.self_test:
        print('Multiplexed response/EOF self-check passed.')
        return 0
    if not options.executable or not options.run_root or not 65 <= options.resources <= 2000 or not 1 <= options.parallelism <= 32 or not 1 <= options.controls <= 80 or not 0 <= options.duration_seconds <= 7200:
        parser.error('需要 executable、全新 run-root，资源65..2000、并发1..32、控件1..80、持续0..7200秒。')
    protocol.EXE = options.executable.resolve()
    root = options.run_root.resolve()
    root.mkdir(parents=True, exist_ok=False)
    workspace = root / 'model'
    report = {'backend': 'mock', 'simulation': True, 'nativeCompileVerified': False, 'passed': False, 'phases': {}, 'samples': [],
              'executableSha256': hashlib.sha256(protocol.EXE.read_bytes()).hexdigest(),
              'assemblySha256': hashlib.sha256(protocol.EXE.with_suffix('.dll').read_bytes()).hexdigest()}
    client = None; clients = []
    started = time.monotonic()

    def start(path, phase):
        instance = StressClient(path); instance.phase = phase; clients.append(instance); return instance

    def all_records():
        return [row for instance in clients for row in instance.records]

    def checkpoint(stage):
        report['stage'] = stage
        report['elapsedSeconds'] = round(time.monotonic() - started, 3)
        report['traffic'] = summarize(all_records())
        report['soakTraffic'] = summarize([row for row in all_records() if row['phase'] == 'soak'])
        (root / 'stress-report.json').write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding='utf-8')
        print(json.dumps({'stage': stage, 'elapsedSeconds': report['elapsedSeconds'], 'calls': len(all_records())}, ensure_ascii=False), flush=True)

    try:
        client = start(workspace, 'seed')
        project_path = attach(client)
        client.call('tia_save_project', expectedProjectPath=project_path)
        client.close(); client = None
        seed = json.loads(Path(project_path).read_text(encoding='utf-8'))
        state, dimensions = make_large_state(seed, options.resources, options.controls)
        Path(project_path).write_text(json.dumps(state, ensure_ascii=False), encoding='utf-8')
        report['model'] = dimensions
        load_started = time.monotonic()
        client = start(workspace, 'large-model'); lower_priority(client.process.pid); attach(client)
        report['phases']['loadSeconds'] = round(time.monotonic() - load_started, 3)
        for target, tool in (('PLC_1', 'plc_compile'), ('HMI_1', 'hmi_compile')):
            compile_started = time.monotonic()
            result = client.call(tool, **({'plcId': target} if target == 'PLC_1' else {'hmiId': target}))
            assert result['errors'] == 0, result
            report['phases'][tool] = {'wallSeconds': round(time.monotonic() - compile_started, 3), 'reportedMilliseconds': result['durationMilliseconds']}
        client.call('tia_save_project', expectedProjectPath=project_path)
        checkpoint('large-model-loaded-and-validated')
        block_name = 'FC_Stress_0000'
        path = 'p:BlockGroup/p:Blocks/n:' + block_name
        client.phase = 'concurrency'
        report['phases']['concurrentCorrelation'] = concurrent_wave(client, 32)
        report['phases']['overload'] = concurrent_wave(client, 96, heavy=True)
        report['phases']['writeRace'] = write_race(client, path, block_name)
        duplicate = subprocess.run([str(protocol.EXE), '--mock', '--workspace', str(workspace)],
            stdin=subprocess.DEVNULL, capture_output=True, timeout=15,
            creationflags=subprocess.CREATE_NO_WINDOW if os.name == 'nt' else 0)
        assert duplicate.returncode != 0 and b'.mock-tia.lock' in duplicate.stderr, (duplicate.returncode, duplicate.stderr)
        report['phases']['sameWorkspaceRejected'] = True
        other = start(root / 'other-model', 'isolation')
        try:
            attach(other)
            assert len(other.call('plc_read_object', plcId='PLC_1', path='p:BlockGroup/p:Blocks')['state']['children']) == 2
            assert len(read(client, 'p:BlockGroup/p:Blocks')['state']['children']) == dimensions['addedPlcBlocks'] + 2
            report['phases']['independentWorkspaces'] = True
        finally:
            other.close()
        checkpoint('concurrency-and-isolation-passed')
        client.phase = 'large-roundtrip'
        before_code = client.call('plc_read_resource', plcId='PLC_1', path=path)['sourceCode']
        roundtrip_started = time.monotonic()
        exported = client.call('plc_export_objects', plcId='PLC_1', path='')
        plan = client.call('plc_preview_import_bundle', plcId='PLC_1', path='', expectedFingerprint=read(client)['fingerprint'],
                           sourceDirectory=exported['artifactDirectory'], overwrite=True)
        client.call('plc_apply_object_plan', planId=plan['planId'], candidateSha256=plan['candidateSha256'])
        assert client.call('plc_read_resource', plcId='PLC_1', path=path)['sourceCode'] == before_code
        report['phases']['largeExportReimport'] = {'seconds': round(time.monotonic() - roundtrip_started, 3), 'resources': exported['exportedResources']}
        before_limit = read(client)['fingerprint']
        overflow = client.call('plc_preview_generate_source', plcId='PLC_1', expectedFingerprint=before_limit, sourceName='OverLimit',
                               sourceLanguage='SCL', sourceCode='FUNCTION "FC_OverLimit" : Void\nBEGIN\nEND_FUNCTION', allowBlockReplacement=True)
        rejected = client.raw('plc_apply_object_plan', planId=overflow['planId'], candidateSha256=overflow['candidateSha256'])
        assert rejected.get('isError') and read(client)['fingerprint'] == before_limit
        report['phases']['modelLimitRejectedWithoutMutation'] = True
        checkpoint('large-roundtrip-and-boundary-passed')
        soak_started = time.monotonic(); next_sample = 0; iteration = 0
        client.phase = 'soak'
        report['soakRequestedSeconds'] = options.duration_seconds
        with ThreadPoolExecutor(max_workers=options.parallelism) as executor:
            while time.monotonic() - soak_started < options.duration_seconds:
                wave = [executor.submit(read, client, path if i % 2 else 'p:BlockGroup/p:Blocks') for i in range(options.parallelism)]
                for future in wave:
                    future.result(120)
                if iteration % 20 == 0:
                    edit_source(client, path, f'FUNCTION "{block_name}" : Void\nBEGIN\n// soak {iteration}\nEND_FUNCTION')
                if iteration % 40 == 0:
                    edit_hmi(client, iteration)
                if iteration % 120 == 0:
                    assert client.call('plc_compile', plcId='PLC_1')['errors'] == 0
                    assert client.call('hmi_compile', hmiId='HMI_1')['errors'] == 0
                    client.call('tia_save_project', expectedProjectPath=project_path)
                    client.call('tia_reopen_project', expectedProjectPath=project_path)
                elapsed = time.monotonic() - soak_started
                if elapsed >= next_sample:
                    sample = metrics(client.process.pid); sample['soakSeconds'] = round(elapsed, 3)
                    if sample['privateBytes'] > 1536 * 1024 * 1024:
                        raise AssertionError('自建测试服务超过 1.5 GiB 私有内存保护阈值，终止本次压力。')
                    report['samples'].append(sample); next_sample = elapsed + 30
                    checkpoint('soak-running')
                iteration += 1
                time.sleep(.5)
        report['soakActualSeconds'] = round(time.monotonic() - soak_started, 3)
        client.phase = 'final-save'
        final_code = client.call('plc_read_resource', plcId='PLC_1', path=path)['sourceCode']
        hmi_path = 'p:ScreenFolder/p:Screens/n:Main'
        final_hmi = client.call('hmi_read_classic_resource', hmiId='HMI_1', path=hmi_path)['xml']
        client.call('tia_save_project', expectedProjectPath=project_path)
        final_state = json.loads(Path(project_path).read_text(encoding='utf-8'))
        client.close()
        client = start(workspace, 'restart'); attach(client)
        assert client.call('plc_read_resource', plcId='PLC_1', path=path)['sourceCode'] == final_code
        assert client.call('hmi_read_classic_resource', hmiId='HMI_1', path=hmi_path)['xml'] == final_hmi
        client.call('tia_save_project', expectedProjectPath=project_path)
        persisted = json.loads(Path(project_path).read_text(encoding='utf-8'))
        assert len(persisted['resources']) == options.resources and persisted == final_state
        report['phases']['restartContentPreserved'] = True
        report['phases']['restartHmiAndAllResourcesPreserved'] = True
        report['passed'] = True
        checkpoint('completed')
        (root / 'requests.jsonl').write_text(''.join(json.dumps(row, ensure_ascii=False) + '\n' for row in all_records()), encoding='utf-8')
        return 0
    except Exception as error:
        report['failure'] = str(error)
        if client is not None:
            report['stderrTail'] = b''.join(client.stderr[-20:]).decode('utf-8', 'replace')
        checkpoint('failed')
        raise
    finally:
        if client is not None:
            client.close()


if __name__ == '__main__':
    raise SystemExit(main())
