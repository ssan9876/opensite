import http.server, sys, os, time
class H(http.server.SimpleHTTPRequestHandler):
    def do_POST(s):
        b = s.rfile.read(int(s.headers.get('Content-Length', 0))).decode('utf8', 'replace')
        print(time.strftime('%H:%M:%S'), 'ENGINE', b, flush=True); s.send_response(204); s.end_headers()
    def log_message(s, f, *a): print(time.strftime('%H:%M:%S'), 'HTTP', f % a, flush=True)
os.chdir(sys.argv[1])
http.server.ThreadingHTTPServer(('10.77.0.1', 8080), H).serve_forever()
