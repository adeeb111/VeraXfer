import sys,os
src=open(os.path.dirname(os.path.abspath(__file__))+'/real.py').read()
exec(src[:src.rindex('main()')])
setup(); web()
def go(label, cmd, j):
    r=Run(cmd,j); r.end(200); ph={}
    seen=[]; 
    print(label, f'{r.took:.1f} s', r.r and r.r['code'], [ (l["phase"],l["bytes"]//MB,l.get("bytesPerSecond",0)//MB) for l in r.lines if l.get('phase')][-12:], flush=True)
p=big('a.bin',100)
t=time.time(); sha(p); print('python sha', time.time()-t); print(sh('openssl speed -seconds 1 -bytes 65536 sha256 2>&1 | tail -1; nproc; uptime'))
for n in ('sftp-only','webdav','smb'):
    for lim in (None,1000,200):
        D[n].clear(); go(f'{n} limit {lim}','send',{'path':p,'to':D[n].place,**({'limitMbps':lim} if lim else {})})
with cut(8443): pass
D['webdav'].clear(); go('webdav after a cut','send',{'path':p,'to':D['webdav'].place})
print(sh('top -b -n1 | head -15'))
for lim in (None,200):
    to,j=fetch('f%s'%lim); 
    if lim: j['limitMbps']=lim
    go(f'fetch {lim}','fetch',j)
D['webdav'].clear()
r=Run('send',{'path':p,'to':D['webdav'].place,'limitMbps':200}); r.sending(0.1)
print(sh(f'timeout 4 strace -f -c -p {r.p.pid} 2>&1 | head -25; top -H -b -n1 -p {r.p.pid} | head -20',ok=False)); r.end(200)
