"""通过发布MCP配置按钮、回放故障恢复并验证PLC/HMI联合交接。"""
import argparse
import copy
import hashlib
import json
from pathlib import Path
import shutil
import time
import xml.etree.ElementTree as ET
import test_mock_protocol as protocol

MAIN='p:ScreenFolder/p:Screens/n:Operation'
SECOND='p:ScreenFolder/p:Screens/n:Second'

def generation():
    def edit(path,old,new):return {'xPath':path,'expectedValue':old,'newValue':new}
    def screen(name,number,buttons):return {'templatePath':'p:ScreenFolder/p:Screens/n:Main','name':name,'keepTemplateMembers':False,
        'edits':[edit('//Hmi.Screen.Screen/AttributeList/Number','1',str(number))],
        'members':[{'prototype':'PrototypeButton','name':button,'edits':[edit('//Top','80',str(30+i*70)),edit('//Text','启动',button)]} for i,button in enumerate(buttons)]}
    return {'resources':[screen('Operation',2,['Run','Setpoint','Navigate']),screen('Second',3,['Stop']),
        {'templatePath':'p:TagFolder/p:TagTables/n:DefaultTags','name':'Commands','keepTemplateMembers':False,'members':[
            {'prototype':'Motor_Run','name':'Command','edits':[edit('//ControllerTag/Name','MotorRun','HmiCommand')]},
            {'prototype':'Motor_Run','name':'Enable','edits':[edit('//ControllerTag/Name','MotorRun','StartButton')]}]}]}

def program():
    return {'format':'mock-hmi-click-program-v1','writableTags':['Command','Count'],'events':[
        {'screenPath':MAIN,'button':'Run','event':'click','enabledTag':'Enable','actions':[{'kind':'writeTag','tag':'Command','value':True},{'kind':'showScreen','screenPath':SECOND}]},
        {'screenPath':MAIN,'button':'Setpoint','event':'click','actions':[{'kind':'writeTag','tag':'Count','value':12}]},
        {'screenPath':MAIN,'button':'Navigate','event':'click','actions':[{'kind':'showScreen','screenPath':SECOND}]},
        {'screenPath':SECOND,'button':'Stop','event':'click','actions':[{'kind':'writeTag','tag':'Command','value':False},{'kind':'showScreen','screenPath':MAIN}]}]}

def specification():
    def values(command,count,enabled):return [{'tag':'Command','value':command},{'tag':'Count','value':count},{'tag':'Enable','value':enabled}]
    def step(name,screen,button,connected,enable,command,count,expect_screen,outcome):return {'name':name,'screenPath':screen,'button':button,'connectionAvailable':connected,
        'observations':[{'tag':'Enable','value':enable}],'expectScreen':expect_screen,'expectOutcome':outcome,'expectValues':values(command,count,enable)}
    return {'name':'HMI按钮工艺','scenarios':[
        {'name':'正常','category':'normal','initialScreen':MAIN,'connectionAvailable':True,'initialValues':values(False,0,True),'steps':[
            step('设定整数',MAIN,'Setpoint',True,True,False,12,MAIN,'ok'),step('启动切屏',MAIN,'Run',True,True,True,12,SECOND,'ok'),step('停止返回',SECOND,'Stop',True,True,False,12,MAIN,'ok')]},
        {'name':'异常','category':'abnormal','initialScreen':MAIN,'connectionAvailable':True,'initialValues':values(False,0,False),'steps':[
            step('禁用不执行',MAIN,'Run',True,False,False,0,MAIN,'button_disabled'),step('断连不执行',MAIN,'Run',False,True,False,0,MAIN,'connection_unavailable'),
            step('纯导航离线可用',MAIN,'Navigate',False,True,False,0,SECOND,'ok'),step('断连停止被拒绝',SECOND,'Stop',False,True,False,0,SECOND,'connection_unavailable')]},
        {'name':'恢复','category':'recovery','initialScreen':SECOND,'connectionAvailable':False,'initialValues':values(True,12,True),'steps':[
            step('断连保持',SECOND,'Stop',False,True,True,12,SECOND,'connection_unavailable'),step('恢复后停止',SECOND,'Stop',True,True,False,12,MAIN,'ok'),step('重新启动',MAIN,'Run',True,True,True,12,SECOND,'ok')]}]}

def plc_suite():
    def value(name,v):return {'components':[name],'value':v}
    return {'name':'PLC独立布尔回归','scenarios':[{'name':category,'category':category,'initialState':[value('MotorRun',False)],
        'steps':[{'name':'核对','inputs':[value('StartButton',state)],'expect':[value('MotorRun',state)]}]} for category,state in [('normal',True),('abnormal',False),('recovery',True)]]}

def main():
    parser=argparse.ArgumentParser(description=__doc__);parser.add_argument('executable',type=Path);parser.add_argument('--root',type=Path,required=True);args=parser.parse_args()
    root=args.root.resolve();root.mkdir(parents=True,exist_ok=False);protocol.EXE=args.executable.resolve();started=time.monotonic();report={'passed':False,'checks':{},'screenshots':0};client=protocol.MockClient(root/'model')
    try:
        p=client.call('tia_list_processes')[0];project=p['projectPath'];client.call('tia_attach',processId=p['processId'],expectedProjectPath=project)
        assert not client.call('hmi_read_interactions',hmiId='HMI_1')['configured']
        group='p:TagTableGroup/p:TagTables';doc=ET.fromstring(client.call('plc_read_resource',plcId='PLC_1',path=group+'/n:DefaultTags')['xml'])
        doc.find('.//SW.Tags.PlcTagTable/ObjectList').append(ET.fromstring('<SW.Tags.PlcTag ID="5" CompositionName="Tags"><AttributeList><Name>HmiCommand</Name><DataType>Bool</DataType><LogicalAddress>%M0.0</LogicalAddress></AttributeList></SW.Tags.PlcTag>'))
        state=client.call('plc_read_object',plcId='PLC_1',path=group);plan=client.call('plc_preview_xml_import',plcId='PLC_1',path=group,expectedFingerprint=state['fingerprint'],candidateXml=ET.tostring(doc,encoding='unicode'),overwrite=True)
        client.call('plc_apply_object_plan',planId=plan['planId'],candidateSha256=plan['candidateSha256'])
        plan=client.call('hmi_preview_generate_package',hmiId='HMI_1',expectedContentVersion=client.call('tia_get_status')['contentVersion'],specificationJson=json.dumps(generation(),ensure_ascii=False))
        client.call('hmi_apply_object_plan',planId=plan['planId'],candidateSha256=plan['candidateSha256'])
        before=client.call('tia_get_status');plan=client.call('hmi_preview_interactions',hmiId='HMI_1',expectedContentVersion=before['contentVersion'],programJson=json.dumps(program()),replaceExisting=False)
        assert client.call('tia_get_status')==before
        assert client.raw('hmi_apply_interactions',planId=plan['planId'],candidateSha256='0'*64).get('isError')
        client.call('hmi_apply_interactions',planId=plan['planId'],candidateSha256=plan['candidateSha256'])
        assert client.raw('hmi_apply_interactions',planId=plan['planId'],candidateSha256=plan['candidateSha256']).get('isError')
        version=client.call('tia_get_status')['contentVersion'];assert version!=before['contentVersion']
        definition=client.call('hmi_read_interactions',hmiId='HMI_1');assert definition['configured'] and definition['programSha256']==plan['programSha256']
        assert client.raw('hmi_preview_interactions',hmiId='HMI_1',expectedContentVersion=version,programJson=json.dumps(program()),replaceExisting=False).get('isError')
        client.call('plc_compile',plcId='PLC_1');client.call('hmi_compile',hmiId='HMI_1');client.call('tia_save_project',expectedProjectPath=project)
        client.call('tia_reopen_project',expectedProjectPath=project);assert client.call('hmi_read_interactions',hmiId='HMI_1')['programSha256']==definition['programSha256']
        report['checks']['generationEventPreviewApplyAndPersistence']=True
        status=client.call('tia_get_status');file_hash=hashlib.sha256(Path(project).read_bytes()).hexdigest();spec=specification()
        def run(s):return client.call('hmi_verify_scenarios',hmiId='HMI_1',expectedContentVersion=version,scenariosJson=json.dumps(s,ensure_ascii=False))
        result=run(spec);assert result['passed'] and result['executedSteps']==10 and result==run(spec);assert client.call('tia_get_status')==status and hashlib.sha256(Path(project).read_bytes()).hexdigest()==file_hash
        for case in result['scenarios']:
            for step in case['steps']:
                if step['outcome']!='ok':assert not step['writes'] and step['screenBefore']==step['screenAfter']
        report['checks']['normalBlockedRecoveryAndNoEngineeringMutation']=True
        bad=copy.deepcopy(spec);bad['scenarios'][0]['steps'][0]['expectValues'][1]['value']=13
        assert not run(bad)['passed'];assert client.raw('tia_export_handover',expectedProjectPath=project).get('isError')
        assert client.raw('hmi_verify_scenarios',hmiId='HMI_1',expectedContentVersion='0'*64,scenariosJson=json.dumps(spec)).get('isError')
        bad=copy.deepcopy(spec);bad['scenarios'][0]['steps'][0]['observations']=[{'tag':'Command','value':True}]
        assert client.raw('hmi_verify_scenarios',hmiId='HMI_1',expectedContentVersion=version,scenariosJson=json.dumps(bad)).get('isError')
        result=run(spec);client.call('tia_verify_scenarios',plcId='PLC_1',path='p:BlockGroup/p:Blocks/n:Main_LAD',expectedContentVersion=version,scenariosJson=json.dumps(plc_suite()))
        client.call('plc_compile',plcId='PLC_1');client.call('hmi_compile',hmiId='HMI_1');client.call('tia_save_project',expectedProjectPath=project)
        package=client.call('tia_export_handover',expectedProjectPath=project);assert package['evidenceCount']==5
        verified=client.call('tia_verify_handover',archivePath=package['archivePath'],expectedArchiveSha256=package['sha256'],compareCurrentProject=True)
        assert verified['hmiScenarioReplayVerified'] and verified['scenarioReplayVerified'];report['checks']['independentPlcHmiEvidenceAndReplay']=True
        for name,value in [('按钮事件.json',program()),('HMI场景.json',spec),('HMI回放结果.json',result),('事件预览.json',plan)]: (root/name).write_text(json.dumps(value,ensure_ascii=False,indent=2),encoding='utf-8')
        shutil.copy2(project,root/'示例工程.mock-tia.json');shutil.copy2(package['archivePath'],root/'HMI交互交接示例.zip');report['result']=result;report['package']=package
    finally:client.close()
    readonly=protocol.MockClient(root/'model',allow_writes=False)
    try:
        readonly.call('tia_attach',processId=-16,expectedProjectPath=project)
        assert readonly.call('hmi_verify_scenarios',hmiId='HMI_1',expectedContentVersion=version,scenariosJson=json.dumps(spec))['passed']
        pending=readonly.call('hmi_preview_interactions',hmiId='HMI_1',expectedContentVersion=version,programJson=json.dumps(program()),replaceExisting=True)
        assert readonly.raw('hmi_apply_interactions',planId=pending['planId'],candidateSha256=pending['candidateSha256']).get('isError')
        assert readonly.call('tia_verify_handover',archivePath=package['archivePath'],expectedArchiveSha256=package['sha256'],compareCurrentProject=False)['hmiScenarioReplayVerified'];report['checks']['readonlyReplayAndApplyPermission']=True
    finally:readonly.close()
    report.update(passed=True,toolCalls=len(protocol.CALLS),calls=protocol.CALLS,elapsedSeconds=time.monotonic()-started,assemblySha256=hashlib.sha256(protocol.EXE.with_suffix('.dll').read_bytes()).hexdigest())
    (root/'interaction-protocol.json').write_text(json.dumps(report,ensure_ascii=False,indent=2),encoding='utf-8');print(json.dumps({k:v for k,v in report.items() if k not in ('result','calls')},ensure_ascii=False))
if __name__=='__main__':main()
