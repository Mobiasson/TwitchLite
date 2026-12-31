# Runs the app on an invisible desktop, measures it, saves pictures, then closes only what it started.
import ctypes as C, ctypes.wintypes as W, sys, time, json, subprocess, os, threading, struct
exe, ch, out = sys.argv[1:4]
u = C.WinDLL('user32', use_last_error=True); k = C.WinDLL('kernel32', use_last_error=True); g = C.WinDLL('gdi32')
class SI(C.Structure):
    _fields_ = [('cb', W.DWORD), ('r', W.LPWSTR), ('desk', W.LPWSTR), ('t', W.LPWSTR)] + [(n, W.DWORD) for n in 'x y xs ys xc yc fa fl'.split()] + [('sw', W.WORD), ('c2', W.WORD), ('r2', C.c_void_p), ('i', W.HANDLE), ('o', W.HANDLE), ('e', W.HANDLE)]
class PI(C.Structure):
    _fields_ = [('p', W.HANDLE), ('t', W.HANDLE), ('pid', W.DWORD), ('tid', W.DWORD)]
u.CreateDesktopW.restype = W.HANDLE
d = u.CreateDesktopW('TLTest', None, None, 0, 0x10000000, None)
if not d: sys.exit('no hidden desktop')
s = SI(); s.cb = C.sizeof(s); s.desk = 'TLTest'; p = PI(); mp = None
if not k.CreateProcessW(None, C.create_unicode_buffer(f'"{exe}" {ch} --muted'), None, None, False, 0, None, os.path.dirname(exe), C.byref(s), C.byref(p)):
    sys.exit('start failed %d' % C.get_last_error())
def ps(c): return subprocess.run(['powershell', '-NoProfile', '-Command', c], capture_output=True, text=True, creationflags=0x08000000).stdout.strip()
def cpu(h):
    a = [W.FILETIME() for _ in range(4)]; k.GetProcessTimes(W.HANDLE(h), *[C.byref(x) for x in a])
    return sum((x.dwHighDateTime << 32) + x.dwLowDateTime for x in a[2:]) / 1e7
def shot():
    u.SetThreadDesktop(W.HANDLE(d)); u.SetProcessDPIAware(); wins = []
    CB = C.WINFUNCTYPE(W.BOOL, W.HWND, W.LPARAM)
    def cb(h, _):
        q = W.DWORD(); u.GetWindowThreadProcessId(W.HWND(h), C.byref(q))
        if q.value == p.pid and u.IsWindowVisible(W.HWND(h)): wins.append(h)
        return True
    c = CB(cb); u.EnumDesktopWindows(W.HANDLE(d), c, 0)
    for f in (u.GetDC, g.CreateCompatibleDC, g.CreateCompatibleBitmap, g.SelectObject): f.restype = C.c_void_p
    for i, h in enumerate(wins):
        r = W.RECT(); u.GetWindowRect(W.HWND(h), C.byref(r)); w, hh = r.right - r.left, r.bottom - r.top
        if w < 200: continue
        s0 = u.GetDC(None); m = g.CreateCompatibleDC(C.c_void_p(s0)); b = g.CreateCompatibleBitmap(C.c_void_p(s0), w, hh)
        g.SelectObject(C.c_void_p(m), C.c_void_p(b)); u.PrintWindow(W.HWND(h), C.c_void_p(m), 2)
        hd = struct.pack('<IiiHHIIiiII', 40, w, -hh, 1, 32, 0, 0, 0, 0, 0, 0); buf = C.create_string_buffer(w * hh * 4)
        g.GetDIBits(C.c_void_p(m), C.c_void_p(b), 0, hh, buf, C.create_string_buffer(hd), 0)
        open(f'{out}/win{i}.bmp', 'wb').write(b'BM' + struct.pack('<IHHI', 54 + len(buf.raw), 0, 0, 54) + hd + buf.raw); print('window', w, hh)
def shoot(): th = threading.Thread(target=shot); th.start(); th.join(10)
try:
    pipe = f'\\\\.\\pipe\\twitchlite-{p.pid}-1'; t = time.time(); f = None
    while time.time() - t < 25 and not f:
        try: f = open(pipe, 'r+b', buffering=0)
        except OSError: time.sleep(.3)
    if not f: shoot(); sys.exit('no player after 25s')
    print('player up after %.1fs' % (time.time() - t))
    def cmd(*a):
        f.write((json.dumps({'command': a, 'request_id': 7}) + '\n').encode()); b = b''
        while True:
            c = f.read(1)
            if not c: raise SystemExit('player closed')
            b += c
            if c == b'\n':
                j = json.loads(b); b = b''
                if j.get('request_id') == 7 and 'error' in j: return j.get('data', j['error'])
    mp = cmd('get_property', 'pid'); k.OpenProcess.restype = W.HANDLE; mh = k.OpenProcess(0x1000, False, mp); time.sleep(9)
    for q in ['hwdec-current', 'video-codec', 'video-params', 'osd-dimensions', 'container-fps', 'video-bitrate', 'vf']: print(q, cmd('get_property', q))
    def measure(name, n=10):
        a, m, d0, t0 = cpu(p.p), cpu(mh), cmd('get_property', 'frame-drop-count'), time.time()
        r = ps(f"$x=(Get-Counter '\\GPU Engine(pid_{mp}_*)\\Utilization Percentage' -SampleInterval {n} -MaxSamples 1).CounterSamples; ($x|?{{$_.CookedValue -gt 0.05}}|%{{($_.InstanceName -replace '.*engtype_','')+'='+[math]::Round($_.CookedValue,1)}}) -join ' '")
        e = time.time() - t0
        print(f'{name}: window+chat {100*(cpu(p.p)-a)/e:.2f}% of one core, video {100*(cpu(mh)-m)/e:.2f}% of one core, GPU [{r}], dropped {cmd("get_property","frame-drop-count")-d0}')
    measure('BEST'); print('shot', cmd('screenshot-to-file', out + '/video.png', 'window'))
    for a, b in dict(scale='bilinear', cscale='bilinear', dscale='bilinear', deband=False).items(): cmd('set_property', a, b)
    for a in ('correct-downscaling', 'linear-downscaling', 'sigmoid-upscaling'): cmd('set_property', a, False)
    measure('LIGHT')
    print(ps(f"Get-Process -Id {p.pid},{mp} | % {{ $_.ProcessName+' RAM MB '+[math]::Round($_.WorkingSet64/1MB) }}")); shoot()
finally:
    k.TerminateProcess(W.HANDLE(p.p), 0); time.sleep(1.5)
    if mp: print('player left running after app killed:', bool(ps(f'Get-Process -Id {mp} -ErrorAction SilentlyContinue')))
