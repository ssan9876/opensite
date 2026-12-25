"""Identify user-mode processes running in the VM by reading TEB/PEB through the QEMU monitor."""
import socket, re, sys, time, collections
def cmd(c):
    s = socket.socket(socket.AF_UNIX); s.settimeout(3); s.connect(sys.argv[1]); b = b''
    def until():
        d = b''
        while not d.rstrip().endswith(b'(qemu)'):
            x = s.recv(65536)
            if not x: break
            d += x
        return d
    until(); out = []
    for l in c: s.sendall(l.encode() + b'\n'); out.append(until().decode('latin1'))
    s.close(); return out
def q(a, n=1):
    r = cmd2(f'x/{n}gx 0x{a:x}'); return [int(v, 16) for l in r.splitlines() if re.match(r'^[0-9a-f]{8,}:', l) for v in re.findall(r'0x([0-9a-f]{16})', l)]
def ustr(a):
    ln, buf = q(a, 2); ln &= 0xffff; w = q(buf, (min(ln, 300) + 7) // 8)
    return b''.join(x.to_bytes(8, 'little') for x in w)[:ln].decode('utf-16le', 'replace')
seen = collections.Counter()
for t in range(int(sys.argv[2])):
    for cpu in range(int(sys.argv[3]) if len(sys.argv) > 3 else 4):
        try:
            sk = socket.socket(socket.AF_UNIX); sk.settimeout(3); sk.connect(sys.argv[1])
            def cmd2(c):
                if c: sk.sendall(c.encode() + b'\n')
                d = b''
                while not d.rstrip().endswith(b'(qemu)'): d += sk.recv(65536)
                return d.decode('latin1')
            cmd2(''); cmd2('stop'); cmd2(f'cpu {cpu}'); r = cmd2('info registers')
            m = re.search(r'RIP=([0-9a-f]+).*?CPL=(\d).*?HLT=(\d)', r, re.S); seen[('cpl'+m[2]+' hlt'+m[3]) if m else 'noparse '+repr(r[:60])] += 1
            cr3 = re.search(r'CR3=([0-9a-f]+)', r); cr2 = re.search(r'CR2=([0-9a-f]+)', r)
            if m and m[3] == '0': seen[f'cpu{cpu} cr3={cr3[1]} cr2={cr2[1]} rip={m[1]}'] += 1
            if m and m[2] == '0' and m[3] == '0':
                kpcr = int(re.search(r'GS =\w+ ([0-9a-f]+)', r)[1], 16); th = q(kpcr + 0x188)[0]; pr = q(th + 0x220)[0]
                raw = b''.join(x.to_bytes(8, 'little') for x in q(pr, 0x100))
                nm = [x.decode() for x in re.findall(rb'[A-Za-z][\w.-]{3,14}(?=\0)', raw)]
                seen['PROCESS ' + ','.join(nm[:3])] += 1
            if 'CPL=3' in r:
                rip = int(re.search(r'RIP=([0-9a-f]+)', r)[1], 16); rsp = int(re.search(r'RSP=([0-9a-f]+)', r)[1], 16)
                teb = int(re.search(r'GS =\w+ ([0-9a-f]+)', r)[1], 16); peb = q(teb + 0x60)[0]; pp = q(peb + 0x20)[0]
                name = ustr(pp + 0x70); mods = []; head = q(peb + 0x18)[0] + 0x20; e = q(head)[0]
                while e != head and len(mods) < 80:
                    mods.append((q(e + 0x20)[0], q(e + 0x30)[0] & 0xffffffff, ustr(e + 0x48))); e = q(e)[0]
                def sym(a): return next((f'{n}+{a-b:x}' for b, s, n in mods if b <= a < b + s), None)
                seen[name] += 1
                if seen[name] <= 3:
                    print(f'cpu{cpu} [{name}] rip={sym(rip) or hex(rip)} lasterr={q(teb+0x68)[0]&0xffffffff}')
                    print('  stack:', ' '.join(x for x in (sym(v) for v in q(rsp, 160)) if x)[:900])
                    print('  code:', ' ; '.join(l.split(':',1)[-1].strip() for l in cmd2(f'x/6i 0x{rip:x}').splitlines() if re.match(r'^0x', l)))
            cmd2('cont'); sk.close()
        except Exception as ex:
            try: cmd2('cont'); sk.close()
            except Exception: pass
            seen['err ' + repr(ex)[:80]] += 1
    time.sleep(0.4)
for k, v in seen.most_common(14): print(v, k)
