"""固定工程与回导包，按同一流程测量发布程序；保留每轮原始记录。"""
import argparse
import hashlib
import json
from pathlib import Path
import time

import test_mock_protocol as protocol
from stress_mock_backend import StressClient, attach, metrics


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def verify_input(root, manifest):
    assert digest(root / 'initial.mock-tia.json') == manifest['initialModelSha256']
    actual = sorted(p.relative_to(root / 'bundle').as_posix() for p in (root / 'bundle').rglob('*') if p.is_file())
    assert actual == sorted(row['path'] for row in manifest['files'])
    for row in manifest['files']:
        path = root / 'bundle' / row['path']
        assert path.stat().st_size == row['bytes'] and digest(path) == row['sha256']


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('executable', type=Path)
    parser.add_argument('--input', type=Path, required=True)
    parser.add_argument('--run-root', type=Path, required=True)
    parser.add_argument('--runs', type=int, default=3)
    options = parser.parse_args()
    assert 1 <= options.runs <= 5
    root, frozen = options.run_root.resolve(), options.input.resolve()
    root.mkdir(parents=True, exist_ok=False)
    manifest = json.loads((frozen / 'input-manifest.json').read_text(encoding='utf-8'))
    verify_input(frozen, manifest)
    initial_bytes = (frozen / 'initial.mock-tia.json').read_bytes()
    initial = json.loads(initial_bytes)
    index = json.loads((frozen / 'bundle/export-index.json').read_text(encoding='utf-8'))
    expected = {}
    for entry in index['entries']:
        files = list((frozen / 'bundle' / entry['sourceDirectory']).iterdir())
        assert len(files) == 1 and files[0].is_file()
        expected[entry['path']] = files[0].read_text(encoding='utf-8-sig')
    assert len(expected) == 1598 and len(initial['resources']) == 2000
    protocol.EXE = options.executable.resolve()
    report = {'passed': False, 'bundleSha256': manifest['bundleSha256'], 'initialModelSha256': manifest['initialModelSha256'],
              'executable': str(protocol.EXE), 'assemblySha256': digest(protocol.EXE.with_suffix('.dll')), 'runs': []}
    started = time.monotonic()

    def checkpoint():
        report['elapsedSeconds'] = round(time.monotonic() - started, 6)
        (root / 'benchmark.json').write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding='utf-8')

    for number in range(1, options.runs + 1):
        workspace = root / f'model-{number:02d}'
        workspace.mkdir()
        path = workspace / 'project.mock-tia.json'
        path.write_bytes(initial_bytes)
        assert digest(path) == manifest['initialModelSha256']
        client = StressClient(workspace)
        client.timeout = 600
        row = {'run': number, 'phases': {}}
        try:
            project_path = attach(client)
            client.phase = 'roundtrip'
            row['beforeProcess'] = metrics(client.process.pid)
            whole = time.monotonic()
            step = time.monotonic()
            exported = client.call('plc_export_objects', plcId='PLC_1', path='')
            row['phases']['exportSeconds'] = time.monotonic() - step
            assert exported['exportedResources'] == 1598
            current = client.call('plc_read_object', plcId='PLC_1', path='')
            step = time.monotonic()
            plan = client.call('plc_preview_import_bundle', plcId='PLC_1', path='', expectedFingerprint=current['fingerprint'],
                               sourceDirectory=str(frozen / 'bundle'), overwrite=True)
            row['phases']['previewSeconds'] = time.monotonic() - step
            step = time.monotonic()
            client.call('plc_apply_object_plan', planId=plan['planId'], candidateSha256=plan['candidateSha256'])
            row['phases']['applySeconds'] = time.monotonic() - step
            row['roundtripSeconds'] = time.monotonic() - whole
            row['importSeconds'] = row['phases']['previewSeconds'] + row['phases']['applySeconds']
            row['afterProcess'] = metrics(client.process.pid)
            client.phase = 'verify'
            client.call('tia_save_project', expectedProjectPath=project_path)
            saved = json.loads(path.read_text(encoding='utf-8'))
            assert len(saved['resources']) == 2000
            actual = {r['path']: r['content'] for r in saved['resources'] if r['targetId'] == 'PLC_1'}
            assert actual == expected
            assert [r for r in saved['resources'] if r['targetId'] == 'HMI_1'] == [r for r in initial['resources'] if r['targetId'] == 'HMI_1']
            row['finalStateSha256'] = digest(path)
            row['toolCalls'] = len(client.records)
            row['toolRoundTripSumSeconds'] = sum(r['seconds'] for r in client.records)
            row['passed'] = True
            report['runs'].append(row)
            (root / f'requests-{number:02d}.json').write_text(json.dumps(client.records, ensure_ascii=False, indent=2), encoding='utf-8')
            checkpoint()
            print(json.dumps(row, ensure_ascii=False), flush=True)
        except Exception as error:
            report['failure'] = str(error)
            checkpoint()
            raise
        finally:
            client.close()
    verify_input(frozen, manifest)
    assert len({r['finalStateSha256'] for r in report['runs']}) == 1
    report['passed'] = True
    checkpoint()
    return 0


if __name__ == '__main__':
    raise SystemExit(main())
