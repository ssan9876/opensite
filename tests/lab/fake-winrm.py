"""Stand-in for Windows Remote Management, for testing the remote installer without a second Windows machine.

Speaks real NTLM (pyspnego, not our code), refuses unencrypted messages like Windows does, and runs the PowerShell it receives
as the current user of this PC. Runs inside WSL. NTLM_USER_FILE holds DOMAIN:user:password.
usage: fake-winrm.py <port> [as-admin]     as-admin: pretends that the admin check passes and enrols instead of installing
"""
import base64, re, struct, subprocess, sys, uuid
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import spnego

RSP = 'http://schemas.microsoft.com/wbem/wsman/1/windows/shell'
AS_ADMIN = 'as-admin' in sys.argv
POWERSHELL = '/mnt/c/Windows/System32/WindowsPowerShell/v1.0/powershell.exe'
jobs = {}


class Handler(BaseHTTPRequestHandler):
    protocol_version = 'HTTP/1.1'
    context = None

    def log_message(self, *a): pass

    def answer(self, code, body=b'', kind=None, auth=None):
        self.send_response(code)
        if auth: self.send_header('WWW-Authenticate', auth)
        if kind: self.send_header('Content-Type', kind)
        self.send_header('Content-Length', str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_POST(self):
        data = self.rfile.read(int(self.headers.get('Content-Length', 0)))
        token = self.headers.get('Authorization', '')
        if token.startswith('Negotiate '):
            raw = base64.b64decode(token[10:])
            if self.context is None or self.context.complete: self.context = spnego.server(protocol='negotiate')
            try: out = self.context.step(raw)
            except Exception as e:
                print('sign-in refused:', type(e).__name__, flush=True); self.context = None
                return self.answer(401, auth='Negotiate')
            if not self.context.complete: return self.answer(401, auth='Negotiate ' + base64.b64encode(out).decode())
            print('signed in:', self.context.client_principal, flush=True)
            if not data: return self.answer(200, auth='Negotiate ' + base64.b64encode(out).decode() if out else None)
        if self.context is None or not self.context.complete: return self.answer(401, auth='Negotiate')
        if not self.headers.get('Content-Type', '').startswith('multipart/encrypted'): return self.answer(500, b'unencrypted')
        head, rest = data.split(b'application/octet-stream\r\n', 1)
        length = int(re.search(rb'Length=(\d+)', head)[1])
        n = struct.unpack('<i', rest[:4])[0]
        xml = self.context.unwrap_winrm(rest[4:4 + n], rest[4 + n:rest.rindex(b'--Encrypted Boundary--')])
        assert len(xml) == length
        code, reply = self.soap(xml.decode())
        w = self.context.wrap_winrm(reply.encode())
        body = (b'--Encrypted Boundary\r\n\tContent-Type: application/HTTP-SPNEGO-session-encrypted\r\n\tOriginalContent: type=application/soap+xml;charset=UTF-8;Length=%d\r\n'
                b'--Encrypted Boundary\r\n\tContent-Type: application/octet-stream\r\n' % (len(reply.encode()) + w.padding_length)) + struct.pack('<i', len(w.header)) + w.header + w.data + b'--Encrypted Boundary--\r\n'
        self.answer(code, body, 'multipart/encrypted;protocol="application/HTTP-SPNEGO-session-encrypted";boundary="Encrypted Boundary"')

    def soap(self, xml):
        action = re.search(r'Action[^>]*>([^<]+)<', xml)[1].split('/')[-1]
        body, code = '', 200
        if action == 'Create':
            assert 'cmd</' in xml and 'stdout stderr' in xml
            shell = str(uuid.uuid4()).upper()
            body = (f'<x:ResourceCreated xmlns:x="http://schemas.xmlsoap.org/ws/2004/09/transfer"><a:ReferenceParameters><w:SelectorSet xmlns:w="http://schemas.dmtf.org/wbem/wsman/1/wsman.xsd"><w:Selector Name="ShellId">{shell}</w:Selector></w:SelectorSet></a:ReferenceParameters></x:ResourceCreated>'
                    f'<rsp:Shell><rsp:ShellId>{shell}</rsp:ShellId></rsp:Shell>')
        elif action == 'Command':
            assert re.search(r'Name="ShellId"', xml)
            encoded = re.search(r'-[Ee]ncoded[Cc]ommand ([A-Za-z0-9+/=]+)', xml)[1]
            script = base64.b64decode(encoded).decode('utf-16-le')
            if AS_ADMIN: script = script.replace("-not $p.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)", '$false').replace('& $f install --server', '& $f enroll --server')
            job = str(uuid.uuid4()).upper()
            jobs[job] = subprocess.Popen([POWERSHELL, '-NoProfile', '-NonInteractive', '-OutputFormat', 'Text', '-EncodedCommand', base64.b64encode(script.encode('utf-16-le')).decode()], stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
            body = f'<rsp:CommandResponse><rsp:CommandId>{job}</rsp:CommandId></rsp:CommandResponse>'
        elif action == 'Receive':
            job = re.search(r'CommandId="([^"]+)"', xml)[1]
            try: out, _ = jobs[job].communicate(timeout=2)
            except subprocess.TimeoutExpired:
                # Windows answers like this when there is no output yet
                return 500, ('<s:Envelope xmlns:s="http://www.w3.org/2003/05/soap-envelope"><s:Header/><s:Body><s:Fault><s:Code><s:Value>s:Receiver</s:Value><s:Subcode><s:Value>w:TimedOut</s:Value></s:Subcode></s:Code><s:Reason><s:Text xml:lang="">The WS-Management service cannot complete the operation within the time specified in OperationTimeout.</s:Text></s:Reason>'
                             '<s:Detail><f:WSManFault xmlns:f="http://schemas.microsoft.com/wbem/wsman/1/wsmanfault" Code="2150858793" Machine="x"><f:Message>timed out</f:Message></f:WSManFault></s:Detail></s:Fault></s:Body></s:Envelope>')
            half = len(out) // 2
            body = '<rsp:ReceiveResponse>' + ''.join(f'<rsp:Stream Name="stdout" CommandId="{job}">{base64.b64encode(p).decode()}</rsp:Stream>' for p in (out[:half], out[half:])) + \
                f'<rsp:Stream Name="stderr" CommandId="{job}" End="true"/><rsp:CommandState CommandId="{job}" State="{RSP}/CommandState/Done"><rsp:ExitCode>{jobs[job].returncode}</rsp:ExitCode></rsp:CommandState></rsp:ReceiveResponse>'
        print(action, flush=True)
        return code, f'<s:Envelope xmlns:s="http://www.w3.org/2003/05/soap-envelope" xmlns:a="http://schemas.xmlsoap.org/ws/2004/08/addressing" xmlns:rsp="{RSP}"><s:Header><a:RelatesTo>{re.search(r'MessageID[^>]*>([^<]+)<', xml)[1]}</a:RelatesTo></s:Header><s:Body>{body}</s:Body></s:Envelope>'


ThreadingHTTPServer(('0.0.0.0', int(sys.argv[1])), Handler).serve_forever()
