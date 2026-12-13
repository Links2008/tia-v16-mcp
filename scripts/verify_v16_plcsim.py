"""Windows-only S7-PLCSIM V16 round trip for the bundled CPU 1511 test archive.
Requires pywin32, comtypes and psutil. No default desktop input, no real PLC mode.
"""
import argparse
import ctypes
from ctypes import wintypes as w
import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys
import time
import traceback
import uuid
import psutil
import win32process
import win32event
import win32gui as gui

SCRIPT = Path(__file__).resolve()
USERNAME = "SimBench_"
COMPACT = "Siemens.Simatic.PlcSim.Compact.exe"
VPLC = "Siemens.Simatic.PlcSim.VplcHost.exe"
PROJECT = "Siemens.Automation.Portal.exe"
ADVANCED = "Siemens.Simatic.Simulation.Runtime.Instance.exe"
user = ctypes.WinDLL("user32", use_last_error=True)
user.CreateDesktopW.restype = w.HANDLE
user.CreateDesktopW.argtypes = [w.LPCWSTR,w.LPCWSTR,w.LPVOID,w.DWORD,w.DWORD,w.LPVOID]
user.GetThreadDesktop.restype = w.HANDLE
user.GetUserObjectInformationW.argtypes = [w.HANDLE,ctypes.c_int,w.LPVOID,w.DWORD,ctypes.POINTER(w.DWORD)]
user.CloseDesktop.argtypes = [w.HANDLE]


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


def private_desktop(name):
    buf, count = ctypes.create_unicode_buffer(256), w.DWORD()
    desktop = user.GetThreadDesktop(ctypes.windll.kernel32.GetCurrentThreadId())
    require(user.GetUserObjectInformationW(desktop,2,buf,ctypes.sizeof(buf),ctypes.byref(count))
            and buf.value == name and name.startswith(USERNAME), "Private desktop required")


def wait(fn, label, timeout=45):
    end = time.monotonic()+timeout
    while time.monotonic()<end:
        result = fn()
        if result:
            return result
        time.sleep(.35)
    raise TimeoutError(label)


def existing():
    return [p.pid for p in psutil.process_iter(['name']) if p.info['name'] in (COMPACT,VPLC,ADVANCED)]


def launch(args):
    require(not existing(),"Close other PLCSIM instances first. No existing instance will be used.")
    args.output.mkdir(parents=True,exist_ok=False)
    name = USERNAME+uuid.uuid4().hex
    desktop = user.CreateDesktopW(name,None,None,0,0x1ff,None)
    require(desktop,"Cannot create test desktop")
    try:
        startup = win32process.STARTUPINFO()
        startup.lpDesktop = "WinSta0\\"+name
        startup.dwFlags, startup.wShowWindow = 1, 0
        cmd = [sys.executable,'-X','utf8',str(SCRIPT),'--bin',str(args.bin),'--api',str(args.api),
               '--archive',str(args.archive),'--output',str(args.output),'--worker',name]
        proc,thread,pid,tid = win32process.CreateProcess(sys.executable,subprocess.list2cmdline(cmd),None,None,
            False,subprocess.CREATE_NO_WINDOW,None,str(args.output),startup)
        win32event.WaitForSingleObject(proc,win32event.INFINITE)
        code=win32process.GetExitCodeProcess(proc)
        print((args.output/'progress.log').read_text('utf8'))
        require(code==0,"Simulation check failed. See progress.log and compile.log.")
    finally:
        user.CloseDesktop(desktop)


def worker(args):
    private_desktop(args.worker)
    user.SetProcessDPIAware()
    import comtypes.client
    comtypes.client.GetModule("UIAutomationCore.dll")
    from comtypes.gen import UIAutomationClient as ui
    au = comtypes.client.CreateObject(ui.CUIAutomation,interface=ui.IUIAutomation)
    def note(message):
        with (args.output/'progress.log').open('a',encoding='utf8') as log:
            print(time.strftime('%H:%M:%S'),message,file=log,flush=True)
    def windows(pid):
        result=[]
        def collect(h,_):
            if gui.IsWindowVisible(h) and win32process.GetWindowThreadProcessId(h)[1]==pid:
                result.append(h)
            return True
        gui.EnumWindows(collect,None)
        return result
    def get(hwnd,field,prop=30011):
        return au.ElementFromHandle(hwnd).FindFirst(4,au.CreatePropertyCondition(prop,field))
    def window(pid,field,prop=30011):
        for h in windows(pid):
            node=au.ElementFromHandle(h)
            if node.CurrentAutomationId==field or get(h,field,prop):
                return h
    def act(hwnd,field,op='invoke',prop=30011,value=None):
        row=wait(lambda:get(hwnd,field,prop),field)
        require(row.CurrentIsEnabled and row.CurrentProcessId==win32process.GetWindowThreadProcessId(hwnd)[1],"Unexpected or disabled control "+field)
        if op=='invoke':
            row.GetCurrentPattern(10000).QueryInterface(ui.IUIAutomationInvokePattern).Invoke()
        elif op=='select':
            row.GetCurrentPattern(10010).QueryInterface(ui.IUIAutomationSelectionItemPattern).Select()
        elif op=='value':
            box=row.GetCurrentPattern(10002).QueryInterface(ui.IUIAutomationValuePattern)
            box.SetValue(value)
            require(box.CurrentValue==value,"Failed input readback")
    def find_child(name):
        for p in psutil.Process(compact.pid).children():
            if p.name()==name and Path(p.exe()).resolve()==args.bin/name:
                return p
    def nav(key,expand=False):
        def locate():
            tree=get(hwnd,'ProjectNavigationTree')
            if not tree:return
            nodes=tree.FindAll(4,au.CreateTrueCondition())
            for index in range(nodes.Length):
                item=nodes.GetElement(index)
                if key in (item.CurrentName or ''):
                    return item
        row=wait(locate,key)
        b=row.CurrentBoundingRectangle
        require(row.CurrentProcessId==portal.pid and b.bottom>b.top,"Tree row not visible")
        x=b.left+round((b.bottom-b.top)*1.48) if expand else b.left+round((b.bottom-b.top)*3.1)
        y=(b.bottom+b.top)//2
        target=hwnd
        while True:
            offset=gui.ScreenToClient(target,(x,y))
            child=gui.ChildWindowFromPointEx(target,offset,7)
            if not child or child==target:break
            require(win32process.GetWindowThreadProcessId(child)[1]==portal.pid,"Unexpected child")
            target=child
        require(target!=hwnd and gui.IsChild(get(hwnd,'ProjectNavigationTree').CurrentNativeWindowHandle,target),"Wrong grid")
        for msg in ([513,514] if expand else [513,514,515,514]):
            gui.PostMessage(target,msg,0 if msg==514 else 1,offset[0] | offset[1]<<16)
    def values():
        table=get(hwnd,"SimTableEditor")
        if not table:return {}
        nodes=table.FindAll(4,au.CreateTrueCondition())
        raw={}
        for j in range(nodes.Length):
            el=nodes.GetElement(j)
            parts=(el.CurrentName or '').split(':')
            if len(parts)==2 and parts[0].isdigit() and parts[1] in ('Name','Monitor','Address'):
                raw.setdefault(parts[0],{})[parts[1]]=el.GetCurrentPropertyValue(30045)
        return {r['Name'].split('Text=')[-1].strip('"'): [r.get('Address'),r.get('Monitor')] for r in raw.values()
                if 'Bench' in r.get('Name','')}
    require(not existing(),"Simulator already running")
    note("Starting private S7-PLCSIM V16")
    compact=subprocess.Popen([str(args.bin/COMPACT)],cwd=args.bin,creationflags=subprocess.CREATE_NO_WINDOW)
    hwnd=portal=virtual=None
    try:
        small=wait(lambda:window(compact.pid,"CpuSelectionComboBox"),"Compact view")
        act(small,"S7-1500","select",30005)
        require(get(small,"S7-1500",30005).GetCurrentPropertyValue(30079),"Wrong CPU family")
        act(small,"SwitchToProjectViewButton")
        portal=wait(lambda:find_child(PROJECT),"PLCSIM Project View")
        hwnd=wait(lambda:window(portal.pid,"btnPower"),"PLCSIM power")
        require(not find_child(VPLC),"Unexpected running virtual CPU")
        act(hwnd,"btnPower")
        virtual=wait(lambda:find_child(VPLC),"Private simulator host")
        note("Owned virtual CPU started")
        wait(lambda:get(hwnd,'Execute.StartCPU_StartCPU',30005).CurrentIsEnabled,"Waiting for virtual CPU")
        command=[os.path.join(os.environ['WINDIR'],'System32','WindowsPowerShell','v1.0','powershell.exe'),
                 '-NoProfile','-NonInteractive','-File',str(SCRIPT.with_name('v16_simulation_fixture.ps1')),
                 '-Api',str(args.api),'-Archive',str(args.archive),'-Folder',str(args.output/'source'),
                 '-VplcPid',str(virtual.pid),'-CompactPid',str(compact.pid),'-SimBin',str(args.bin)]
        with (args.output/'compile.log').open('wb') as log:
            env = {k:v for k,v in os.environ.items() if k.lower() != 'psmodulepath'}
            subprocess.run(command,stdout=log,stderr=subprocess.STDOUT,check=True,timeout=210,env=env,
                           creationflags=subprocess.CREATE_NO_WINDOW)
        wait(lambda:get(hwnd,'Execute.StopCPU_StopCPU',30005).CurrentIsEnabled,"RUN state")
        note("S7-PLCSIM running, creating private SIM table")
        act(hwnd,'ProjectHandler.NewProject_NewProject',prop=30005)
        dlg=wait(lambda:window(portal.pid,'m_NameTextBox'),"New simulation project")
        act(dlg,'m_NameTextBox','value',value='BenchV16')
        act(dlg,'m_PathTextBox','value',value=str(args.output))
        act(dlg,'m_AuthorTextBox','value',value='Sample')
        act(dlg,'CreateNewProjectDialog.Create',prop=30005)
        wait(lambda:gui.IsWindowEnabled(hwnd) and str(args.output/'BenchV16') in gui.GetWindowText(hwnd),"Simulation project")
        nav('ID_SimTableFolderText:',True)
        nav('_1:1E1C1007-')
        act(hwnd,'UI.PlcSim.SimTable.FillValues_ICO_PE_Tag',prop=30005)
        # The first UIA rows can be placeholders before the monitor's first refresh.
        # Synchronize on a changing scan count, independently of the three expected values.
        def monitor_ready():
            data = values()
            count = data.get("BenchCounter", ["", ""])[1]
            return data if len(data) == 5 and str(count).isdigit() else None
        first = wait(monitor_ready, "SIM table loading", 18)
        wait(lambda: (r := monitor_ready()) and r['BenchCounter'][1] != first['BenchCounter'][1],
             "No changing simulation counter", 18)
        expected={'BenchLow':['%MW110','0'],'BenchMid':['%MW112','43'],'BenchHigh':['%MW114','100'],'BenchPass':['%M116.0','TRUE']}
        samples=[]
        for n in range(3):
            rows=wait(monitor_ready,"SIM table monitor",18)
            samples.append(rows)
            note(json.dumps(rows))
            time.sleep(.5)
        passed=all(all(v==r.get(k) for k,v in expected.items()) and r['BenchCounter'][0]=='%MW118' for r in samples)
        passed=passed and len({int(r['BenchCounter'][1]) for r in samples})>1
        result=dict(simulator='S7-PLCSIM V16',interface='PLCSIM 1 X1',physicalDevice=False,
                    inputs=[-7,43,147],expected=[0,43,100],samples=samples,passed=passed)
        (args.output/'result.json').write_text(json.dumps(result,indent=2),encoding='utf8')
        require(passed,"Virtual scan outputs or counter did not match")
        note("PASS")
    finally:
        if hwnd and portal and portal.is_running() and hwnd in windows(portal.pid):
            if virtual and virtual.is_running() and gui.IsWindowEnabled(hwnd):
                act(hwnd,"btnPower")
                wait(lambda:not virtual.is_running(),"Shutdown owned virtual CPU",20)
            gui.PostMessage(hwnd,16,0,0)
            for _ in range(40):
                if compact.poll() is not None:break
                for dialog in windows(portal.pid):
                    if dialog!=hwnd and '0100:000200' in gui.GetWindowText(dialog) and 'BenchV16' in gui.GetWindowText(hwnd):
                        act(dialog,'NoButton')
                time.sleep(.4)
        elif compact.poll() is None:
            for h in windows(compact.pid):
                if au.ElementFromHandle(h).CurrentAutomationId=='CompactViewWindow':gui.PostMessage(h,16,0,0)
        compact.wait(timeout=30)
        note('Owned simulator closed')


if __name__=='__main__':
    parser=argparse.ArgumentParser(description=__doc__)
    for name in ('bin','api','archive','output'):
        parser.add_argument('--'+name,required=True,type=lambda p:Path(p).resolve())
    parser.add_argument('--worker',help=argparse.SUPPRESS)
    args=parser.parse_args()
    if args.worker:
        try:worker(args)
        except Exception:
            with (args.output/'progress.log').open('a',encoding='utf8') as log:traceback.print_exc(file=log)
            raise SystemExit(1)
    else:
        require(hashlib.sha256(args.archive.read_bytes()).hexdigest()=='10a13d62187495d874066eb26974de3de2cb1dce7fd73f27af8dd8ca538e1c0e',"Expected the published S71500 archive")
        launch(args)
