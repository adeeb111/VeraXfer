import http.server, os, re, sys, time  # test-only range server with ETag and If-Range
ROOT=sys.argv[1] if len(sys.argv)>1 else '.'
PORT=int(sys.argv[2]) if len(sys.argv)>2 else 8765
DELAY=float(sys.argv[3]) if len(sys.argv)>3 else 0.004
class H(http.server.BaseHTTPRequestHandler):
    protocol_version='HTTP/1.1'
    def log_message(self,*a): pass
    def do_GET(self):
        root=os.path.realpath(ROOT)  # requests stay inside the served folder
        p=os.path.realpath(os.path.join(root,self.path.lstrip('/').split('?')[0]))
        if not p.startswith(root+os.sep) or not os.path.isfile(p): self.send_response(404); self.send_header('Content-Length','0'); self.end_headers(); return
        size=os.path.getsize(p); etag='"v1-%d"'%size
        rng=self.headers.get('Range'); ifr=self.headers.get('If-Range')
        if rng and (ifr is None or ifr==etag):
            m=re.match(r'bytes=(\d+)-(\d*)$',rng)
            if not m: self.send_response(416); self.send_header('Content-Length','0'); self.end_headers(); return
            a=int(m.group(1)); b=int(m.group(2)) if m.group(2) else size-1
            self.send_response(206); self.send_header('Content-Range','bytes %d-%d/%d'%(a,b,size)); n=b-a+1
        else:
            a=0; n=size; self.send_response(200)
        self.send_header('ETag',etag); self.send_header('Accept-Ranges','bytes'); self.send_header('Content-Length',str(n)); self.end_headers()
        with open(p,'rb') as f:
            f.seek(a); left=n
            while left>0:
                chunk=f.read(min(65536,left))
                if not chunk: break
                try: self.wfile.write(chunk)
                except Exception: return
                left-=len(chunk); time.sleep(DELAY)  # throttle per connection so segments matter
http.server.ThreadingHTTPServer(('127.0.0.1',PORT),H).serve_forever()
