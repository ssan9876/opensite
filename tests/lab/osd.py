"""Drives the site for osd.sh: sets everything up through the console's API, then watches the computer."""
import http.cookiejar, json, os, re, ssl, subprocess, sys, time, urllib.error, urllib.request
W, BASE = '/lab/osd', 'https://10.77.0.1:8653'
tls = ssl._create_unverified_context()
web = urllib.request.build_opener(urllib.request.HTTPSHandler(context=tls), urllib.request.HTTPCookieProcessor(http.cookiejar.CookieJar()))

def api(path, body=None, method=None):
    r = urllib.request.Request(BASE + '/api' + path, None if body is None else json.dumps(body).encode(), {'X-OpenSite': '1', 'Content-Type': 'application/json'}, method=method)
    try:
        t = web.open(r, timeout=60).read()
    except urllib.error.HTTPError as e:
        sys.exit(f'{method or ""} {path}: {e.code} {e.read().decode()[:500]}')
    return json.loads(t) if t else None

def until(what, look, seconds):
    end = time.time() + seconds
    while time.time() < end:
        v = look()
        if v: return v
        time.sleep(1)
    sys.exit('Timed out: ' + what)

def login():
    for _ in range(60):
        try: api('/login', {'userName': 'admin', 'password': 'correct horse battery 9'}); return
        except (urllib.error.URLError, ConnectionError): time.sleep(1)
    sys.exit('The site does not answer.')

def prepare(dp):
    login()
    src = W + '/content/source/'
    own = api('/distribution-points')[0]
    target = own['id']
    if dp:
        target = api('/distribution-points', {'hostName': 'dp.lab.test', 'port': 8644, 'validateDays': 7, 'pxe': True, 'boundaryGroupIds': [1]})['id']
        i = api(f'/distribution-points/{target}/install', {'platform': 'linux'})
        print(i)
        token = re.search(r'--token (\S+)', json.dumps(i)).group(1)
        authority = re.search(r'--authority (\S+)', json.dumps(i)).group(1)
        env = dict(os.environ, OPENSITE_DP_DATA=W + '/dp', DOTNET_BUNDLE_EXTRACT_BASE_DIR=W + '/x2')
        subprocess.run(['ip', 'netns', 'exec', 'dp', W + '/opensite-dp', 'enroll', '--server', 'site.lab.test:8653', '--authority', authority, '--token', token, '--port', '8644', '--content', W + '/dpcontent'], env=env, check=True)
        subprocess.Popen(['ip', 'netns', 'exec', 'dp', W + '/opensite-dp', 'run'], env=env, stdout=open(os.environ['O_DIR'] + '/dp.log', 'w'), stderr=subprocess.STDOUT, start_new_session=True)
    else:
        api(f'/distribution-points/{target}', {**own, 'pxe': True}, 'PUT')
    boot = api('/images/boot', {'name': 'Windows PE', 'source': src + 'winpe.wim', 'dpIds': [target]})['id']
    image = api('/images/os', {'name': 'Stand-in', 'source': src + 'standin.wim', 'dpIds': [target]})['id']
    os.makedirs(src + 'app'); open(src + 'app/setup.cmd', 'w').write('@echo off\r\nmkdir "%SystemDrive%\\Apps" 2>nul\r\ncopy "%~dp0data.txt" "%SystemDrive%\\Apps\\%1.txt"\r\nif "%1"=="first" exit /b 3010\r\nexit /b 0\r\n')
    open(src + 'app/data.txt', 'w').write('hello')
    apps = [api('/applications', {'name': 'App ' + n, 'version': '1.0', 'publisher': 'Lab', 'types': [{'name': 'Files', 'install': 'setup.cmd ' + n, 'source': src + 'app', 'detection': [{'kind': 'file', 'path': f'%SystemDrive%\\Apps\\{n}.txt', 'test': 'exists'}]}]})['id'] for n in ('first', 'second')]
    def everything():
        rows = api('/packages?all=true')
        for r in rows:
            if r['status'] == 'Failed': sys.exit(f'{r["name"]}: {r["error"]}')
        return rows if all(r['status'] == 'Ready' for r in rows) else None
    until('content read', everything, 120)
    for a in apps: api(f'/applications/{a}/targets', {'dpIds': [target], 'groupIds': []}, 'PUT')
    def step(id, type, name, **k): return {'id': id, 'type': type, 'name': name, **k}
    steps = [
        step('g1', 'group', 'Prepare', children=[
            step('disk', 'partition-disk', 'Partition Disk'),
            step('image', 'apply-image', 'Apply Operating System', settings={'image': str(image), 'index': '1'}),
            step('win', 'windows-settings', 'Windows Settings', settings={'computerName': 'OSD-%SerialNumber%', 'timeZone': 'UTC'}),
            step('flat', 'run-command', 'Make the stand-in start from disk', settings={'command': 'bcdedit /store %EfiDrive%\\EFI\\Microsoft\\Boot\\BCD /set {default} winpe yes'}),
            step('agent', 'setup-agent', 'Setup Windows and Agent')]),
        step('never', 'run-command', 'Not for this model', settings={'command': 'exit 9'}, condition={'kind': 'variable', 'variable': 'Model', 'test': 'equals', 'value': 'Other'}),
        step('apps', 'install-application', 'Install Applications', settings={'apps': f'{apps[0]},{apps[1]}'}),
        step('bad', 'run-command', 'Fails but continues', settings={'command': 'cmd /c exit 5'}, continueOnError=True),
        step('end', 'run-command', 'Look around', settings={'command': 'cmd /c "echo %ComputerName% %OSDrive% && dir %SystemDrive%\\Apps && if exist %SystemDrive%\\Windows\\Panther\\unattend.xml exit 7"'})]
    seq = api('/task-sequences', {'name': 'Lab sequence', 'bootImageId': boot, 'steps': steps, 'secrets': {'win/adminPassword': 'Lab-only-Passw0rd'}})['id']
    pc = api('/devices/import', {'name': 'BLANK1', 'mac': '52:54:00:12:34:56'})['id']
    limit = next(c['id'] for c in api('/collections') if c['builtIn'] and not c['unknown'])
    col = api('/collections', {'name': 'Rebuild', 'limitingId': limit, 'rules': [{'kind': 'direct', 'deviceId': pc}]})['id']
    api('/osd-deployments', {'sequenceId': seq, 'collectionId': col, 'required': True, 'confirmDevices': 1})
    until('content on the distribution point', lambda: not api(f'/task-sequences/{seq}')['missing'], 180)
    print(until('PXE ready', lambda: next((d['pxeStatus'] for d in api('/distribution-points') if d['id'] == target and (d['pxeStatus'] or '').startswith('Ready')), None), 120))

def watch(seconds):
    login(); start = time.time(); last = None
    while time.time() - start < seconds and os.path.exists(f'/proc/{sys.argv[3]}'):
        runs = api('/osd-runs')
        if runs:
            now = (runs[0]['status'], runs[0]['step'], runs[0]['message'])
            if now != last and (last is None or now[:2] != last[:2]): print(f'{time.time() - start:5.0f}s {now[0]} {runs[0]["step"]}/{runs[0]["steps"]} {now[2]}', flush=True)
            last = now
            if runs[0]['status'] != 'Running':
                print(api(f'/osd-runs/{runs[0]["id"]}/log')['log'])
                if runs[0]['status'] != 'Succeeded': return 1
                d = until('device online with inventory', lambda: next((x for x in api('/devices') if x.get('lastSeen') and x.get('agentVersion')), None), 120)
                print('DEVICE', json.dumps(d)); print('ALL', len(api('/devices')), 'devices')
                print(f'PASS after {time.time() - start:.0f}s'); return 0
        time.sleep(2)
    print('TIMEOUT, or the virtual machine ended', last); return 1

sys.exit(prepare(sys.argv[2] if len(sys.argv) > 2 else '') if sys.argv[1] == 'prepare' else watch(int(sys.argv[2])))
