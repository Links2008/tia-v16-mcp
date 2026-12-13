"""验证工程内HMI生成、跨PLC版本保护、原子应用和交接。"""
import argparse
import copy
import hashlib
import json
from pathlib import Path
import shutil
import time
import test_mock_protocol as protocol

def specification():
    def edit(path,old,new):return {'xPath':path,'expectedValue':old,'newValue':new}
    return {'resources':[
        {'templatePath':'p:ScreenFolder/p:Screens/n:Main','name':'Operation','keepTemplateMembers':False,
         'edits':[edit('//Hmi.Screen.Screen/AttributeList/Number','1','2')],
         'members':[{'prototype':'PrototypeField','name':'CountValue','edits':[edit('//Left','10','200'),edit('//Tag/Name','Count','NewCount')]},
                    {'prototype':'PrototypeButton','name':'RunButton','edits':[edit('//Left','10','200'),edit('//Text','启动','运行')]}]},
        {'templatePath':'p:TagFolder/p:TagTables/n:DefaultTags','name':'OperationTags','keepTemplateMembers':False,
         'members':[{'prototype':'Count','name':'NewCount','edits':[]}]}
    ]}

def main():
    parser=argparse.ArgumentParser(description=__doc__);parser.add_argument('executable',type=Path);parser.add_argument('--root',type=Path,required=True)
    args=parser.parse_args();root=args.root.resolve();root.mkdir(parents=True,exist_ok=False);protocol.EXE=args.executable.resolve()
    started=time.monotonic();report={'passed':False,'checks':{},'screenshots':0};client=protocol.MockClient(root/'model');spec=specification()
    try:
        p=client.call('tia_list_processes')[0];project=p['projectPath'];client.call('tia_attach',processId=p['processId'],expectedProjectPath=project)
        status=client.call('tia_get_status')
        def preview(value):return client.call('hmi_preview_generate_package',hmiId='HMI_1',expectedContentVersion=client.call('tia_get_status')['contentVersion'],specificationJson=json.dumps(value,ensure_ascii=False))
        def apply(plan):return client.call('hmi_apply_object_plan',planId=plan['planId'],candidateSha256=plan['candidateSha256'])
        plan=preview(spec);assert client.call('tia_get_status')==status and plan['validation']['valid']
        source=Path(plan['sourceDirectory']);assert source.is_relative_to(root)
        assert client.raw('hmi_apply_object_plan',planId=plan['planId'],candidateSha256='0'*64).get('isError')
        bad=copy.deepcopy(spec);bad['resources'][0]['members'][0]['edits'][0]['newValue']='790'
        assert client.raw('hmi_preview_generate_package',hmiId='HMI_1',expectedContentVersion=status['contentVersion'],specificationJson=json.dumps(bad)).get('isError')
        bad=copy.deepcopy(spec);bad['resources'][1]['members'][0]['edits']=[{'xPath':'//DataType/Name','expectedValue':'Int','newValue':'Bool'}]
        assert client.raw('hmi_preview_generate_package',hmiId='HMI_1',expectedContentVersion=status['contentVersion'],specificationJson=json.dumps(bad)).get('isError')
        report['checks']['liveTemplatesBindingsGeometryAndNoMutation']=True
        plc='p:BlockGroup/p:Blocks/n:FC_Main';state=client.call('plc_read_object',plcId='PLC_1',path=plc)
        old=next(a['value'] for a in state['state']['attributes'] if a['name']=='SourceCode')
        change=client.call('plc_preview_object_edits',plcId='PLC_1',path=plc,expectedFingerprint=state['fingerprint'],edits=[{'attribute':'SourceCode','expectedValue':old,'newValue':old+'\n// HMI预览后的PLC变更'}])
        client.call('plc_apply_object_plan',planId=change['planId'],candidateSha256=change['candidateSha256'])
        assert client.raw('hmi_apply_object_plan',planId=plan['planId'],candidateSha256=plan['candidateSha256']).get('isError')
        assert client.raw('hmi_preview_generate_package',hmiId='HMI_1',expectedContentVersion=status['contentVersion'],specificationJson=json.dumps(spec)).get('isError')
        report['checks']['plcOnlyChangeRejectsOldPlan']=True
        plan=preview(spec);apply(plan)
        assert client.raw('hmi_apply_object_plan',planId=plan['planId'],candidateSha256=plan['candidateSha256']).get('isError')
        path='p:ScreenFolder/p:Screens/n:Operation';screen=client.call('hmi_read_classic_resource',hmiId='HMI_1',path=path)
        assert 'CountValue' in screen['xml'] and 'RunButton' in screen['xml'] and 'NewCount' in screen['xml']
        assert client.call('hmi_compile',hmiId='HMI_1')['state']=='Success';client.call('plc_compile',plcId='PLC_1');client.call('tia_save_project',expectedProjectPath=project)
        client.call('tia_reopen_project',expectedProjectPath=project);assert client.call('hmi_read_classic_resource',hmiId='HMI_1',path=path)['xml']==screen['xml']
        client.call('hmi_compile',hmiId='HMI_1');client.call('plc_compile',plcId='PLC_1');client.call('tia_save_project',expectedProjectPath=project)
        package=client.call('tia_export_handover',expectedProjectPath=project)
        assert client.call('tia_verify_handover',archivePath=package['archivePath'],expectedArchiveSha256=package['sha256'],compareCurrentProject=True)['workspaceMatch']
        report['checks']['atomicApplyReadbackSaveReopenAndHandover']=True
        shutil.copy2(package['archivePath'],root/'HMI生成交接示例.zip');report['package']=package;report['preview']=plan
        (root/'HMI生成规格.json').write_text(json.dumps(spec,ensure_ascii=False,indent=2),encoding='utf-8')
        (root/'HMI生成画面.xml').write_text(screen['xml'],encoding='utf-8')
        (root/'HMI生成预览.json').write_text(json.dumps(plan,ensure_ascii=False,indent=2),encoding='utf-8')
        shutil.copytree(plan['sourceDirectory'],root/'HMI生成候选包')
    finally:client.close()
    readonly=protocol.MockClient(root/'readonly',allow_writes=False)
    try:
        p=readonly.call('tia_list_processes')[0];readonly.call('tia_attach',processId=p['processId'],expectedProjectPath=p['projectPath'])
        version=readonly.call('tia_get_status')['contentVersion']
        plan=readonly.call('hmi_preview_generate_package',hmiId='HMI_1',expectedContentVersion=version,specificationJson=json.dumps(spec))
        assert readonly.raw('hmi_apply_object_plan',planId=plan['planId'],candidateSha256=plan['candidateSha256']).get('isError')
        assert readonly.call('tia_verify_handover',archivePath=package['archivePath'],expectedArchiveSha256=package['sha256'],compareCurrentProject=False)['integrityVerified']
        report['checks']['readonlyPreviewAllowedApplyBlocked']=True
    finally:readonly.close()
    report.update(passed=True,elapsedSeconds=round(time.monotonic()-started,6),toolCalls=len(protocol.CALLS),calls=protocol.CALLS,
        assemblySha256=hashlib.sha256(protocol.EXE.with_suffix('.dll').read_bytes()).hexdigest())
    (root/'hmi-protocol.json').write_text(json.dumps(report,ensure_ascii=False,indent=2),encoding='utf-8')
    print(json.dumps({k:v for k,v in report.items() if k not in ('calls','preview')},ensure_ascii=False))

if __name__=='__main__':main()
