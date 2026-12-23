"""Exercise the native V16 server through stdio, in a new isolated project per case."""
import argparse
import ctypes
import hashlib
import json
from pathlib import Path
import queue
import shutil
import subprocess
import threading
import xml.etree.ElementTree as ET

parser = argparse.ArgumentParser()
parser.add_argument('package', type=Path)
parser.add_argument('output', type=Path)
parser.add_argument('cases', nargs='+')
parser.add_argument('--preflight', action='store_true', help='Use read-only stdio, no TIA launch or attachment. Pass the directory containing the five archive readbacks.')
parser.add_argument('--readbacks', type=Path)
parser.add_argument('--phase-e-archives', type=Path, help='Retrieve and validate trusted Phase E test archives (<case>.zap16) in new copies.')
parser.add_argument('--job-memory-mib', type=int, default=4096, help='Per-run memory budget for the native test process tree.')
args = parser.parse_args()
if args.phase_e_archives and args.preflight:
    parser.error('The read-only preflight cannot open a test archive')
if not 1024 <= args.job_memory_mib <= 16384:
    parser.error('Select 1024..16384 MiB for the test job')
package = args.package.resolve()
output = args.output.resolve()
output.mkdir(parents=True, exist_ok=False)
user32 = ctypes.windll.user32
user32.GetForegroundWindow.restype = ctypes.c_void_p
stop = threading.Event()
foreground = set()


def monitor():
    while not stop.wait(0.05):
        pid = ctypes.c_ulong()
        user32.GetWindowThreadProcessId(ctypes.c_void_p(user32.GetForegroundWindow()), ctypes.byref(pid))
        foreground.add(pid.value)


class Client:
    def __init__(self, folder):
        self.folder = folder
        folder.mkdir()
        self.errors = (folder / 'stderr.log').open('wb')
        self.inbox = queue.Queue()
        self.sequence = 0
        settings = folder / 'settings.json'
        settings.write_text(json.dumps({'maxOwnedJobMemoryMiB': args.job_memory_mib}), encoding='utf-8')
        self.process = subprocess.Popen(
            [str(package / 'server/SiemensMCPServer.Mcp.exe'), '--tia-version=V16', *([] if args.preflight else ['--allow-writes']),
             f'--artifact-root={folder}', f'--settings-file={settings}'],
            stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=self.errors,
            cwd=package, creationflags=subprocess.CREATE_NO_WINDOW)
        threading.Thread(target=self.listen, daemon=True).start()

    def listen(self):
        try:
            for line in self.process.stdout:
                self.inbox.put(json.loads(line))
        finally:
            self.inbox.put(None)

    def request(self, method, params, notify=False):
        self.sequence += 1
        packet = {'jsonrpc': '2.0', 'method': method, 'params': params}
        if not notify:
            packet['id'] = self.sequence
        self.process.stdin.write((json.dumps(packet) + '\n').encode())
        self.process.stdin.flush()
        if notify:
            return
        while True:
            reply = self.inbox.get(timeout=240)
            if reply is None:
                raise RuntimeError('Host exited, see stderr.log')
            if reply.get('id') == self.sequence:
                if 'error' in reply:
                    raise RuntimeError(reply['error'])
                return reply['result']

    def start(self):
        self.request('initialize', {'protocolVersion': '2025-11-25', 'capabilities': {},
                                    'clientInfo': {'name': 'v16-native-acceptance', 'version': '1'}})
        self.request('notifications/initialized', {}, True)
        tools = self.request('tools/list', {})['tools']
        names = [entry['name'] for entry in tools]
        schema = next(t['inputSchema'] for t in tools if t['name']=='plc_preview_generate_source')
        options = {'replaceExistingSource', 'cleanupSourceAfterGenerate', 'targetGroup'}
        assert options <= schema['properties'].keys() and not options.intersection(schema.get('required', []))
        assert 'tia_create_offline_project' in names, 'Native headless project tool missing'
        assert 'tia_retrieve_offline_project' in names
        assert 'tia_find_module_types' in names
        assert 'tia_read_device_hardware' in names
        unsupported = {'tia_verify_coupled_scenarios','hmi_read_interactions','hmi_preview_interactions',
                       'hmi_apply_interactions','hmi_verify_scenarios','tia_verify_scenarios',
                       'tia_export_handover','tia_verify_handover'}
        assert not unsupported.intersection(names), unsupported.intersection(names)
        assert 'hmi_preview_generate_package' in names
        for hidden in sorted(unsupported):
            try:
                answer = self.request('tools/call', {'name':hidden,'arguments':{}})
            except RuntimeError as exc:
                assert 'not found' in str(exc).lower() or 'unknown tool' in str(exc).lower(), exc
            else:
                assert answer.get('isError') and ('not found' in str(answer).lower() or 'unknown tool' in str(answer).lower()), answer
        return names

    def call(self, tool, **params):
        print(self.folder.name, tool, flush=True)
        result = self.request('tools/call', {'name': tool, 'arguments': params})
        if result.get('isError'):
            raise RuntimeError(str(result['content'])[:1400])
        data = result['structuredContent']['result']
        (self.folder / f'{self.sequence:03d}-{tool}.json').write_text(
            json.dumps(data, ensure_ascii=False, indent=2), encoding='utf-8')
        return data

    def close(self):
        self.process.stdin.close()
        self.process.wait(timeout=90)
        self.errors.close()


devices = {
    'S71200': '6ES7 214-1AG40-0XB0/V4.4',
    'S71500': '6ES7 511-1AK02-0AB0/V2.8',
    'Basic': '6AV2 123-2GB03-0AX0/16.0.0.0',
    'Mobile': '6AV2 125-2GB03-0AX0/16.0.0.0',
    'Comfort': '6AV2 124-0JC01-0AX0/16.0.0.0',
}


fixtures = Path(__file__).resolve().parent / 'fixtures' / 'v16'
blocks = 'p:BlockGroup/p:Blocks'


def apply_plan(client, family, plan):
    return client.call(f'{family}_apply_object_plan', planId=plan['planId'], candidateSha256=plan['candidateSha256'])


def compile_software(client, target):
    tool = 'plc_compile' if 'plcId' in target else 'hmi_compile'
    result = client.call(tool, **target)
    print(result['state'], result['errors'], result['warnings'], flush=True)
    assert not result['downloadPerformed']
    if result['errors']:
        raise RuntimeError([m['description'] for m in result['messages'] if m['state'] == 'Error'])
    return result


def verify_plc(client):
    plc, = client.call('plc_list_targets')['plcs']
    assert plc['onlineState'] == 'Offline'
    target = {'plcId': plc['plcId']}
    def fingerprint(path):
        return client.call('plc_read_object', **target, path=path)['fingerprint']
    plan = client.call('plc_preview_xml_import', **target, path=blocks, expectedFingerprint=fingerprint(blocks),
                       candidateXml=(fixtures / 'Logic_LAD.xml').read_text('utf-8'), overwrite=False)
    apply_plan(client, 'plc', plan)
    compile_software(client, target)
    plan = client.call('plc_preview_generate_source', **target, expectedFingerprint=fingerprint(''),
                       sourceName='SampleSource', sourceLanguage='SCL', allowBlockReplacement=True,
                       sourceCode=(fixtures / 'Logic_SCL.scl').read_text('utf-8'))
    apply_plan(client, 'plc', plan)
    compile_software(client, target)
    return target


def verify_hmi(client, session):
    panel, = session['hmis']
    assert panel['family'] == 'classic'
    target = {'hmiId': panel['hmiId']}
    for filename, path in [('PanelTags.xml', 'p:TagFolder/p:TagTables'), ('Panel.xml', 'p:ScreenFolder/p:Screens')]:
        folder = client.folder / Path(filename).stem
        folder.mkdir()
        shutil.copyfile(fixtures / filename, folder / filename)
        read = client.call('hmi_read_object', **target, path=path)
        plan = client.call('hmi_preview_import', **target, path=path, expectedFingerprint=read['fingerprint'],
                           sourceDirectory=str(folder), overwrite=False)
        apply_plan(client, 'hmi', plan)
    return target


def check_block(client, target, language):
    name = 'Logic_' + language
    xml = client.call('plc_read_resource', **target, path=blocks + '/n:' + name)['xml']
    block = ET.fromstring(xml).find('SW.Blocks.FC')
    assert block.findtext('AttributeList/Name') == name
    assert block.findtext('AttributeList/ProgrammingLanguage') == language
    if language == 'LAD':
        parts = [part.get('Name') for part in block.findall('.//{*}Part')]
        assert parts == ['Contact', 'Contact', 'Coil'], parts
    else:
        assert 'Sample' in xml and '100' in xml
    (client.folder / (name + '.xml')).write_text(xml, encoding='utf-8')


def preflight():
    client = Client(output / 'stdio')
    try:
        names = client.start()
        versions = client.call('tia_list_versions')
        assert 'V16' in versions['compatibleEngineeringVersions'], 'V16 not discovered'
        denied = client.request('tools/call', {'name': 'tia_create_offline_project',
                                'arguments': {'projectName': '../invalid', 'typeIdentifier': ''}})
        assert denied.get('isError') and 'Writes are disabled' in str(denied), denied
        denied = client.request('tools/call', {'name': 'tia_retrieve_offline_project',
                                'arguments': {'archivePath': 'bad.zap16', 'expectedSha256': '0' * 64}})
        assert denied.get('isError') and 'Writes are disabled' in str(denied), denied
        detached = client.request('tools/call', {'name': 'tia_read_device_hardware',
                                 'arguments': {'deviceName': 'Test'}})
        assert detached.get('isError') and 'Attach to a project first' in str(detached), detached
        report = {'tools': sorted(names), 'writesDenied': True, 'projectImport': 'not-run',
                  'discovered': versions['compatibleEngineeringVersions'], 'mockToolsRejected': True,
                  'sources': {}, 'panels': {}}
        if (package / 'server/extensions/shared').is_dir():
            modules = client.call('tia_list_extensions')['modules']
            report['sharedModules'] = sorted(item['module'] for item in modules)
            assert {'comfort', 'plc', 'project'} <= set(report['sharedModules'])
            assert len({item['workerProcessId'] for item in modules}) == len(modules)
        def inspect(module, operation, **payload):
            return client.call('tia_read_extension', module=module, operation=operation,
                               argumentsJson=json.dumps(payload, ensure_ascii=False))['data']
        from test_v16_bridge import xref_query
        cross = inspect('plc', 'static_cross_references_v16', **xref_query())
        assert cross['staticAnalysisOnly'] and not cross['nativeCrossReference']
        assert {item['access'] for item in cross['page']['items']} == {'read','write','binding','declaration'}
        report['staticCrossReferences'] = cross
        generated = output / 'lad'
        generated.mkdir()
        for file in sorted((fixtures / 'lad').glob('*.xml')):
            xml = file.read_text('utf-8-sig')
            info = inspect('plc', 'inspect_lad_v16', xml=xml)
            net, = info['networks']
            assert net['templateEditable'] and not net['unknownParts'], file
            change = {'networkId': net['networkId'], 'texts': [
                {'field': 'Title', 'culture': 'zh-CN', 'expectedText': '', 'text': '测试 ' + file.stem},
                {'field': 'Comment', 'culture': 'zh-CN', 'expectedText': '', 'text': 'V16 demo'}]}
            if file.stem == 'Array':
                index, = net['indices']
                change['indices'] = [{**index, 'expectedValue': index['value'], 'value': 2}]
            declarations = [{'action':'add', 'section':section, 'name':'Extra' + section, 'dataType':'Int'}
                            for section in ['Input','Output','InOut','Temp'] + (['Static'] if info['blockType']=='SW.Blocks.FB' else [])]
            result = inspect('plc','edit_lad_v16',xml=xml,expectedSha256=info['sha256'],
                             networks=[change],declarations=declarations)
            assert not result['nativeCompileVerified']
            assert result['sha256'] == hashlib.sha256(result['xml'].encode()).hexdigest()
            (generated / file.name).write_text(result['xml'],encoding='utf-8')
        assert len(list(generated.glob('*.xml'))) == 18
        report['ladTemplates'] = 18
        import base64
        validation = inspect('comfort','validate_native_text_list',targetVersion='V16',
                             xmlBytesBase64=base64.b64encode((fixtures / 'DemoTexts.xml').read_bytes()).decode())
        assert validation['canPublish'], validation
        lists = output / 'classic' / 'TextLists'
        lists.mkdir(parents=True)
        shutil.copyfile(fixtures / 'DemoTexts.xml', lists / 'DemoTexts.xml')
        bundle = client.call('hmi_prepare_classic_export_bundle', sourceDirectory=str(lists.parent),
                             categories=['TextLists'], folderNames=[], targetVersion='V16',
                             selectedTextLists=['DemoTexts'])
        assert bundle['validation']['canPublish'] and bundle['validation']['targetVersion']=='V16', bundle
        assert (Path(bundle['artifactDirectory']) / 'export-index.json').is_file()
        report['v16TextList'] = True
        for file in ['Logic_SCL.scl', 'SampleType.udt', 'SampleData.db', 'ReadSample.scl']:
            path = fixtures / file
            code = path.read_text('utf-8-sig')
            data = inspect('plc', 'inspect_source', name=path.stem, language=path.suffix[1:].upper(),
                           code=code, allowBlockReplacement=False)
            assert data['source']['code'] == code and data['fileName'] == 'payload' + path.suffix
            report['sources'][file] = hashlib.sha256(code.encode()).hexdigest()
        for case in args.cases:
            if case.startswith('S7'):
                continue
            xml = (args.readbacks / case / 'Screen.xml').read_text('utf-8-sig')
            data = inspect('comfort', 'inspect_screen_drawing', xml=xml, culture='zh-CN')
            assert data['renderedItems'] == 4 and data['previewAvailable'] and not data['projectChanged']
            svg = ET.fromstring(data['svg'])
            assert svg.get('viewBox') == '0 0 800 480'
            labels = [n.text for n in svg.findall('.//{*}text')]
            assert '测试按钮' in labels and '[MCP_TestValue]' in labels, labels
            assert not any(data['issueCounts'].values()), data['issueCounts']
            for text in svg.findall('.//{*}text'):
                assert text.get('font-family').startswith('宋体,') and text.get('font-size') == '16'
                assert text.get('text-anchor') == ('middle' if text.text == '测试按钮' else 'start')
            (output / (case + '.svg')).write_text(data['svg'], encoding='utf-8')
            report['panels'][case] = {k: data[k] for k in ('sourceSha256', 'renderedItems', 'issueCounts', 'nativeRenderVerified')}
        (output / 'stdio.json').write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding='utf-8')
        print(len(names), 'tools, preflight passed')
    finally:
        client.close()


def verify_phase_e_archive(client, case):
    """Check saved Phase E fixtures in isolated V16 instances without downloading."""
    archive = (args.phase_e_archives / (case + '.zap16')).resolve(strict=True)
    digest = hashlib.sha256(archive.read_bytes()).hexdigest()
    session = client.call('tia_retrieve_offline_project', archivePath=str(archive), expectedSha256=digest)
    assert session['nativeApplicationLaunchedByThisSession'] and session['processId'] not in foreground
    path = session['projectPath']
    assert Path(path).resolve().is_relative_to(client.folder)
    client.call('tia_reopen_project', expectedProjectPath=path)
    expected = {'Word': ('UInt', '%MW10'), 'Real': ('Real', '%MD20'), 'Bool': ('Bool', '%M24.1'),
                'Int': ('Int', '%MW26'), 'DInt': ('DInt', '%MD28'), 'UInt': ('UInt', '%MW32'),
                'UDInt': ('UDInt', '%MD34'), 'Byte': ('USInt', '%MB38'), 'SInt': ('SInt', '%MB39'),
                'USInt': ('USInt', '%MB40'), 'DWord': ('UDInt', '%MD42'), 'Time': ('DInt', '%MD46'),
                'Date': ('UInt', '%MW50'), 'Char': ('USInt', '%MB52')}
    if case.startswith('S7'):
        plc, = client.call('plc_list_targets')['plcs']
        assert plc['onlineState'] == 'Offline'
        target = {'plcId': plc['plcId']}
        hw = client.call('tia_configure_hardware_advanced', action='inspect_hardware_advanced',
                         argumentsJson='{}', dryRun=True)
        assert hw['simulationDuringBlockCompilationEnabled']
        if case == 'S71200':
            hsc = next(i for i in hw['devices'][0]['items'] if i['name'] == 'HSC_1')
            assert hsc['addresses'][0]['startAddress'] == 900
        info = client.call('plc_manage_blocks', **target, action='inspect_supervisions',
                           argumentsJson='{}', dryRun=True)
        assert not info['truncated'] and not info['supervisionReadFailures']
        limited = client.call('plc_manage_blocks', **target, action='inspect_supervisions',
                              argumentsJson='{"maxBlocks":1}', dryRun=True)
        assert limited['truncated'] and limited['blockCount'] == 1 and limited.get('totalSupervisions') is None
        by_name = {b['name']: b for b in info['blocks']}
        fb = by_name['BlankFB']
        assert (fb['headerAuthor'], fb['headerFamily'], fb['headerVersion']) == ('Review', 'Demo', '1.2')
        for i in range(40, 47):
            assert by_name[f'TestFBD{i}']['language'] == 'FBD'
            assert by_name[f'ConvertedFB{i}']['language'] == 'SCL'
        assert by_name['TestLAD50']['language'] == 'LAD'
        export = client.call('plc_manage_blocks', **target, action='export_all_sources',
                             argumentsJson='{"includeCombinedText":true}', dryRun=True)
        assert not export['truncated'] and not export['combinedSourceTruncated']
        for item in export['exported']:
            file = Path(item['file']).resolve(strict=True)
            assert file.is_relative_to(client.folder)
            content = file.read_bytes()
            assert len(content) == item['bytes'] and hashlib.sha256(content).hexdigest() == item['sha256']
        limited = client.call('plc_manage_blocks', **target, action='export_all_sources',
                              argumentsJson='{"maxBlocks":1}', dryRun=True)
        assert limited['truncated'] and limited['exportedCount'] == 1
        sources = export['combinedSource']
        assert ':= 99;' in sources and 'INT_TO_REAL' in sources.upper()
        tags = client.call('plc_read_resource', **target, path='p:TagTableGroup/p:TagTables/n:MainTable')['xml']
        for tag in ET.fromstring(tags).findall('.//SW.Tags.PlcTag'):
            dt = tag.findtext('AttributeList/DataTypeName')
            _, address = expected.pop(dt)
            assert tag.findtext('AttributeList/Name') == 'Probe' + dt
            assert tag.findtext('AttributeList/LogicalAddress') == address
        assert not expected
    else:
        hmi, = session['hmis']
        target = {'hmiId': hmi['hmiId']}
        panel = client.call('hmi_read_classic_resource', **target, path='p:ScreenFolder/p:Screens/n:PanelTest')
        screen = ET.fromstring(panel['xml'])
        assert len(screen.findall(".//*[@CompositionName='ScreenItems']")) == 4
        assert screen.findtext('.//Hmi.Screen.IOField//Tag/Name') == 'MCP_TestValue'
        info = client.call('hmi_inspect_and_manage', **target, action='inspect_overview', argumentsJson='{}')
        assert '1 s' in info['cycles']
        if case == 'BasicLinked':
            assert 'BenchLink' in info['connections']
            xml = client.call('hmi_read_classic_resource', **target,
                              path='p:TagFolder/p:TagTables/n:PanelProbe')['xml']
            tags = ET.fromstring(xml).findall('.//Hmi.Tag.Tag')
            for tag in tags:
                dt = tag.findtext('LinkList/DataType/Name')
                hmi_type, address = expected.pop(dt)
                assert tag.findtext('AttributeList/Name') == 'Probe' + dt
                assert tag.findtext('AttributeList/LogicalAddress') == address
                assert tag.findtext('LinkList/HmiDataType/Name') == hmi_type
                assert tag.findtext('LinkList/Connection/Name') == 'BenchLink'
                assert tag.findtext('AttributeList/Coding') == ('IEEE754Float' if dt == 'Real' else 'Binary')
            assert not expected
        cycle = client.call('hmi_inspect_and_manage', **target, action='export_resource',
                            argumentsJson=json.dumps({'kind': 'cycle', 'name': '1 s'}))
        assert ET.fromstring(cycle['xml']).findtext('.//AttributeList/Name') == '1 s'
    result = compile_software(client, target)
    assert result['state'] == 'Success' and not result['warnings']
    assert result['saveRequiredBeforeDetach'] == result['projectModified']
    assert result['projectPath'] == path and not result['projectSaved']
    assert client.call('tia_save_project', expectedProjectPath=path)['projectSaved']
    assert not client.call('tia_get_status')['projectModified']
    detached = client.call('tia_detach')
    assert detached['nativeApplicationClosed'] and not detached['attached']
    assert session['processId'] not in foreground
    assert hashlib.sha256(archive.read_bytes()).hexdigest() == digest
    print(case, 'archive verified', digest, flush=True)


def verify(case):
    client = Client(output / case)
    try:
        client.start()
        if args.phase_e_archives:
            return verify_phase_e_archive(client, case)
        session = client.call('tia_create_offline_project', projectName='MCP_' + case,
                              typeIdentifier='OrderNumber:' + devices[case])
        assert session['nativeApplicationLaunchedByThisSession']
        assert session['processId'] not in foreground
        path = session['projectPath']
        catalog = client.call('tia_find_module_types', partialTypeIdentifier='OrderNumber:' + devices[case].split('/')[0])
        assert 'OrderNumber:' + devices[case] in catalog['typeIdentifiers']
        target = verify_plc(client) if case.startswith('S7') else verify_hmi(client, session)
        client.call('tia_save_project', expectedProjectPath=path)
        client.call('tia_reopen_project', expectedProjectPath=path)
        if 'plcId' in target:
            for language in ('LAD', 'SCL'):
                check_block(client, target, language)
        else:
            read = client.call('hmi_read_classic_resource', **target, path='p:ScreenFolder/p:Screens/n:PanelTest')
            screen = ET.fromstring(read['xml'])
            assert len(screen.findall(".//*[@CompositionName='ScreenItems']")) == 4
            assert screen.findtext('.//Hmi.Screen.IOField//Tag/Name') == 'MCP_TestValue'
        result = compile_software(client, target)
        client.call('tia_save_project', expectedProjectPath=path)
        archive = client.call('tia_archive_project', expectedProjectPath=path)
        saved = Path(shutil.copyfile(archive['archivePath'], client.folder / (case + '.zap16')))
        assert hashlib.sha256(saved.read_bytes()).hexdigest() == archive['sha256']
        client.call('tia_detach')
        assert session['processId'] not in foreground
        print(case, 'verified', result['state'], flush=True)
    finally:
        client.close()


if not set(args.cases) <= (set(devices) | ({'BasicLinked'} if args.phase_e_archives else set())):
    parser.error('Unknown device case')
if args.preflight:
    preflight()
    raise SystemExit(0)
threading.Thread(target=monitor, daemon=True).start()
failed = []
try:
    for case in args.cases:
        try:
            verify(case)
        except Exception as error:
            print(case, type(error).__name__, str(error), flush=True)
            failed.append(case)
finally:
    stop.set()
    (output / 'foreground-pids.json').write_text(json.dumps(sorted(foreground)), encoding='utf-8')
if failed:
    raise SystemExit('Failed: ' + ', '.join(failed))
