"""真实 MCP 批量预览验收，仅使用专用模拟工作区。"""
import argparse
import copy
import hashlib
import json
from pathlib import Path
import time
import xml.etree.ElementTree as ET
import test_mock_protocol as protocol
from test_v16_protocol import LAD


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('executable',type=Path); parser.add_argument('--root',type=Path,required=True)
    args=parser.parse_args(); protocol.EXE=args.executable.resolve()
    root=args.root.resolve(); root.mkdir(parents=True,exist_ok=False)
    started=time.monotonic(); report={'passed':False,'checks':{},'screenshots':0}

    def attach(client):
        p=client.call('tia_list_processes')[0]; client.call('tia_attach',processId=p['processId'],expectedProjectPath=p['projectPath'])

    def read(client,family,path=''):
        return client.call('plc_read_object' if family=='plc' else 'hmi_read_object',**({'plcId':'PLC_1'} if family=='plc' else {'hmiId':'HMI_1'}),path=path)

    def state(client): return [read(client,f)['fingerprint'] for f in ('plc','hmi')]

    def edits(client):
        blocks=read(client,'plc','p:BlockGroup/p:Blocks')['state']['children']
        plc_path=next(b['path'] for b in blocks if any(a['name']=='SourceCode' for a in read(client,'plc',b['path'])['state']['attributes']))
        hmi_path=read(client,'hmi','p:ScreenFolder/p:Screens')['state']['children'][0]['path']
        paths={'plc':plc_path,'hmi':hmi_path}
        items=[]
        for family,path in paths.items():
            current=read(client,family,path); attribute='SourceCode' if family=='plc' else 'BackColor'
            old=next(a['value'] for a in current['state']['attributes'] if a['name']==attribute)
            new=old+'\n// batch preview' if family=='plc' else str(int(old)+1)
            items.append({'family':family,'action':'edit','targetId':'PLC_1' if family=='plc' else 'HMI_1','path':path,
                'expectedFingerprint':current['fingerprint'],'edits':[{'attribute':attribute,'expectedValue':old,'newValue':new}]})
        return items

    def apply(client,plan): return client.raw('plc_apply_object_plan',planId=plan['planId'],candidateSha256=plan['candidateSha256'])

    client=protocol.MockClient(root/'readonly',allow_writes=False)
    try:
        attach(client); before=state(client)
        assert 'tia_preview_batch' in {t['name'] for t in client.send('tools/list',{})['tools']}
        batch=client.call('tia_preview_batch',items=edits(client))
        assert len(batch['plans'])==2 and batch['projectChanged'] is False and batch['batchApplyAvailable'] is False
        review=Path(batch['artifactDirectory'])/'review.json'
        assert hashlib.sha256(review.read_bytes()).hexdigest()==batch['batchSha256']
        assert all(apply(client,p).get('isError') for p in batch['plans']) and state(client)==before
        report['checks']['readonlyPreviewAndApplyPermission']=True
        report['example']=batch
    finally: client.close()

    client=protocol.MockClient(root/'writable')
    try:
        attach(client); before=state(client); items=edits(client)
        duplicate=client.raw('tia_preview_batch',items=[items[0],items[0]])
        assert duplicate.get('isError') and state(client)==before
        unknown=copy.deepcopy(items); unknown[0]['unexpected']=True
        assert client.raw('tia_preview_batch',items=unknown).get('isError')
        prior=client.call('tia_preview_batch',items=[items[0]])['plans'][0]
        old=set((root/'writable').rglob('preview.json'))
        bad=copy.deepcopy(items); bad[1]['edits'][0]['expectedValue']='wrong'
        assert client.raw('tia_preview_batch',items=bad).get('isError')
        failed_plans=[json.loads(p.read_text(encoding='utf-8')) for p in set((root/'writable').rglob('preview.json'))-old]
        assert failed_plans and all(apply(client,p).get('isError') for p in failed_plans)
        assert state(client)==before and not apply(client,prior).get('isError')
        report['checks']['failedBatchRevokedAndPriorPlanPreserved']=True
        batch=client.call('tia_preview_batch',items=edits(client))
        assert all(not apply(client,p).get('isError') for p in batch['plans'])
        assert all(apply(client,p).get('isError') for p in batch['plans'])
        report['checks']['existingApplyAndReplayGuards']=True

        plc=root/'plc-input'; plc.mkdir(); doc=ET.fromstring(LAD)
        doc.find('./SW.Blocks.FC/AttributeList/Name').text='FC_Batch'
        (plc/'payload.xml').write_text(ET.tostring(doc,encoding='unicode'),encoding='utf-8')
        hmi=root/'hmi-input'; hmi.mkdir()
        screen=client.call('hmi_read_classic_resource',hmiId='HMI_1',path='p:ScreenFolder/p:Screens/n:Main')['xml']
        doc=ET.fromstring(screen); fields=doc.find('./Hmi.Screen.Screen/AttributeList')
        fields.find('Name').text='BatchScreen'; fields.find('Number').text='2'
        (hmi/'payload.xml').write_text(ET.tostring(doc,encoding='unicode'),encoding='utf-8')
        requests=[]
        for family,path,directory in [('plc','p:BlockGroup/p:Blocks',plc),('hmi','p:ScreenFolder/p:Screens',hmi)]:
            requests.append({'family':family,'action':'import','targetId':'PLC_1' if family=='plc' else 'HMI_1', 'path':path,
                             'expectedFingerprint':read(client,family,path)['fingerprint'],'sourceDirectory':str(directory),'overwrite':False})
        before=state(client); imported=client.call('tia_preview_batch',items=requests)
        assert state(client)==before and all(p['files'] for p in imported['plans'])
        candidate=Path(imported['plans'][0]['artifactDirectory'])/'candidate-files/payload.xml'
        candidate.write_bytes(candidate.read_bytes()+b'\n<!-- changed -->')
        assert apply(client,imported['plans'][0]).get('isError') and state(client)==before
        report['checks']['mixedImportAndTamperProtection']=True
        bundle=client.call('plc_export_objects',plcId='PLC_1',path='')
        request={'family':'plc','action':'bundle','targetId':'PLC_1','path':'','expectedFingerprint':read(client,'plc')['fingerprint'],'sourceDirectory':bundle['artifactDirectory'],'overwrite':True}
        packed=client.call('tia_preview_batch',items=[request])
        assert packed['plans'][0]['importOperations'] and state(client)==before
        report['checks']['existingBundleValidation']=True
        report['passed']=True
    finally:
        client.close()
        report['elapsedSeconds']=round(time.monotonic()-started,6)
        report['calls']=protocol.CALLS; report['toolCalls']=len(protocol.CALLS)
        report['assemblySha256']=hashlib.sha256(protocol.EXE.with_suffix('.dll').read_bytes()).hexdigest()
        (root/'batch-protocol.json').write_text(json.dumps(report,ensure_ascii=False,indent=2),encoding='utf-8')
    print(json.dumps({k:v for k,v in report.items() if k not in ('calls','example')},ensure_ascii=False))


if __name__=='__main__': main()
