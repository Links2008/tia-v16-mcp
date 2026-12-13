"""通过发布 MCP 验收正常、异常、恢复模型场景，并验证交接重放。"""
import argparse
import copy
import hashlib
import json
from pathlib import Path
import shutil
import time
import xml.etree.ElementTree as ET
import test_mock_protocol as protocol

def main():
    parser=argparse.ArgumentParser(description=__doc__);parser.add_argument('executable',type=Path);parser.add_argument('--root',type=Path,required=True)
    args=parser.parse_args();root=args.root.resolve();root.mkdir(parents=True,exist_ok=False);protocol.EXE=args.executable.resolve()
    started=time.monotonic();report={'passed':False,'checks':{},'screenshots':0}
    client=protocol.MockClient(root/'model')
    def value(name,v):return {'components':[name],'value':v}
    def step(name,start,stop,expected,scans=1):return {'name':name,'inputs':[value('StartButton',start),value('StopButton',stop)],'expect':[value('MotorRun',expected)],'scans':scans}
    suite={'name':'启停保持与停止优先','scenarios':[
        {'name':'正常启动保持停止','category':'normal','initialState':[value('MotorRun',False)],'steps':[step('启动',True,False,True),step('松开后保持',False,False,True,3),step('停止',False,True,False)]},
        {'name':'异常禁止启动','category':'abnormal','initialState':[value('MotorRun',False)],'steps':[step('停止与启动同时存在',True,True,False)]},
        {'name':'恢复不自动重启','category':'recovery','initialState':[value('MotorRun',True)],'steps':[step('故障停机',False,True,False),step('解除但未重新启动',False,False,False),step('重新启动',True,False,True)]}
    ]}
    try:
        p=client.call('tia_list_processes')[0];project=p['projectPath'];client.call('tia_attach',processId=p['processId'],expectedProjectPath=project)
        path='p:BlockGroup/p:Blocks/n:Main_LAD'
        source=client.call('plc_read_resource',plcId='PLC_1',path=path)['xml'];doc=ET.fromstring(source)
        ns='http://www.siemens.com/automation/Openness/SW/NetworkSource/FlgNet/v4'
        def e(name,**attrs):return ET.Element('{'+ns+'}'+name,attrs)
        def pin(uid,name):return e('NameCon',UId=uid,Name=name)
        def wire(uid,*pins):node=e('Wire',UId=uid);node.extend(pins);return node
        parts=doc.find('.//{'+ns+'}Parts');wires=doc.find('.//{'+ns+'}Wires')
        access=e('Access',Scope='GlobalVariable',UId='50');symbol=e('Symbol');symbol.append(e('Component',Name='StopButton'));access.append(symbol);parts.append(access)
        parts.append(e('Part',Name='Contact',UId='51'))
        branch=e('Part',Name='O',UId='52');card=e('TemplateValue',Name='Card',Type='Cardinality');card.text='2';branch.append(card);parts.append(branch)
        stop=e('Part',Name='Contact',UId='53');stop.append(e('Negated',Name='operand'));parts.append(stop)
        wires.remove(next(w for w in wires if w.get('UId')=='27'));next(w for w in wires if w.get('UId')=='25').append(pin('51','in'))
        wires.extend([wire('54',e('IdentCon',UId='22'),pin('51','operand')),wire('55',pin('23','out'),pin('52','in1')),
                      wire('56',pin('51','out'),pin('52','in2')),wire('57',pin('52','out'),pin('53','in')),
                      wire('58',e('IdentCon',UId='50'),pin('53','operand')),wire('59',pin('53','out'),pin('24','in'))])
        xml=ET.tostring(doc,encoding='unicode');group='p:BlockGroup/p:Blocks'
        fingerprint=client.call('plc_read_object',plcId='PLC_1',path=group)['fingerprint']
        plan=client.call('plc_preview_xml_import',plcId='PLC_1',path=group,expectedFingerprint=fingerprint,candidateXml=xml,overwrite=True)
        client.call('plc_apply_object_plan',planId=plan['planId'],candidateSha256=plan['candidateSha256'])
        client.call('plc_compile',plcId='PLC_1');client.call('hmi_compile',hmiId='HMI_1');client.call('tia_save_project',expectedProjectPath=project)
        status=client.call('tia_get_status');version=status['contentVersion']
        def run(spec):return client.call('tia_verify_scenarios',plcId='PLC_1',path=path,expectedContentVersion=version,scenariosJson=json.dumps(spec,ensure_ascii=False))
        result=run(suite);assert result['passed'] and result['executedScans']==9 and not result['runtimeVerified']
        assert [s['status'] for s in result['scenarios']]==['passed']*3
        assert client.call('tia_get_status')==status
        report['checks']['normalFaultRecoveryAndStateUnchanged']=True
        wrong=copy.deepcopy(suite);wrong['scenarios'][0]['steps'][0]['expect'][0]['value']=False
        failed=run(wrong);assert not failed['passed'] and failed['scenarios'][1]['status']=='not_run'
        assert client.raw('tia_export_handover',expectedProjectPath=project).get('isError')
        forbidden=copy.deepcopy(suite);forbidden['forbid']=[[value('MotorRun',True)]]
        assert run(forbidden)['scenarios'][0]['steps'][0]['failure']=='forbidden_combination'
        assert client.raw('tia_verify_scenarios',plcId='PLC_1',path=path,expectedContentVersion='0'*64,scenariosJson=json.dumps(suite)).get('isError')
        report['checks']['failedExpectationForbiddenAndVersionGuards']=True
        result=run(suite);package=client.call('tia_export_handover',expectedProjectPath=project)
        verified=client.call('tia_verify_handover',archivePath=package['archivePath'],expectedArchiveSha256=package['sha256'],compareCurrentProject=True)
        assert verified['scenarioReplayVerified'] and verified['scenarioVerification']=='passed' and verified['workspaceMatch']
        shutil.copy2(package['archivePath'],root/'工艺场景交接示例.zip')
        report['checks']['handoverReplaysVersionMatchedScenario']=True;report['result']=result;report['failedExample']=failed;report['package']=package
        (root/'工艺场景.json').write_text(json.dumps(suite,ensure_ascii=False,indent=2),encoding='utf-8')
        (root/'工艺场景结果.json').write_text(json.dumps(result,ensure_ascii=False,indent=2),encoding='utf-8')
        (root/'工艺场景程序.xml').write_text(xml,encoding='utf-8')
        (root/'工艺场景交接示例.sha256').write_text(package['sha256']+'  工艺场景交接示例.zip\n',encoding='utf-8')
    finally:client.close()
    report['passed']=True;report['elapsedSeconds']=round(time.monotonic()-started,6);report['toolCalls']=len(protocol.CALLS);report['calls']=protocol.CALLS
    report['assemblySha256']=hashlib.sha256(protocol.EXE.with_suffix('.dll').read_bytes()).hexdigest()
    (root/'scenario-protocol.json').write_text(json.dumps(report,ensure_ascii=False,indent=2),encoding='utf-8')
    print(json.dumps({k:v for k,v in report.items() if k not in ('calls','result','failedExample')},ensure_ascii=False))

if __name__=='__main__':main()
