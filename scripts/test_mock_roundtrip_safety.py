"""以冻结大包验证复制优化后的篡改、陈旧计划和失败原子性。"""
import argparse
import copy
import hashlib
import json
from pathlib import Path
import shutil
import time

import test_mock_protocol as protocol
from stress_mock_backend import StressClient, attach
from benchmark_mock_roundtrip import verify_input


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('executable', type=Path)
    parser.add_argument('--input', type=Path, required=True)
    parser.add_argument('--run-root', type=Path, required=True)
    options = parser.parse_args()
    root, frozen = options.run_root.resolve(), options.input.resolve()
    root.mkdir(parents=True, exist_ok=False)
    manifest = json.loads((frozen / 'input-manifest.json').read_text(encoding='utf-8'))
    verify_input(frozen, manifest)
    workspace = root / 'model'; workspace.mkdir()
    saved_path = workspace / 'project.mock-tia.json'
    shutil.copy2(frozen / 'initial.mock-tia.json', saved_path)
    initial = json.loads(saved_path.read_text(encoding='utf-8'))
    protocol.EXE = options.executable.resolve()
    client = StressClient(workspace); client.timeout = 600
    report = {'passed': False, 'simulation': True, 'nativeCompileVerified': False, 'checks': {}}
    started = time.monotonic()

    def read_root():
        return client.call('plc_read_object', plcId='PLC_1', path='')['fingerprint']

    def rejected(reply, expected_fingerprint, needle=None):
        assert reply.get('isError'), reply
        if needle:
            assert needle in str(reply), reply
        assert read_root() == expected_fingerprint

    try:
        project = attach(client)
        before = read_root()
        bad = root / 'bad-bundle'; shutil.copytree(frozen / 'bundle', bad)
        last_source = sorted(bad.rglob('*.scl'))[-1]
        original = last_source.read_bytes()
        last_source.write_text('FUNCTION "Broken" : Void\nBEGIN\n', encoding='utf-8')
        rejected(client.raw('plc_preview_import_bundle', plcId='PLC_1', path='', expectedFingerprint=before,
                            sourceDirectory=str(bad), overwrite=True), before, 'END')
        report['checks']['lateInvalidResourceDoesNotMutateProject'] = True
        assert json.loads(saved_path.read_text(encoding='utf-8')) == initial

        last_source.write_bytes(original)
        members = copy.deepcopy(manifest['files']); members[0]['sha256'] = '0' * 64
        (bad / 'transfer-manifest.json').write_text(json.dumps({'format': 'siemens-transfer-files-v1', 'files': members}), encoding='utf-8')
        rejected(client.raw('plc_preview_import_bundle', plcId='PLC_1', path='', expectedFingerprint=before,
                            sourceDirectory=str(bad), overwrite=True), before, 'hashes')
        report['checks']['corruptManifestRejected'] = True

        plan = client.call('plc_preview_import_bundle', plcId='PLC_1', path='', expectedFingerprint=before,
                           sourceDirectory=str(frozen / 'bundle'), overwrite=True)
        candidate = sorted((Path(plan['artifactDirectory']) / 'candidate-files').rglob('*.scl'))[-1]
        candidate_bytes = candidate.read_bytes()
        candidate.write_bytes(candidate_bytes + b'\n// tampered')
        rejected(client.raw('plc_apply_object_plan', planId=plan['planId'], candidateSha256=plan['candidateSha256']), before, 'changed')
        report['checks']['stagedPayloadTamperingRejected'] = True
        candidate.write_bytes(candidate_bytes)

        block_path = 'p:BlockGroup/p:Blocks/n:FC_Stress_0000'
        block = client.call('plc_read_object', plcId='PLC_1', path=block_path)
        old = next(a['value'] for a in block['state']['attributes'] if a['name'] == 'SourceCode')
        updated = old + '\n// 保留本轮显式修改'
        edit = client.call('plc_preview_object_edits', plcId='PLC_1', path=block_path, expectedFingerprint=block['fingerprint'],
                           edits=[{'attribute': 'SourceCode', 'expectedValue': old, 'newValue': updated}])
        client.call('plc_apply_object_plan', planId=edit['planId'], candidateSha256=edit['candidateSha256'])
        edited_fingerprint = read_root()
        assert edited_fingerprint != before
        rejected(client.raw('plc_apply_object_plan', planId=plan['planId'], candidateSha256=plan['candidateSha256']), edited_fingerprint)
        report['checks']['staleFullBundleCannotOverwriteNewEdit'] = True
        client.call('tia_save_project', expectedProjectPath=project)
        expected = copy.deepcopy(initial); expected['revision'] += 1
        resource = next(r for r in expected['resources'] if r['targetId'] == 'PLC_1' and r['path'] == block_path)
        resource['content'], resource['isConsistent'] = updated, False
        assert json.loads(saved_path.read_text(encoding='utf-8')) == expected
        report['checks']['allOtherResourcesAndDiskStatePreserved'] = True
        verify_input(frozen, manifest)
        report['passed'] = True
    except Exception as error:
        report['failure'] = str(error)
        raise
    finally:
        client.close()
        report['elapsedSeconds'] = round(time.monotonic() - started, 6)
        report['calls'] = client.records
        report['toolCalls'] = len(client.records)
        report['assemblySha256'] = hashlib.sha256(protocol.EXE.with_suffix('.dll').read_bytes()).hexdigest()
        (root / 'safety-report.json').write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding='utf-8')
        print(json.dumps({k: v for k, v in report.items() if k != 'calls'}, ensure_ascii=False))
    return 0


if __name__ == '__main__':
    raise SystemExit(main())
