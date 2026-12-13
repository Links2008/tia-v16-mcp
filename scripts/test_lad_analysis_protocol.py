"""通过模拟与离线发布进程验证新分析工具；只读模式和合成数据。"""
import argparse
from concurrent.futures import ThreadPoolExecutor
import hashlib
import json
from pathlib import Path
import time
import xml.etree.ElementTree as ET

import test_mock_protocol as mock
import test_offline_protocol as offline
from stress_mock_backend import StressClient, attach
from test_v16_protocol import LAD, SCREEN, TABLE


def symbol(name):
    return {'scope': 'GlobalVariable', 'components': [name]}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--mock', type=Path, required=True)
    parser.add_argument('--offline', type=Path, required=True)
    parser.add_argument('--root', type=Path, required=True)
    options = parser.parse_args()
    root = options.root.resolve(); root.mkdir(parents=True, exist_ok=False)
    started = time.monotonic()
    mock.EXE = options.mock.resolve()
    report = {'passed': False, 'readOnlyMode': True, 'screenshots': 0, 'checks': {}, 'examples': {}}
    client = StressClient(root / 'model', allow_writes=False)
    client.phase = 'analysis'

    def call(operation, arguments):
        return client.call('tia_read_extension', module='plc', operation=operation,
                           argumentsJson=json.dumps(arguments, ensure_ascii=False))

    def raw(operation, arguments):
        return client.raw('tia_read_extension', module='plc', operation=operation,
                          argumentsJson=json.dumps(arguments, ensure_ascii=False))

    common = {'xml': LAD, 'expectedSha256': hashlib.sha256(LAD.encode()).hexdigest(), 'target': symbol('Motor')}
    diagnostic = {**common, 'snapshot': [{**symbol('Start'), 'value': False}, {**symbol('Motor'), 'value': False}]}
    second = ET.fromstring(LAD)
    second.find('./SW.Blocks.FC/AttributeList/Name').text = 'Indicator'
    second.find('./SW.Blocks.FC/AttributeList/Number').text = '11'
    accesses = second.findall('.//{*}Access')
    accesses[0].find('.//{*}Component').set('Name', 'Motor')
    accesses[1].find('.//{*}Component').set('Name', 'Lamp')
    indicator = ET.tostring(second, encoding='unicode')
    table = TABLE.replace('PrototypeTag', 'MotorTag').replace('<Name>PLC</Name>', '<Name>PLC_Connection</Name>').replace('<Name>Counter</Name>', '<Name>Motor</Name>').replace('<Name>Int</Name>', '<Name>Bool</Name>')
    hmi = {'resources': [{'hmiId': 'HMI_1', 'path': 'tags.xml', 'xml': table},
                         {'hmiId': 'HMI_1', 'path': 'screen.xml', 'xml': SCREEN.replace('PrototypeTag', 'MotorTag')}],
           'connectionMappings': [{'hmiId': 'HMI_1', 'connection': 'PLC_Connection', 'controllerId': 'PLC_1'}], 'exportReportedComplete': True}
    impact = {'controllerId': 'PLC_1', 'before': [{'id': 'main', 'xml': LAD}, {'id': 'indicator', 'xml': indicator}],
              'after': [{'id': 'main', 'xml': LAD.replace('Name="Start"', 'Name="Enable"')}, {'id': 'indicator', 'xml': indicator}], 'hmi': hmi}
    try:
        attach(client)
        assert client.call('tia_list_versions')['writesEnabled'] is False
        before = client.call('plc_read_object', plcId='PLC_1', path='')['fingerprint']
        modules = client.call('tia_list_extensions')['modules']
        names = {op['name'] for module in modules if module['module'] == 'plc' for op in module['operations']}
        assert {'trace_lad_v16', 'diagnose_lad_v16', 'change_impact_lad_v16'} <= names
        blocked = call('diagnose_lad_v16', diagnostic)
        assert blocked['status'] == 'blocked' and not blocked['runtimeVerified'] and not blocked['programMatchVerified']
        missing = call('diagnose_lad_v16', {**common, 'snapshot': [{**symbol('Motor'), 'value': False}]})
        assert missing['status'] == 'unknown' and missing['missingSymbols']
        assert raw('diagnose_lad_v16', {**diagnostic, 'expectedSha256': '0' * 64}).get('isError')
        assert raw('diagnose_lad_v16', {**diagnostic, 'readOnline': True}).get('isError')
        report['checks']['diagnosisMissingAndStaleGuards'] = True
        traced = call('trace_lad_v16', common)
        assert traced['sites'][0]['role'] == 'write' and any(d['symbol']['components'] == ['Start'] for d in traced['dependencies'])
        changed = call('change_impact_lad_v16', impact)
        assert {'Motor', 'Lamp'} <= {r['symbol']['components'][0] for r in changed['affectedSymbols']}
        assert any(r['resourcePath'] == 'screen.xml' for r in changed['affectedHmi'])
        assert all(r['nativeBindingVerified'] is False for r in changed['affectedHmi'])
        report['checks']['referencesAndPlcHmiImpact'] = True
        with ThreadPoolExecutor(max_workers=8) as pool:
            results = list(pool.map(lambda _: call('diagnose_lad_v16', diagnostic)['status'], range(128)))
        assert results == ['blocked'] * 128
        assert client.call('plc_read_object', plcId='PLC_1', path='')['fingerprint'] == before
        report['checks']['parallelReads128AndProjectUnchanged'] = True
        report['examples'] = {'diagnosis': blocked, 'trace': traced, 'impact': changed}
    finally:
        client.close()
    offline.EXE = options.offline.resolve()
    wire = offline.OfflineProtocolTests
    wire.setUpClass()
    try:
        for name, args in [('trace_lad_v16', common), ('diagnose_lad_v16', diagnostic), ('change_impact_lad_v16', impact)]:
            described = wire.call('siemens_offline_describe', operation=name)
            assert not described.get('isError')
            response = wire.call('siemens_offline_analyze', operation=name, input=json.dumps(args, ensure_ascii=False))
            assert not response.get('isError'), response
            envelope = response['structuredContent']
            assert envelope['nativeOperationsPerformed'] is False and envelope['result']['readOnly'] is True
        assert wire.call('siemens_offline_analyze', operation='tia_save_project', input='{}').get('isError')
        report['checks']['offlineSerializedRoutesAndWriteRejection'] = True
    finally:
        wire.close()
    report['passed'] = True
    report['elapsedSeconds'] = round(time.monotonic() - started, 6)
    report['mockCalls'] = client.records
    report['mockToolCalls'] = len(client.records)
    report['offlineToolCalls'] = 7
    report['mockAssemblySha256'] = hashlib.sha256(mock.EXE.with_suffix('.dll').read_bytes()).hexdigest()
    report['offlineAssemblySha256'] = hashlib.sha256(offline.EXE.with_suffix('.dll').read_bytes()).hexdigest()
    (root / 'analysis-protocol.json').write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding='utf-8')
    for name, value in {'diagnose-input.json': diagnostic, 'impact-input.json': impact}.items():
        (root / name).write_text(json.dumps(value, ensure_ascii=False, indent=2), encoding='utf-8')
    print(json.dumps({k: v for k, v in report.items() if k not in ('mockCalls', 'examples')}, ensure_ascii=False))
    return 0


if __name__ == '__main__':
    raise SystemExit(main())
