"""通过发布 MCP 验收虚拟时间 TON/CTU，保留可复查规格与交接证据。"""
import argparse
import copy
import hashlib
import json
from pathlib import Path
import shutil
import time
import xml.etree.ElementTree as ET
import test_mock_protocol as protocol

NS='http://www.siemens.com/automation/Openness/SW/NetworkSource/FlgNet/v4'

def program(source):
    doc=ET.fromstring(source)
    timer=doc.find('.//{'+NS+'}FlgNet')
    timer.clear()
    timer.extend(ET.fromstring(f'''<FlgNet xmlns="{NS}"><Parts>
      <Access Scope="GlobalVariable" UId="1"><Symbol><Component Name="StartButton"/></Symbol></Access>
      <Access Scope="GlobalVariable" UId="2"><Symbol><Component Name="MotorRun"/></Symbol></Access>
      <Access Scope="LiteralConstant" UId="3"><Constant><ConstantType>Time</ConstantType><ConstantValue>T#100ms</ConstantValue></Constant></Access>
      <Part Name="Contact" UId="4"/><Part Name="TON" Version="1.0" UId="5"><Instance Scope="GlobalVariable" UId="6"><Component Name="DelayDB"/></Instance></Part><Part Name="Coil" UId="7"/>
      </Parts><Wires><Wire UId="8"><Powerrail/><NameCon UId="4" Name="in"/></Wire><Wire UId="9"><IdentCon UId="1"/><NameCon UId="4" Name="operand"/></Wire><Wire UId="10"><NameCon UId="4" Name="out"/><NameCon UId="5" Name="in"/></Wire><Wire UId="11"><IdentCon UId="3"/><NameCon UId="5" Name="pt"/></Wire><Wire UId="12"><NameCon UId="5" Name="q"/><NameCon UId="7" Name="in"/></Wire><Wire UId="13"><IdentCon UId="2"/><NameCon UId="7" Name="operand"/></Wire></Wires></FlgNet>'''))
    unit=copy.deepcopy(doc.find('.//SW.Blocks.CompileUnit'));unit.set('ID','D');unit.remove(unit.find('ObjectList'))
    counter=unit.find('.//{'+NS+'}FlgNet');counter.clear()
    counter.extend(ET.fromstring(f'''<FlgNet xmlns="{NS}"><Parts>
      <Access Scope="GlobalVariable" UId="1"><Symbol><Component Name="MotorRun"/></Symbol></Access>
      <Access Scope="GlobalVariable" UId="2"><Symbol><Component Name="StopButton"/></Symbol></Access>
      <Access Scope="GlobalVariable" UId="3"><Symbol><Component Name="CountDone"/></Symbol></Access>
      <Access Scope="LiteralConstant" UId="4"><Constant><ConstantType>Int</ConstantType><ConstantValue>2</ConstantValue></Constant></Access>
      <Part Name="CTU" Version="1.0" UId="5"><TemplateValue Name="value_type" Type="Type">Int</TemplateValue><Instance Scope="GlobalVariable" UId="6"><Component Name="CountDB"/></Instance></Part><Part Name="Coil" UId="7"/>
      </Parts><Wires><Wire UId="8"><IdentCon UId="1"/><NameCon UId="5" Name="cu"/></Wire><Wire UId="9"><IdentCon UId="2"/><NameCon UId="5" Name="r"/></Wire><Wire UId="10"><IdentCon UId="4"/><NameCon UId="5" Name="pv"/></Wire><Wire UId="11"><NameCon UId="5" Name="q"/><NameCon UId="7" Name="in"/></Wire><Wire UId="12"><IdentCon UId="3"/><NameCon UId="7" Name="operand"/></Wire></Wires></FlgNet>'''))
    doc.find('.//SW.Blocks.FC/ObjectList').append(unit)
    return ET.tostring(doc,encoding='unicode')

def specification():
    def value(name,v):return {'components':[name],'value':v}
    def step(name,ms,start,reset,et,cv,scans=1):return {'name':name,'advanceMs':ms,'scans':scans,
        'inputs':[value('StartButton',start),value('StopButton',reset)],'expect':[value('MotorRun',et==100),value('CountDone',cv>=2)],
        'expectInstances':[{'instance':'DelayDB','q':et==100,'etMs':et},{'instance':'CountDB','q':cv>=2,'cv':cv}]}
    def case(name,category,steps):return {'name':name,'category':category,'resetInstances':True,'initialState':[value('MotorRun',False),value('CountDone',False)],'steps':steps}
    return {'name':'延时完成后计数','virtualTime':True,'scenarios':[
        case('正常','normal',[step('开始',0,True,False,0,0),step('未到时',99,True,False,99,0),step('恰好到时',1,True,False,100,1),step('持续高不重复',50,True,False,100,1,3),step('撤销',0,False,False,0,1),step('再开始',0,True,False,0,1),step('第二次完成',100,True,False,100,2)]),
        case('异常','abnormal',[step('开始',0,True,False,0,0),step('未到时中断',80,False,False,0,0),step('中断等待',500,False,False,0,0),step('再开始',0,True,False,0,0),step('同时复位优先',100,True,True,100,0),step('解除复位仍高',1000,True,False,100,0),step('撤销',0,False,False,0,0),step('重启',0,True,False,0,0),step('重新计数',100,True,False,100,1)]),
        case('恢复','recovery',[step('开始',0,True,False,0,0),step('完成',100,True,False,100,1),step('停机复位',0,False,True,0,0),step('重新开始',0,True,False,0,0),step('恢复完成',100,True,False,100,1)])]}

def main():
    parser=argparse.ArgumentParser(description=__doc__);parser.add_argument('executable',type=Path);parser.add_argument('--root',type=Path,required=True)
    args=parser.parse_args();root=args.root.resolve();root.mkdir(parents=True,exist_ok=False);protocol.EXE=args.executable.resolve()
    started=time.monotonic();report={'passed':False,'checks':{},'screenshots':0};client=protocol.MockClient(root/'model')
    path='p:BlockGroup/p:Blocks/n:Main_LAD';suite=specification()
    try:
        process=client.call('tia_list_processes')[0];project=process['projectPath'];client.call('tia_attach',processId=process['processId'],expectedProjectPath=project)
        xml=program(client.call('plc_read_resource',plcId='PLC_1',path=path)['xml'])
        tags_path='p:TagTableGroup/p:TagTables/n:DefaultTags';tags=ET.fromstring(client.call('plc_read_resource',plcId='PLC_1',path=tags_path)['xml'])
        tags.find('.//SW.Tags.PlcTagTable/ObjectList').append(ET.fromstring('<SW.Tags.PlcTag ID="5" CompositionName="Tags"><AttributeList><Name>CountDone</Name><DataType>Bool</DataType><LogicalAddress>%Q0.1</LogicalAddress></AttributeList></SW.Tags.PlcTag>'))
        for group,candidate in [('p:TagTableGroup/p:TagTables',ET.tostring(tags,encoding='unicode')),('p:BlockGroup/p:Blocks',xml)]:
            fingerprint=client.call('plc_read_object',plcId='PLC_1',path=group)['fingerprint']
            plan=client.call('plc_preview_xml_import',plcId='PLC_1',path=group,expectedFingerprint=fingerprint,candidateXml=candidate,overwrite=True)
            client.call('plc_apply_object_plan',planId=plan['planId'],candidateSha256=plan['candidateSha256'])
        client.call('plc_compile',plcId='PLC_1');client.call('hmi_compile',hmiId='HMI_1');client.call('tia_save_project',expectedProjectPath=project)
        status=client.call('tia_get_status');version=status['contentVersion'];before=hashlib.sha256(Path(project).read_bytes()).hexdigest()
        def run(spec):return client.call('tia_verify_scenarios',plcId='PLC_1',path=path,expectedContentVersion=version,scenariosJson=json.dumps(spec,ensure_ascii=False))
        result=run(suite);assert result['passed'] and result['executedScans']==23 and result['engineVersion']=='ton-ctu-int-v1'
        assert result==run(suite) and client.call('tia_get_status')==status
        assert hashlib.sha256(Path(project).read_bytes()).hexdigest()==before
        report['checks']['virtualBoundariesCounterEdgesRecoveryAndDeterminism']=True
        wrong=copy.deepcopy(suite);wrong['scenarios'][0]['steps'][0]['expectInstances'][0]['etMs']=1
        failed=run(wrong);assert not failed['passed'] and failed['executedScans']==1 and failed['scenarios'][1]['status']=='not_run'
        assert client.raw('tia_export_handover',expectedProjectPath=project).get('isError')
        invalid=copy.deepcopy(suite);invalid['scenarios'][0]['steps'][0]['advanceMs']=-1
        assert client.raw('tia_verify_scenarios',plcId='PLC_1',path=path,expectedContentVersion=version,scenariosJson=json.dumps(invalid)).get('isError')
        assert client.raw('tia_verify_scenarios',plcId='PLC_1',path=path,expectedContentVersion='0'*64,scenariosJson=json.dumps(suite)).get('isError')
        report['checks']['badExpectationTimeAndVersionRejected']=True
        result=run(suite);package=client.call('tia_export_handover',expectedProjectPath=project)
        verified=client.call('tia_verify_handover',archivePath=package['archivePath'],expectedArchiveSha256=package['sha256'],compareCurrentProject=True)
        assert verified['scenarioReplayVerified'] and verified['workspaceMatch']
        report['checks']['handoverReplaysTimedEvidence']=True;report['result']=result;report['package']=package
        shutil.copy2(package['archivePath'],root/'虚拟时间交接示例.zip')
        for name,data in [('虚拟时间场景.json',suite),('虚拟时间结果.json',result)]:
            (root/name).write_text(json.dumps(data,ensure_ascii=False,indent=2),encoding='utf-8')
        (root/'虚拟时间程序.xml').write_text(xml,encoding='utf-8')
        (root/'虚拟时间交接示例.sha256').write_text(package['sha256']+'  虚拟时间交接示例.zip\n',encoding='utf-8')
    finally:client.close()
    receiver=protocol.MockClient(root/'model',allow_writes=False)
    try:
        assert receiver.call('tia_verify_handover',archivePath=package['archivePath'],expectedArchiveSha256=package['sha256'],compareCurrentProject=False)['scenarioReplayVerified']
        receiver.call('tia_attach',processId=-16,expectedProjectPath=project)
        assert receiver.call('tia_verify_scenarios',plcId='PLC_1',path=path,expectedContentVersion=version,scenariosJson=json.dumps(suite))['passed']
        report['checks']['readOnlyReceiverReplaysWithoutWrites']=True
    finally:receiver.close()
    report.update(passed=True,elapsedSeconds=round(time.monotonic()-started,6),toolCalls=len(protocol.CALLS),calls=protocol.CALLS,
        assemblySha256=hashlib.sha256(protocol.EXE.with_suffix('.dll').read_bytes()).hexdigest())
    (root/'timed-protocol.json').write_text(json.dumps(report,ensure_ascii=False,indent=2),encoding='utf-8')
    print(json.dumps({k:v for k,v in report.items() if k not in ('calls','result')},ensure_ascii=False))

if __name__=='__main__':main()
