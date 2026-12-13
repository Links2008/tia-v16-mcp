"""通过真实 MCP 创建、核验并交付模拟工程版本包。"""
import argparse
import hashlib
import json
from pathlib import Path
import shutil
import time
import zipfile
import test_mock_protocol as protocol


def main():
    parser=argparse.ArgumentParser(description=__doc__);parser.add_argument('executable',type=Path);parser.add_argument('--root',type=Path,required=True)
    parser.add_argument('--seed',type=Path)
    args=parser.parse_args();root=args.root.resolve();root.mkdir(parents=True,exist_ok=False);protocol.EXE=args.executable.resolve()
    if args.seed:
        (root/'model').mkdir();shutil.copy2(args.seed.resolve(),root/'model/project.mock-tia.json')
    started=time.monotonic();report={'passed':False,'checks':{},'screenshots':0}
    client=protocol.MockClient(root/'model')
    def prepare(path):
        assert client.call('plc_compile',plcId='PLC_1')['errors']==0
        assert client.call('hmi_compile',hmiId='HMI_1')['errors']==0
        client.call('tia_save_project',expectedProjectPath=path)
    try:
        p=client.call('tia_list_processes')[0];path=p['projectPath'];client.call('tia_attach',processId=p['processId'],expectedProjectPath=path)
        client.call('tia_save_project',expectedProjectPath=path)
        assert client.raw('tia_export_handover',expectedProjectPath=path).get('isError')
        prepare(path);first=client.call('tia_export_handover',expectedProjectPath=path)
        verified=client.call('tia_verify_handover',archivePath=first['archivePath'],expectedArchiveSha256=first['sha256'],compareCurrentProject=True)
        assert verified['ok'] and verified['workspaceMatch'] and not verified['nativeCompileVerified']
        with zipfile.ZipFile(first['archivePath']) as archive:
            assert archive.testzip() is None
            manifest=json.loads(archive.read('handover-manifest.json'))
            assert len(json.loads(archive.read('io.json'))['io'])==4
            assert json.loads(archive.read('hmi-bindings.json'))['references']
            records=json.loads(archive.read('validation.json'))
            assert len(records)==3 and all(r['contentVersion']==first['contentVersion'] for r in records)
            for row in manifest['files']:assert hashlib.sha256(archive.read(row['path'])).hexdigest()==row['sha256']
        report['checks']['allMaterialsAndRecordsSameVersion']=True
        assert client.raw('tia_verify_handover',archivePath=first['archivePath'],expectedArchiveSha256='0'*64,compareCurrentProject=False).get('isError')
        resource='p:BlockGroup/p:Blocks/n:FC_Main';read=client.call('plc_read_object',plcId='PLC_1',path=resource)
        old=next(a['value'] for a in read['state']['attributes'] if a['name']=='SourceCode')
        plan=client.call('plc_preview_object_edits',plcId='PLC_1',path=resource,expectedFingerprint=read['fingerprint'],edits=[{'attribute':'SourceCode','expectedValue':old,'newValue':old+'\n// new handover version'}])
        client.call('plc_apply_object_plan',planId=plan['planId'],candidateSha256=plan['candidateSha256']);client.call('tia_save_project',expectedProjectPath=path)
        assert client.raw('tia_export_handover',expectedProjectPath=path).get('isError')
        different=client.call('tia_verify_handover',archivePath=first['archivePath'],expectedArchiveSha256=first['sha256'],compareCurrentProject=True)
        assert different['integrityVerified'] and not different['workspaceMatch'] and not different['ok']
        report['checks']['oldEvidenceAndWorkspaceMismatchRejected']=True
        prepare(path);second=client.call('tia_export_handover',expectedProjectPath=path)
        assert second['contentVersion']!=first['contentVersion']
        shutil.copy2(second['archivePath'],root/'示例工程交接包.zip')
        report['example']={**second,'archivePath':str(root/'示例工程交接包.zip')}
    finally:client.close()
    receiving=protocol.MockClient(root/'receiver',allow_writes=False)
    try:
        check=receiving.call('tia_verify_handover',archivePath=report['example']['archivePath'],expectedArchiveSha256=report['example']['sha256'],compareCurrentProject=False)
        assert check['integrityVerified'] and check['workspaceMatch'] is None and not check['signatureVerified']
        report['checks']['readonlyReceivingWithoutAttachment']=True;report['verification']=check
    finally:receiving.close()
    report['passed']=True;report['elapsedSeconds']=round(time.monotonic()-started,6);report['toolCalls']=len(protocol.CALLS);report['calls']=protocol.CALLS
    report['assemblySha256']=hashlib.sha256(protocol.EXE.with_suffix('.dll').read_bytes()).hexdigest()
    (root/'handover-protocol.json').write_text(json.dumps(report,ensure_ascii=False,indent=2),encoding='utf-8')
    (root/'示例工程交接包.sha256').write_text(report['example']['sha256']+'  示例工程交接包.zip\n',encoding='utf-8')
    print(json.dumps({k:v for k,v in report.items() if k!='calls'},ensure_ascii=False))


if __name__=='__main__':main()
