"""发布程序验证HMI写入→LAD虚拟扫描→HMI反馈及v4交接。"""
import argparse
import copy
import hashlib
import json
from pathlib import Path
import shutil
import time
import xml.etree.ElementTree as ET
import test_mock_protocol as protocol
import test_hmi_interaction_protocol as interaction

MAIN=interaction.MAIN
SECOND=interaction.SECOND
BLOCK='p:BlockGroup/p:Blocks/n:Main_LAD'
NS='http://www.siemens.com/automation/Openness/SW/NetworkSource/FlgNet/v4'

def lad(source):
    doc=ET.fromstring(source);parts=doc.find('.//{'+NS+'}Parts');wires=doc.find('.//{'+NS+'}Wires')
    next(a for a in parts if a.get('UId')=='21').find('.//{'+NS+'}Component').set('Name','HmiCommand')
    def e(name,**attrs):return ET.Element('{'+NS+'}'+name,attrs)
    def pin(uid,name):return e('NameCon',UId=uid,Name=name)
    def wire(uid,a,b):w=e('Wire',UId=uid);w.extend([a,b]);wires.append(w)
    parts.append(e('Part',Name='Contact',UId='32'));access=e('Access',Scope='GlobalVariable',UId='33');symbol=e('Symbol');symbol.append(e('Component',Name='Permit'));access.append(symbol);parts.append(access)
    timer=e('Part',Name='TON',Version='1.0',UId='40');instance=e('Instance',Scope='GlobalVariable',UId='41');instance.append(e('Component',Name='DelayDB'));timer.append(instance);parts.append(timer)
    access=e('Access',Scope='LiteralConstant',UId='42');constant=e('Constant')
    for name,value in [('ConstantType','Time'),('ConstantValue','T#100ms')]:node=e(name);node.text=value;constant.append(node)
    access.append(constant);parts.append(access)
    next(p for w in wires for p in w if p.get('UId')=='24' and p.get('Name')=='in').set('UId','32')
    wire('34',e('IdentCon',UId='33'),pin('32','operand'));wire('35',pin('32','out'),pin('40','in'));wire('43',e('IdentCon',UId='42'),pin('40','pt'));wire('44',pin('40','q'),pin('24','in'))
    return ET.tostring(doc,encoding='unicode')

def program():
    return {'format':'mock-hmi-click-program-v1','writableTags':['Command'],'events':[
        {'screenPath':MAIN,'button':'Run','event':'click','enabledTag':'Enable','actions':[{'kind':'writeTag','tag':'Command','value':True},{'kind':'showScreen','screenPath':SECOND}]},
        {'screenPath':SECOND,'button':'Stop','event':'click','actions':[{'kind':'writeTag','tag':'Command','value':False},{'kind':'showScreen','screenPath':MAIN}]},
        {'screenPath':SECOND,'button':'Status','event':'click','enabledTag':'Motor_Run','actions':[{'kind':'showScreen','screenPath':SECOND}]}]}

def p(name,value):return {'components':[name],'value':value}
def h(name,value):return {'tag':name,'value':value}
def specification():
    def step(name,ms,button,connected,permit,command,plc_motor,hmi_motor,et,screen,outcome,scans=1):return {
        'name':name,'advanceMs':ms,'scans':scans,'connectionAvailable':connected,'inputs':[p('Permit',permit)],'click':None if button is None else {'screenPath':MAIN if button=='Run' else SECOND,'button':button},
        'expectPlc':[p('MotorRun',plc_motor)],'expectHmi':[h('Command',command),h('Enable',permit),h('Motor_Run',hmi_motor)],'expectScreen':screen,'expectOutcome':outcome,'expectQuality':'good' if connected else 'stale',
        'expectInstances':[{'instance':'DelayDB','q':plc_motor,'etMs':et}]}
    def case(category,command,permit,connected,screen,steps):return {'name':category,'category':category,'initialScreen':screen,'connectionAvailable':connected,'resetInstances':True,
        'initialPlcState':[p('HmiCommand',command),p('Permit',permit),p('MotorRun',False)],'initialHmiValues':[h('Command',command),h('Enable',permit),h('Motor_Run',False)],'steps':steps}
    return {'name':'HMI驱动延时与反馈','feedbackTags':['Motor_Run'],'scenarios':[
        case('normal',False,True,True,MAIN,[step('启动',0,'Run',True,True,True,False,False,0,SECOND,'ok',3),step('反馈未到按钮禁用',0,'Status',True,True,True,False,False,0,SECOND,'button_disabled'),
            step('99ms',99,None,True,True,True,False,False,99,SECOND,'no_event'),step('100ms',1,None,True,True,True,True,True,100,SECOND,'no_event'),step('反馈使能按钮',0,'Status',True,True,True,True,True,100,SECOND,'ok'),step('停止',0,'Stop',True,True,False,False,False,0,MAIN,'ok')]),
        case('abnormal',False,False,True,MAIN,[step('无许可拒绝',0,'Run',True,False,False,False,False,0,MAIN,'button_disabled'),step('许可后启动',0,'Run',True,True,True,False,False,0,SECOND,'ok'),
            step('PLC许可中断',50,None,True,False,True,False,False,0,SECOND,'no_event'),step('故障时停止',0,'Stop',True,False,False,False,False,0,MAIN,'ok'),step('许可恢复再启动',0,'Run',True,True,True,False,False,0,SECOND,'ok'),
            step('断连PLC仍扫描',100,None,False,True,True,True,False,100,SECOND,'no_event'),step('断连停止拒绝',0,'Stop',False,True,True,True,False,100,SECOND,'connection_unavailable')]),
        case('recovery',True,True,False,SECOND,[step('断连开始计时',0,None,False,True,True,False,False,0,SECOND,'no_event'),step('断连到时',100,None,False,True,True,True,False,100,SECOND,'no_event'),
            step('重连先刷新再判断',0,'Status',True,True,True,True,True,100,SECOND,'ok'),step('停止复位',0,'Stop',True,True,False,False,False,0,MAIN,'ok'),step('重新启动',0,'Run',True,True,True,False,False,0,SECOND,'ok'),
            step('再次到时',100,None,True,True,True,True,True,100,SECOND,'no_event'),step('停止',0,'Stop',True,True,False,False,False,0,MAIN,'ok')])]}

def independent_plc():
    return {'name':'独立PLC','virtualTime':True,'scenarios':[{'name':c,'category':c,'resetInstances':True,'initialState':[p('HmiCommand',True),p('Permit',True),p('MotorRun',False)],'steps':[
        {'name':'开始','advanceMs':0,'expect':[p('MotorRun',False)],'expectInstances':[{'instance':'DelayDB','q':False,'etMs':0}]},
        {'name':'到时','advanceMs':100,'expect':[p('MotorRun',True)],'expectInstances':[{'instance':'DelayDB','q':True,'etMs':100}]}]} for c in ['normal','abnormal','recovery']]}

def independent_hmi():
    return {'name':'独立HMI','scenarios':[{'name':c,'category':c,'initialScreen':MAIN,'connectionAvailable':True,'initialValues':[h('Command',False),h('Enable',True),h('Motor_Run',False)],'steps':[
        {'name':'仅点击','screenPath':MAIN,'button':'Run','expectScreen':SECOND,'expectOutcome':'ok','expectValues':[h('Command',True),h('Enable',True),h('Motor_Run',False)]}]} for c in ['normal','abnormal','recovery']]}

def main():
    parser=argparse.ArgumentParser(description=__doc__);parser.add_argument('executable',type=Path);parser.add_argument('--root',type=Path,required=True);args=parser.parse_args()
    root=args.root.resolve();root.mkdir(parents=True,exist_ok=False);protocol.EXE=args.executable.resolve();started=time.monotonic();report={'passed':False,'checks':{},'screenshots':0};client=protocol.MockClient(root/'model')
    try:
        process=client.call('tia_list_processes')[0];project=process['projectPath'];client.call('tia_attach',processId=process['processId'],expectedProjectPath=project)
        group='p:TagTableGroup/p:TagTables';tags=ET.fromstring(client.call('plc_read_resource',plcId='PLC_1',path=group+'/n:DefaultTags')['xml'])
        next(t for t in tags.findall('.//SW.Tags.PlcTag') if t.findtext('AttributeList/Name')=='StartButton').find('AttributeList/Name').text='Permit'
        tags.find('.//SW.Tags.PlcTagTable/ObjectList').append(ET.fromstring('<SW.Tags.PlcTag ID="5" CompositionName="Tags"><AttributeList><Name>HmiCommand</Name><DataType>Bool</DataType><LogicalAddress>%M0.0</LogicalAddress></AttributeList></SW.Tags.PlcTag>'))
        source=lad(client.call('plc_read_resource',plcId='PLC_1',path=BLOCK)['xml'])
        for target,xml in [(group,ET.tostring(tags,encoding='unicode')),('p:BlockGroup/p:Blocks',source)]:
            state=client.call('plc_read_object',plcId='PLC_1',path=target);plan=client.call('plc_preview_xml_import',plcId='PLC_1',path=target,expectedFingerprint=state['fingerprint'],candidateXml=xml,overwrite=True)
            client.call('plc_apply_object_plan',planId=plan['planId'],candidateSha256=plan['candidateSha256'])
        generation=interaction.generation();generation['resources'][0]['members']=generation['resources'][0]['members'][:1]
        generation['resources'][1]['members'].append({'prototype':'PrototypeButton','name':'Status','edits':[{'xPath':'//Top','expectedValue':'80','newValue':'150'},{'xPath':'//Text','expectedValue':'启动','newValue':'状态'}]})
        generation['resources'][2]['members'][1]['edits'][0]['newValue']='Permit'
        plan=client.call('hmi_preview_generate_package',hmiId='HMI_1',expectedContentVersion=client.call('tia_get_status')['contentVersion'],specificationJson=json.dumps(generation,ensure_ascii=False));client.call('hmi_apply_object_plan',planId=plan['planId'],candidateSha256=plan['candidateSha256'])
        plan=client.call('hmi_preview_interactions',hmiId='HMI_1',expectedContentVersion=client.call('tia_get_status')['contentVersion'],programJson=json.dumps(program()),replaceExisting=False);client.call('hmi_apply_interactions',planId=plan['planId'],candidateSha256=plan['candidateSha256'])
        client.call('plc_compile',plcId='PLC_1');client.call('hmi_compile',hmiId='HMI_1');client.call('tia_save_project',expectedProjectPath=project)
        before=client.call('tia_get_status');version=before['contentVersion'];disk=hashlib.sha256(Path(project).read_bytes()).hexdigest();spec=specification()
        def run(value):return client.call('tia_verify_coupled_scenarios',plcId='PLC_1',hmiId='HMI_1',path=BLOCK,expectedContentVersion=version,scenariosJson=json.dumps(value,ensure_ascii=False))
        result=run(spec);assert result['passed'] and result['executedSteps']==20 and result['executedScans']==22 and result==run(spec)
        assert client.call('tia_get_status')==before and hashlib.sha256(Path(project).read_bytes()).hexdigest()==disk
        stale=result['scenarios'][1]['steps'][5];assert stale['feedbackQuality']=='stale' and stale['plcChecks'][0]['actual'] and not stale['hmiChecks'][2]['actual']
        recovered=result['scenarios'][2]['steps'][2];assert recovered['outcome']=='ok' and next(v['value'] for v in recovered['hmiBeforeEvent'] if v['tag']=='Motor_Run')
        report['checks']['clickScanFeedbackVirtualTimeAndRecovery']=True
        wrong=copy.deepcopy(spec);wrong['scenarios'][1]['steps'][5]['expectQuality']='good';assert not run(wrong)['passed'];assert client.raw('tia_export_handover',expectedProjectPath=project).get('isError')
        invalid=copy.deepcopy(spec);invalid['scenarios'][0]['steps'][0]['inputs'][0]['components']=['HmiCommand']
        assert client.raw('tia_verify_coupled_scenarios',plcId='PLC_1',hmiId='HMI_1',path=BLOCK,expectedContentVersion=version,scenariosJson=json.dumps(invalid)).get('isError')
        assert client.raw('tia_verify_coupled_scenarios',plcId='PLC_1',hmiId='HMI_1',path=BLOCK,expectedContentVersion='0'*64,scenariosJson=json.dumps(spec)).get('isError')
        report['checks']['qualityInjectionVersionAndFailedEvidenceGuards']=True;result=run(spec)
        client.call('tia_verify_scenarios',plcId='PLC_1',path=BLOCK,expectedContentVersion=version,scenariosJson=json.dumps(independent_plc()))
        client.call('hmi_verify_scenarios',hmiId='HMI_1',expectedContentVersion=version,scenariosJson=json.dumps(independent_hmi()))
        package=client.call('tia_export_handover',expectedProjectPath=project);assert package['evidenceCount']==6
        verified=client.call('tia_verify_handover',archivePath=package['archivePath'],expectedArchiveSha256=package['sha256'],compareCurrentProject=True)
        assert verified['coupledScenarioReplayVerified'] and verified['scenarioReplayVerified'] and verified['hmiScenarioReplayVerified'];report['checks']['allThreeReplayRecordsShareOneVersion']=True
        for name,value in [('联动场景.json',spec),('按钮事件.json',program()),('联动结果.json',result)]: (root/name).write_text(json.dumps(value,ensure_ascii=False,indent=2),encoding='utf-8')
        (root/'联动程序.xml').write_text(source,encoding='utf-8');shutil.copy2(project,root/'联动示例工程.mock-tia.json');shutil.copy2(package['archivePath'],root/'HMI与LAD联动交接示例.zip');report['result']=result;report['package']=package
    finally:client.close()
    readonly=protocol.MockClient(root/'model',allow_writes=False)
    try:
        assert readonly.call('tia_verify_handover',archivePath=package['archivePath'],expectedArchiveSha256=package['sha256'],compareCurrentProject=False)['coupledScenarioReplayVerified']
        readonly.call('tia_attach',processId=-16,expectedProjectPath=project)
        assert readonly.call('tia_verify_coupled_scenarios',plcId='PLC_1',hmiId='HMI_1',path=BLOCK,expectedContentVersion=version,scenariosJson=json.dumps(spec))['passed']
        assert hashlib.sha256(Path(project).read_bytes()).hexdigest()==disk;report['checks']['readonlyReceiveAndReplayDoNotWriteProject']=True
    finally:readonly.close()
    report.update(passed=True,toolCalls=len(protocol.CALLS),calls=protocol.CALLS,elapsedSeconds=time.monotonic()-started,assemblySha256=hashlib.sha256(protocol.EXE.with_suffix('.dll').read_bytes()).hexdigest())
    (root/'coupled-protocol.json').write_text(json.dumps(report,ensure_ascii=False,indent=2),encoding='utf-8');print(json.dumps({k:v for k,v in report.items() if k not in ('calls','result')},ensure_ascii=False))
if __name__=='__main__':main()
