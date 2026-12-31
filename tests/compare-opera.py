import sys,os,time,subprocess
src=open(sys.argv[2]+'/measure.py',encoding='utf-8').read(); exe,ps1=sys.argv[1],sys.argv[2]+'/compare-opera.ps1'; sys.argv=['x',exe,'caedrel',sys.argv[2]]
exec(src[:src.index('def ps(c)')])
try:
    time.sleep(14); print(subprocess.run(['powershell','-NoProfile','-ExecutionPolicy','Bypass','-File',ps1,'-Root',str(p.pid)],capture_output=True,text=True).stdout)
finally: k.TerminateProcess(W.HANDLE(p.p),0)
