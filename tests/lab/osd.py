"""Drives the site for osd.sh: sets everything up through the console's API, then watches the computer."""
import http.cookiejar, json, os, re, shutil, ssl, subprocess, sys, time, urllib.error, urllib.request
W, BASE = '/lab/osd', 'https://10.77.0.1:8653'
CAPTURE, AGAIN, MEDIA = os.environ.get('MODE') == 'capture', os.environ.get('MODE') == 'again', os.environ.get('MEDIA')
WINDOWS = os.environ.get('MODE') == 'windows'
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
    index = 1
    if WINDOWS:
        inside = api('/image-source?path=' + src + 'windows.iso')
        for i in inside: print(i['inner'], i['size'] >> 20, 'MB', [(e['index'], e['name'], e['architecture']) for e in i['editions']], flush=True)
        install = next(i for i in inside if 'install.' in i['inner'])
        index = next(e['index'] for e in install['editions'] if 'Enterprise' in e['name'])
        image = api('/images/os', {'name': 'Windows', 'source': src + 'windows.iso', 'inner': install['inner'], 'dpIds': [target]})['id']
    else: image = api('/images/os', {'name': 'Stand-in', 'source': src + 'standin.wim', 'dpIds': [target]})['id']
    os.makedirs(src + 'app'); open(src + 'app/setup.cmd', 'w').write('@echo off\r\nmkdir "%SystemDrive%\\Apps" 2>nul\r\ncopy "%~dp0data.txt" "%SystemDrive%\\Apps\\%1.txt"\r\nif "%1"=="first" exit /b 3010\r\nexit /b 0\r\n')
    open(src + 'app/data.txt', 'w').write('hello')
    apps = [api('/applications', {'name': 'App ' + n, 'version': '1.0', 'publisher': 'Lab', 'types': [{'name': 'Files', 'install': 'setup.cmd ' + n, 'source': src + 'app', 'detection': [{'kind': 'file', 'path': f'%SystemDrive%\\Apps\\{n}.txt', 'test': 'exists'}]}]})['id'] for n in ('first', 'second')]
    def everything():
        rows = api('/packages?all=true')
        for r in rows:
            if r['status'] == 'Failed': sys.exit(f'{r["name"]}: {r["error"]}')
        return rows if all(r['status'] == 'Ready' for r in rows) else None
    until('content read', everything, 1800 if WINDOWS else 120)
    for a in apps: api(f'/applications/{a}/targets', {'dpIds': [target], 'groupIds': []}, 'PUT')
    def step(id, type, name, **k): return {'id': id, 'type': type, 'name': name, **k}
    steps = [
        step('g1', 'group', 'Prepare', children=[
            step('disk', 'partition-disk', 'Partition Disk'),
            step('image', 'apply-image', 'Apply Operating System', settings={'image': str(image), 'index': str(index)}),
            step('win', 'windows-settings', 'Windows Settings', settings={'computerName': 'OSD-%SerialNumber%', 'timeZone': 'UTC'}),
            step('flat', 'run-command', 'Make the stand-in start from disk', settings={'command': 'bcdedit /store %EfiDrive%\\EFI\\Microsoft\\Boot\\BCD /set {default} winpe yes'}),
            step('agent', 'setup-agent', 'Setup Windows and Agent')]),
        step('never', 'run-command', 'Not for this model', settings={'command': 'exit 9'}, condition={'kind': 'variable', 'variable': 'Model', 'test': 'equals', 'value': 'Other'}),
        step('apps', 'install-application', 'Install Applications', settings={'apps': f'{apps[1]}' if CAPTURE or AGAIN else f'{apps[0]},{apps[1]}'}),
        step('bad', 'run-command', 'Fails but continues', settings={'command': 'cmd /c exit 5'}, continueOnError=True),
        step('end', 'run-command', 'Look around', settings={'command': 'cmd /c "echo %ComputerName% %OSDrive% && dir %SystemDrive%\\Apps && if exist %SystemDrive%\\Windows\\Panther\\unattend.xml exit 7"'})]
    if WINDOWS: steps[0]['children'] = [s for s in steps[0]['children'] if s['id'] != 'flat']
    if WINDOWS:
        steps.insert(1, step('net', 'network-settings', 'Fixed Address', settings={'mode': 'static', 'address': '%FixedAddress%', 'prefix': '24', 'gateway': '10.77.0.1', 'dns': '10.77.0.2', 'suffix': 'lab.test'}))
        if os.environ.get('TPM'): steps.append(step('bde', 'enable-bitlocker', 'Enable BitLocker'))
    if CAPTURE:
        drivers = api('/driver-packages', {'name': 'virtio', 'source': src + 'virtio', 'dpIds': [target]})['id']
        files = api('/packages', {'name': 'Files', 'source': src + 'app', 'dpIds': [target]})['id']
        until('drivers read', everything, 60)
        print([(d['inf'], d['class'], d['version'], d['architectures']) for d in api('/drivers')])
        api(f'/images/boot/{boot}/drivers', {'packageIds': [drivers]}, 'PUT')
        steps[0]['children'].insert(2, step('drv', 'auto-apply-drivers', 'Auto Apply Drivers'))
        steps += [
            step('dl', 'download-content', 'Download Package Content', settings={'package': str(files), 'folder': '%SystemDrive%\\Kept', 'variable': 'KeptIn'}),
            step('var', 'run-command', 'Variables', settings={'command': 'cmd /c "type %KeptIn%\\data.txt && echo office %Office% key %Key%"'}),
            step('prep', 'prepare-capture', 'Prepare for Capture'),
            step('cap', 'capture-image', 'Capture Operating System Image', settings={'name': 'Captured %ComputerName%', 'force': 'true'})]
    seq = api('/task-sequences', {'name': 'Lab sequence', 'bootImageId': boot, 'steps': steps, 'secrets': {'win/adminPassword': 'Lab-only-Passw0rd'}})['id']
    pc = api('/devices/import', {'name': 'BLANK1', 'mac': '52:54:00:12:34:56'})['id']
    limit = next(c['id'] for c in api('/collections') if c['builtIn'] and not c['unknown'])
    col = api('/collections', {'name': 'Rebuild', 'limitingId': limit, 'rules': [{'kind': 'direct', 'deviceId': pc}]})['id']
    api(f'/devices/{pc}/variables', {'items': [{'name': 'Office', 'value': 'Rome', 'hidden': False}, {'name': 'FixedAddress', 'value': '10.77.0.60', 'hidden': False}, {'name': 'Key', 'value': 'must-not-be-seen', 'hidden': True}]}, 'PUT')
    api('/osd-deployments', {'sequenceId': seq, 'collectionId': col, 'required': True, 'confirmDevices': 1})
    until('content on the distribution point', lambda: not api(f'/task-sequences/{seq}')['missing'], 1800 if WINDOWS else 180)
    if MEDIA:
        m = api(f'/images/boot/{boot}/media', {})
        with web.open(BASE + '/api/boot-media/' + m['key'], timeout=300) as r, open(W + '/media.iso', 'wb') as f: shutil.copyfileobj(r, f)
        print('media', os.path.getsize(W + '/media.iso') >> 20, 'MB')
    print(until('PXE ready', lambda: next((d['pxeStatus'] for d in api('/distribution-points') if d['id'] == target and (d['pxeStatus'] or '').startswith('Ready')), None), 120))

def watch(seconds):
    login(); start = time.time(); last = first = None
    while time.time() - start < seconds and os.path.exists(f'/proc/{sys.argv[3]}'):
        runs = api('/osd-runs')
        if runs:
            now = (runs[0]['status'], runs[0]['step'], runs[0]['message'])
            if now != last and (last is None or now[:2] != last[:2]): print(f'{time.time() - start:5.0f}s {now[0]} {runs[0]["step"]}/{runs[0]["steps"]} {now[2]}', flush=True)
            last = now
            if runs[0]['status'] != 'Running':
                if runs[0]['id'] == first: time.sleep(2); continue
                print(api(f'/osd-runs/{runs[0]["id"]}/log')['log'])
                if runs[0]['status'] != 'Succeeded': return 1
                if CAPTURE and not first:
                    image = until('the captured image', lambda: next((i for i in api('/images/os') if i['name'].startswith('Captured') and i['status'] in ('Ready', 'Failed')), None), 120)
                    print('IMAGE', json.dumps(image))
                    file = image['source']
                    subprocess.run(['wimlib-imagex', 'verify', file], check=True, stdout=subprocess.DEVNULL)
                    names = subprocess.run(['wimlib-imagex', 'dir', file, '1'], capture_output=True, text=True, check=True).stdout.lower().split('\n')
                    for want in ('/apps/second.txt', '/kept/data.txt', '/windows/system32/ntoskrnl.exe'): assert want in names, want + ' is missing'
                    bad = [n for n in names if '_opensite' in n or 'opensite agent' in n]
                    assert not bad, bad[:5]
                    assert 'must-not-be-seen' not in api(f'/osd-runs/{runs[0]["id"]}/log')['log'], 'a hidden variable is in the log'
                    print(f'{time.time() - start:5.0f}s the image is good; installing it', flush=True)
                    first = runs[0]['id']
                    api(f'/packages/{image["packageId"]}/targets', {'dpIds': [api('/distribution-points')[0]['id']], 'groupIds': []}, 'PUT')
                    seq = api(f'/task-sequences/{api("/task-sequences")[0]["id"]}')
                    steps = [s for s in seq['steps'] if s['id'] not in ('dl', 'var', 'prep', 'cap', 'apps')]
                    next(s for s in steps[0]['children'] if s['id'] == 'image')['settings']['image'] = str(image['id'])
                    steps[-1]['settings']['command'] = 'cmd /c "type %SystemDrive%\\Kept\\data.txt && dir %SystemDrive%\\Apps\\second.txt"' # only the captured image has these
                    api(f'/task-sequences/{seq["id"]}', {**seq, 'steps': steps, 'secrets': {}}, 'PUT')
                    until('the captured image on the distribution point', lambda: not api(f'/task-sequences/{seq["id"]}')['missing'], 120)
                    api(f'/devices/{runs[0]["deviceId"]}/allow-osd', {}, 'POST')
                    subprocess.run(['socat', '-', f'unix-connect:{os.environ["O_DIR"]}/mon'], input=b'system_reset\n', stdout=subprocess.DEVNULL)
                    continue
                d = until('device online with inventory', lambda: next((x for x in api('/devices') if x.get('lastSeen') and x.get('agentVersion') and (x.get('lastInventory') or not WINDOWS)), None), 1800 if WINDOWS else 120)
                print('DEVICE', json.dumps(d)); print('ALL', len(api('/devices')), 'devices')
                if WINDOWS: print('KEYS', [(k['device'], k['drive'], k['keyId']) for k in api('/recovery-keys')])
                if AGAIN and not first:
                    first = runs[0]['id']
                    own = api('/distribution-points')[0]; api(f'/distribution-points/{own["id"]}', {**own, 'pxe': False}, 'PUT')
                    api('/osd-settings', {'unknownComputers': False, 'password': 'boot password', 'maxRequired': 25, 'runHours': 12, 'commandPrompt': False}, 'PUT') # nobody is there to enter it
                    api('/client-settings', {'checkInMinutes': 5, 'inventoryHours': 24, 'restartMinutes': 5}, 'PUT')
                    limit = next(c['id'] for c in api('/collections') if c['builtIn'] and not c['unknown'])
                    col = api('/collections', {'name': 'Once more', 'limitingId': limit, 'rules': [{'kind': 'direct', 'deviceId': d['id']}]})['id']
                    api('/osd-deployments', {'sequenceId': api('/task-sequences')[0]['id'], 'collectionId': col, 'required': True, 'confirmDevices': 1, 'start': 'windows', 'anyTime': True})
                    print(f'{time.time() - start:5.0f}s deployed again, from Windows', flush=True); continue
                print(f'PASS after {time.time() - start:.0f}s', flush=True); time.sleep(int(os.environ.get('HOLD', 0))); return 0
        time.sleep(2)
    print('TIMEOUT, or the virtual machine ended', last); return 1

def resume(seconds):
    login(); start = time.time(); before = (api('/devices') or [{'lastSeen': None}])[0]; last = None
    while time.time() - start < seconds and os.path.exists(f'/proc/{sys.argv[3]}'):
        d = api('/devices')[0]; now = (d['status'], d['lastSeen'], d['lastInventory'])
        if now != last: print(f'{time.time() - start:5.0f}s {now}', flush=True); last = now
        if d['lastSeen'] != before['lastSeen'] and d['lastInventory']: print('DEVICE', json.dumps(d)); print(f'PASS after {time.time() - start:.0f}s', flush=True); time.sleep(int(os.environ.get('HOLD', 0))); return 0
        time.sleep(3)
    print('TIMEOUT, or the virtual machine ended', last); return 1

if sys.argv[1] == 'resume': sys.exit(resume(int(sys.argv[2])))
sys.exit(prepare(sys.argv[2] if len(sys.argv) > 2 else '') if sys.argv[1] == 'prepare' else watch(int(sys.argv[2])))
