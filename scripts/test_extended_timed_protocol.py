"""通过发布程序验证TOF/TP/CTD/CTUD三类场景与交接重放。"""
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
NAMES=['StartButton','StopButton','ResetButton','LoadButton']
def pins(kind):return ['cu','cd','r','ld'] if kind=='CTUD' else ['cd','ld'] if kind=='CTD' else ['in']
def xml(source,kind):
    doc=ET.fromstring(source);net=doc.find('.//{'+NS+'}FlgNet');net.clear();parts=ET.SubElement(net,'{'+NS+'}Parts');wires=ET.SubElement(net,'{'+NS+'}Wires');number=0
    def uid():
        nonlocal number
        number+=1;return str(number)
    def element(name,**attrs):return ET.Element('{'+NS+'}'+name,attrs)
    def pin(id,name):return element('NameCon',UId=id,Name=name)
    def wire(a,b):w=element('Wire',UId=uid());w.extend([a,b]);wires.append(w)
    def symbol(name):
        id=uid();a=element('Access',Scope='GlobalVariable',UId=id);s=element('Symbol');s.append(element('Component',Name=name));a.append(s);parts.append(a);return id
    id=uid();part=element('Part',Name=kind,Version='1.0',UId=id);parts.append(part)
    if kind.startswith('C'):
        t=element('TemplateValue',Name='value_type',Type='Type');t.text='Int';part.append(t)
    instance=element('Instance',Scope='GlobalVariable',UId=uid());instance.append(element('Component',Name='StateDB'));part.append(instance)
    for i,p in enumerate(pins(kind)):wire(element('IdentCon',UId=symbol(NAMES[i])),pin(id,p))
    preset=uid();access=element('Access',Scope='LiteralConstant',UId=preset);constant=element('Constant');timer=not kind.startswith('C')
    for name,value in [('ConstantType','Time' if timer else 'Int'),('ConstantValue','T#100ms' if timer else '2')]:
        e=element(name);e.text=value;constant.append(e)
    access.append(constant);parts.append(access);wire(element('IdentCon',UId=preset),pin(id,'pt' if timer else 'pv'))
    for i,p in enumerate(['qu','qd'] if kind=='CTUD' else ['q']):
        coil=uid();parts.append(element('Part',Name='Coil',UId=coil));wire(pin(id,p),pin(coil,'in'));wire(element('IdentCon',UId=symbol('MotorRun' if i==0 else 'CountDone')),pin(coil,'operand'))
    return ET.tostring(doc,encoding='unicode')

def specification(kind):
    def value(name,v):return {'components':[name],'value':v}
    def step(name,ms,bits,q,number,qd=False):
        observation={'instance':'StateDB','qu':q,'qd':qd,'cv':number} if kind=='CTUD' else {'instance':'StateDB','q':q,('cv' if kind=='CTD' else 'etMs'):number}
        return {'name':name,'advanceMs':ms,'inputs':[value(NAMES[i],bits[i]) for i in range(len(pins(kind)))],
                'expect':[value('MotorRun',q)]+([value('CountDone',qd)] if kind=='CTUD' else []),'expectInstances':[observation]}
    def t(name,ms,input,q,et):return step(name,ms,[input],q,et)
    def d(name,input,load,cv):return step(name,0,[input,load],cv<=0,cv)
    def u(name,up,down,reset,load,cv):return step(name,0,[up,down,reset,load],cv>=2,cv,cv<=0)
    if kind=='TOF':groups=[
        [t('初始',0,False,False,0),t('接通',0,True,True,0),t('断开',10,False,True,0),t('到时前',99,False,True,99),t('到时',1,False,False,100)],
        [t('接通',0,True,True,0),t('断开',0,False,True,0),t('取消延时',50,True,True,0),t('重新断开',0,False,True,0),t('重新到时',100,False,False,100)],
        [t('接通',0,True,True,0),t('断开',0,False,True,0),t('到时',100,False,False,100),t('恢复',0,True,True,0)]]
    elif kind=='TP':groups=[
        [t('触发',0,True,True,0),t('松开不截断',50,False,True,50),t('到时前',49,False,True,99),t('到时',1,False,False,0)],
        [t('触发',0,True,True,0),t('低',20,False,True,20),t('重复沿不续期',20,True,True,40),t('原期限结束',60,True,False,100),t('保持不重启',100,True,False,100)],
        [t('触发',0,True,True,0),t('到时且低',100,False,False,0),t('重触发',0,True,True,0),t('再次到时',100,True,False,100)]]
    elif kind=='CTD':groups=[
        [d('装载',True,True,2),d('持续高不计',True,False,2),d('低',False,False,2),d('一沿',True,False,1),d('低',False,False,1),d('二沿',True,False,0),d('低',False,False,0),d('负数',True,False,-1)],
        [d('初始',False,False,0),d('同时装载优先',True,True,2),d('保持',True,False,2),d('低',False,False,2),d('新沿',True,False,1),d('装载',True,True,2)],
        [d('装载',False,True,2),d('解除',False,False,2),d('计数',True,False,1),d('恢复装载',False,True,2),d('新沿',True,False,1)]]
    else:groups=[
        [u('复位',False,False,True,False,0),u('加一',True,False,False,False,1),u('低',False,False,False,False,1),u('加二',True,False,False,False,2),u('减一',False,True,False,False,1),u('低',False,False,False,False,1),u('减二',False,True,False,False,0)],
        [u('同时沿抵消',True,True,False,False,0),u('低',False,False,False,False,0),u('装载优先',True,True,False,True,2),u('复位更优先',True,True,True,True,0),u('解除保持高',True,True,False,False,0),u('低',False,False,False,False,0),u('同时沿',True,True,False,False,0)],
        [u('复位',False,False,True,False,0),u('装载',False,False,False,True,2),u('解除',False,False,False,False,2),u('减一',False,True,False,False,1),u('加一',True,False,False,False,2),u('低',False,False,False,False,2),u('同时沿',True,True,False,False,2)]]
    return {'name':kind+'验收','virtualTime':True,'scenarios':[{'name':category,'category':category,'resetInstances':True,
        'initialState':[value('MotorRun',False)]+([value('CountDone',False)] if kind=='CTUD' else []),'steps':groups[i]} for i,category in enumerate(['normal','abnormal','recovery'])]}

def main():
    p=argparse.ArgumentParser(description=__doc__);p.add_argument('executable',type=Path);p.add_argument('--root',type=Path,required=True);args=p.parse_args()
    root=args.root.resolve();root.mkdir(parents=True,exist_ok=False);protocol.EXE=args.executable.resolve();started=time.monotonic();results=[]
    for kind in ['TOF','TP','CTD','CTUD']:
        case=root/kind;case.mkdir();client=protocol.MockClient(case/'model')
        try:
            process=client.call('tia_list_processes')[0];project=process['projectPath'];client.call('tia_attach',processId=process['processId'],expectedProjectPath=project)
            block='p:BlockGroup/p:Blocks/n:Main_LAD';source=xml(client.call('plc_read_resource',plcId='PLC_1',path=block)['xml'],kind)
            tags=ET.fromstring(client.call('plc_read_resource',plcId='PLC_1',path='p:TagTableGroup/p:TagTables/n:DefaultTags')['xml']);items=tags.find('.//SW.Tags.PlcTagTable/ObjectList')
            for i,(name,address) in enumerate([('ResetButton','%I0.2'),('LoadButton','%I0.3'),('CountDone','%Q0.1')],5):items.append(ET.fromstring(f'<SW.Tags.PlcTag ID="{i:X}" CompositionName="Tags"><AttributeList><Name>{name}</Name><DataType>Bool</DataType><LogicalAddress>{address}</LogicalAddress></AttributeList></SW.Tags.PlcTag>'))
            for group,text in [('p:TagTableGroup/p:TagTables',ET.tostring(tags,encoding='unicode')),('p:BlockGroup/p:Blocks',source)]:
                read=client.call('plc_read_object',plcId='PLC_1',path=group);plan=client.call('plc_preview_xml_import',plcId='PLC_1',path=group,expectedFingerprint=read['fingerprint'],candidateXml=text,overwrite=True);client.call('plc_apply_object_plan',planId=plan['planId'],candidateSha256=plan['candidateSha256'])
            client.call('plc_compile',plcId='PLC_1');client.call('hmi_compile',hmiId='HMI_1');client.call('tia_save_project',expectedProjectPath=project)
            spec=specification(kind);status=client.call('tia_get_status');version=status['contentVersion']
            def run(s):return client.call('tia_verify_scenarios',plcId='PLC_1',path=block,expectedContentVersion=version,scenariosJson=json.dumps(s,ensure_ascii=False))
            result=run(spec);assert result['passed'] and result['engineVersion']=='iec-time-int-v2' and result==run(spec);assert client.call('tia_get_status')==status
            wrong=copy.deepcopy(spec);wrong['scenarios'][0]['steps'][0]['expectInstances'][0]['qu' if kind=='CTUD' else 'q']=not wrong['scenarios'][0]['steps'][0]['expectInstances'][0]['qu' if kind=='CTUD' else 'q']
            assert not run(wrong)['passed'];assert client.raw('tia_export_handover',expectedProjectPath=project).get('isError');run(spec)
            package=client.call('tia_export_handover',expectedProjectPath=project);assert client.call('tia_verify_handover',archivePath=package['archivePath'],expectedArchiveSha256=package['sha256'],compareCurrentProject=True)['scenarioReplayVerified']
            shutil.copy2(package['archivePath'],case/(kind+'交接.zip'))
            for name,data in [('场景.json',spec),('结果.json',result)]: (case/name).write_text(json.dumps(data,ensure_ascii=False,indent=2),encoding='utf-8')
            (case/'程序.xml').write_text(source,encoding='utf-8');results.append({'kind':kind,'passed':True,'result':result,'package':package})
        finally:client.close()
    report={'passed':True,'cases':results,'toolCalls':len(protocol.CALLS),'calls':protocol.CALLS,'elapsedSeconds':time.monotonic()-started,'screenshots':0,'assemblySha256':hashlib.sha256(protocol.EXE.with_suffix('.dll').read_bytes()).hexdigest()}
    (root/'extended-protocol.json').write_text(json.dumps(report,ensure_ascii=False,indent=2),encoding='utf-8');print(json.dumps({k:v for k,v in report.items() if k not in ('cases','calls')},ensure_ascii=False))
if __name__=='__main__':main()
