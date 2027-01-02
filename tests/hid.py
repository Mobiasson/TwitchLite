# Runs the test program on an invisible desktop: hid.py <check.exe> <mode>
import sys, os
here = os.path.dirname(os.path.abspath(__file__)); exe, mode = sys.argv[1:3]; work = os.path.dirname(exe); log = os.path.join(work, mode + '.log')
src = open(os.path.join(here, 'measure.py'), encoding='utf-8').read(); sys.argv = ['x'] * 4
end = 'p = PI(); mp = None'; exec(src[:src.index(end) + len(end)].replace("'TLTest'", "'TL" + mode + "'"))
exe = os.path.join(work, 'check.exe')
if not k.CreateProcessW(None, C.create_unicode_buffer(f'cmd /c ""{exe}" "{work}\\{mode}.png" {mode} > "{log}" 2>&1"'), None, None, False, 0x08000000, None, work, C.byref(s), C.byref(p)): sys.exit('no start')
if k.WaitForSingleObject(W.HANDLE(p.p), 150000): subprocess.run(['taskkill', '/T', '/F', '/PID', str(p.pid)], capture_output=True); print('timed out')
t = open(log, encoding='utf-8', errors='replace').read(); print(t); sys.exit(0 if 'ALL OK' in t else 1)
