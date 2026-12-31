#!/usr/bin/env python3
"""veraxfer-pi against real servers, with the network cut, the program killed, disks filled and bytes damaged.

Only for a machine that is thrown away afterwards: it runs as root, changes sshd, Samba and Apache, and drops packets.
  real.py <the program> [name of a test ...]
S3 needs VX_MINIO, the MinIO server program, and the aws program.
A real GitHub file needs GH_TOKEN and VX_GITHUB, a job's "github" part as JSON.
"""
import hashlib, http.server, json, os, pwd, re, resource, shutil, signal, socket, ssl, subprocess, sys, tempfile, threading, time, traceback

PROG, ONLY = os.path.abspath(sys.argv[1]), sys.argv[2:]
TOP = '/srv/vxtest'; USER = 'vxbuddy'; S3PW = 'st0re-ss-word'; PW = 'Tr1cky"p\\ass-word'; MB = 1 << 20
results, outputs = [], []

def sh(c, ok=True):
    r = subprocess.run(c, shell=True, capture_output=True, text=True, timeout=120)
    if ok and r.returncode: raise RuntimeError(f'{c}: {r.stdout}{r.stderr}')
    return r.stdout.strip()

def sha(p):
    h = hashlib.sha256()
    with open(p, 'rb') as f:
        for b in iter(lambda: f.read(MB), b''): h.update(b)
    return h.hexdigest()

class Run:
    """One job: started, watched, and what it said."""
    def __init__(s, command, job, env=None, arg=None):
        s.lines, s.t0, s.done = [], time.time(), None
        e = {'HOME': HOME, 'PATH': '/usr/bin:/bin', 'VERAXFER_PI_STATE': f'{HOME}/state', 'SSL_CERT_FILE': '/etc/ssl/certs/ca-certificates.crt', **(env or {})}
        u = pwd.getpwnam(USER)
        s.p = subprocess.Popen([PROG, command] + ([arg] if arg else []), stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, env=e, user=u.pw_uid, group=u.pw_gid, extra_groups=[], cwd=HOME)
        s.cmdline = open(f'/proc/{s.p.pid}/cmdline').read()
        s.p.stdin.write(json.dumps(job).encode() if job is not None else b''); s.p.stdin.close()
        s.reader = threading.Thread(target=s.read, daemon=True); s.reader.start()
    def read(s):
        for l in s.p.stdout:
            l = l.decode(errors='replace').rstrip('\n'); outputs.append(l)
            try: s.lines.append(json.loads(l))
            except ValueError: s.lines.append({'event': 'NOT JSON', 'text': l})
    def until(s, test, seconds=60):
        end = time.time() + seconds
        while time.time() < end:
            for l in list(s.lines):
                if test(l): return l
            if s.p.poll() is not None: break
            time.sleep(0.02)
        raise AssertionError(f'never came: {s.lines[-3:]}')
    def sending(s, share=0.3, phase='sending'): return s.until(lambda l: l.get('phase') == phase and l.get('total') and l['bytes'] >= l['total'] * share)
    def end(s, seconds=150):
        try: _, status, use = wait4(s.p, seconds)
        except TimeoutError: s.p.kill(); raise AssertionError(f'did not end in {seconds} s: {s.lines[-3:]}')
        s.reader.join(5); s.took = time.time() - s.t0; s.peak = use.ru_maxrss // 1024; s.exit = status
        r = [l for l in s.lines if l.get('event') == 'result']
        assert not [l for l in s.lines if l['event'] == 'NOT JSON'], [l for l in s.lines if l['event'] == 'NOT JSON'][:3]
        s.r = r[0] if len(r) == 1 else None
        return s

def wait4(p, seconds):
    end = time.time() + seconds
    while time.time() < end:
        pid, st, use = os.wait4(p.pid, os.WNOHANG)
        if pid: p.returncode = os.waitstatus_to_exitcode(st); return pid, p.returncode, use
        time.sleep(0.02)
    raise TimeoutError

EXIT = {'ok': 0, 'failed': 1, 'bad-job': 2, 'unchecked': 10, 'cancelled': 11, 'offline': 20, 'connection-lost': 21, 'sign-in': 22, 'server-key-changed': 23, 'certificate': 24, 'no-permission': 25,
        'no-space-there': 26, 'no-space-here': 27, 'damaged': 30, 'mismatch': 31, 'not-found': 32, 'no-folder': 33, 'exists': 34, 'changed': 35, 'busy': 36, 'secret-file': 37, 'server-error': 38}

def want(r, code):
    if not hasattr(r, 'r'): r.end()
    assert r.r, f'no single result line (exit {r.exit}): {r.lines[-4:]}'
    assert r.r['code'] == code, f"wanted {code}, got {r.r['code']}: {r.r['say']}"
    assert r.exit == EXIT[code], f'exit {r.exit} for {code}'
    assert r.r['ok'] == (code == 'ok') and (r.r['state'] == 'done') == (code == 'ok'), r.r
    return r

def job(command, j, code, **k): return want(Run(command, j, **k), code)

class cut:
    """The network to one port gone without a word, as when a cable is pulled."""
    def __init__(s, port): s.port = port
    def rules(s, how):
        for d in ('dport', 'sport'): sh(f'iptables -{how} INPUT -p tcp --{d} {s.port} -j DROP')
    def __enter__(s): s.rules('I'); return s
    def __exit__(s, *a): s.rules('D')

def big(name, mb, seed=0):
    p = f'{HOME}/{name}'
    with open(p, 'wb') as f:
        block = hashlib.shake_256(f'{name}{seed}'.encode()).digest(MB)
        for i in range(mb): f.write(i.to_bytes(8, 'big') + block[8:])
    shutil.chown(p, USER, USER); return p

# ---- the places -------------------------------------------------------------------

class Dest:
    resumes = True
    def __init__(s, kind, folder, port, place, slow=40): s.kind, s.dir, s.port, s.place, s.slow = kind, folder, port, place, slow
    def files(s): return sorted(f for f in os.listdir(s.dir) if not f.startswith('.davfs.tmp'))
    def of(s, name): return f'{s.dir}/{name}'
    def clear(s):
        for f in s.files():
            p = s.of(f); shutil.rmtree(p) if os.path.isdir(p) else os.unlink(p)
    def staged(s): return [f for f in s.files() if f.startswith('.vx-')]
    def wrong(s): return {**{k: v for k, v in s.place.items() if k not in ('passwordFile', 'keyFile')}, 'password': 'wrong-pass-1'}

def private(name, text):
    p = f'{HOME}/{name}'
    with open(p, 'w') as f: f.write(text)
    shutil.chown(p, USER, USER); os.chmod(p, 0o600); return p

def setup():
    global HOME, D, CA
    global PROG
    HOME = f'{TOP}/home'
    shutil.rmtree(TOP, ignore_errors=True); os.makedirs(HOME); os.chmod(TOP, 0o755)
    shutil.copytree(os.path.dirname(PROG), f'{TOP}/program'); PROG = f'{TOP}/program/{os.path.basename(PROG)}'; sh(f'chmod -R a+rX {TOP}/program')
    for u in (USER, 'vxsftp', 'vxonly', 'vxblind'):
        if sh(f'id -u {u}', ok=False) == '': sh(f'useradd -M -s /bin/bash -d {TOP}/h-{u} {u}')
    shutil.chown(HOME, USER, USER)
    for u in ('vxsftp', 'vxonly', 'vxblind'): subprocess.run(['chpasswd'], input=f'{u}:{PW}'.encode(), check=True)
    pw = private('pw', PW + '\n'); D = {}
    # SFTP: a full account with a key, and accounts that may only do SFTP, one of which can't read what it wrote
    for u in ('vxsftp', 'vxonly', 'vxblind'):
        os.makedirs(f'{TOP}/h-{u}/in'); shutil.chown(f'{TOP}/h-{u}/in', u, u); os.chmod(f'{TOP}/h-{u}', 0o755)
    key = f'{HOME}/key'
    sh(f"ssh-keygen -q -t ed25519 -N '' -f {key}"); shutil.chown(key, USER, USER)
    os.makedirs(f'{TOP}/h-vxsftp/.ssh'); shutil.copy(key + '.pub', f'{TOP}/h-vxsftp/.ssh/authorized_keys'); sh(f'chown -R vxsftp {TOP}/h-vxsftp/.ssh; chmod 700 {TOP}/h-vxsftp/.ssh; chmod 600 {TOP}/h-vxsftp/.ssh/*')
    os.makedirs('/run/sshd', exist_ok=True)
    sh(f"ssh-keygen -q -t ed25519 -N '' -f {TOP}/host1; ssh-keygen -q -t ed25519 -N '' -f {TOP}/host2")
    for n in (1, 2):
        with open(f'{TOP}/sshd{n}', 'w') as f: f.write(f'''Port 2222
HostKey {TOP}/host{n}
PidFile {TOP}/sshd.pid
UsePAM no
StrictModes no
Subsystem sftp internal-sftp
Match User vxonly
  ForceCommand internal-sftp
Match User vxblind
  ForceCommand internal-sftp -u 0777
''')
    sshd(1)
    D['sftp-key'] = Dest('sftp', f'{TOP}/h-vxsftp/in', 2222, dict(type='sftp', name='the server', host='127.0.0.1', port=2222, user='vxsftp', folder=f'{TOP}/h-vxsftp/in', keyFile=key))
    D['sftp-only'] = Dest('sftp', f'{TOP}/h-vxonly/in', 2222, dict(type='sftp', name='the NAS', host='127.0.0.1', port=2222, user='vxonly', folder=f'{TOP}/h-vxonly/in', passwordFile=pw))
    # Samba
    os.makedirs(f'{TOP}/smb/in'); sh(f'chown -R vxsftp {TOP}/smb')
    with open('/etc/samba/smb.conf', 'w') as f: f.write(f'''[global]
server role = standalone server
smb ports = 445
server min protocol = SMB2_10
log level = 0
[backup]
path = {TOP}/smb
read only = no
valid users = vxsftp
''')
    subprocess.run(['smbpasswd', '-s', '-a', 'vxsftp'], input=f'{PW}\n{PW}\n'.encode(), check=True, capture_output=True)
    sh('pkill -x smbd; sleep 0.5; smbd -D')
    D['smb'] = Dest('smb', f'{TOP}/smb/in', 445, dict(type='smb', name='the PC', host='127.0.0.1', share='backup', folder='in', user='vxsftp', passwordFile=pw))
    # https, with an authority of its own
    c = f'{TOP}/ca'; os.makedirs(c)
    sh(f"openssl req -x509 -newkey rsa:2048 -nodes -keyout {c}/ca.key -out {c}/ca.crt -days 2 -subj '/CN=vx test' -addext basicConstraints=critical,CA:TRUE 2>/dev/null")
    sh(f"openssl req -newkey rsa:2048 -nodes -keyout {c}/s.key -out {c}/s.csr -subj '/CN=localhost' 2>/dev/null; printf 'subjectAltName=DNS:localhost,IP:127.0.0.1' > {c}/x; openssl x509 -req -in {c}/s.csr -CA {c}/ca.crt -CAkey {c}/ca.key -CAcreateserial -days 2 -extfile {c}/x -out {c}/s.crt 2>/dev/null")
    shutil.copy(f'{c}/ca.crt', '/usr/local/share/ca-certificates/vxtest.crt'); sh('update-ca-certificates 2>/dev/null')
    # WebDAV
    os.makedirs(f'{TOP}/dav/in'); os.makedirs(f'{TOP}/davlock'); sh(f'chown -R www-data {TOP}/dav {TOP}/davlock')
    subprocess.run(['htpasswd', '-icB', f'{TOP}/davpw', 'dav'], input=PW.encode(), check=True, capture_output=True)
    with open(f'{TOP}/apache.conf', 'w') as f: f.write(f'''ServerName localhost
Listen 127.0.0.1:8443
DavLockDB {TOP}/davlock/db
<VirtualHost 127.0.0.1:8443>
  SSLEngine on
  LimitRequestBody 0
  SSLCertificateFile {c}/s.crt
  SSLCertificateKeyFile {c}/s.key
  Alias /dav {TOP}/dav
  <Directory {TOP}/dav>
    Dav On
    AuthType Basic
    AuthName x
    AuthUserFile {TOP}/davpw
    Require valid-user
  </Directory>
</VirtualHost>
''')
    shutil.copy(f'{TOP}/apache.conf', '/etc/apache2/conf-enabled/vxtest.conf')
    open('/etc/apache2/ports.conf', 'w').close()
    sh('a2enmod -q ssl dav dav_fs auth_basic; a2dissite -q 000-default; apachectl stop 2>/dev/null; sleep 1; apachectl start')
    d = D['webdav'] = Dest('webdav', f'{TOP}/dav/in', 8443, dict(type='webdav', name='the cloud', host='localhost', port=8443, folder='dav/in', user='dav', passwordFile=pw)); d.resumes = False
    if os.environ.get('VX_MINIO'):
        os.makedirs(f'{TOP}/s3'); os.makedirs(f'{TOP}/s3certs'); shutil.copy(f'{c}/s.crt', f'{TOP}/s3certs/public.crt'); shutil.copy(f'{c}/s.key', f'{TOP}/s3certs/private.key')
        subprocess.Popen([os.environ['VX_MINIO'], 'server', f'{TOP}/s3', '--address', '127.0.0.1:9000', '--certs-dir', f'{TOP}/s3certs'], env={**os.environ, 'MINIO_ROOT_USER': 'vxstore', 'MINIO_ROOT_PASSWORD': S3PW}, stdout=open(f'{TOP}/minio.log', 'w'), stderr=subprocess.STDOUT)
        d = S3(9000, dict(type='s3', name='the store', host='127.0.0.1', port=9000, bucket='backup', folder='in', user='vxstore', passwordFile=private('s3pw', S3PW)))
        for _ in range(30):
            try: d.aws('s3 mb s3://backup'); break
            except RuntimeError as e: last = e; time.sleep(1)
        else: raise last
        D['s3'] = d

class S3(Dest):
    """Looked at with the aws program, not with our own code."""
    def __init__(s, port, place): super().__init__('s3', None, port, place, 80)
    def aws(s, c): 
        p = s.place
        return sh(f"AWS_ACCESS_KEY_ID='{p['user']}' AWS_SECRET_ACCESS_KEY='{S3PW}' AWS_DEFAULT_REGION=us-east-1 AWS_CA_BUNDLE=/etc/ssl/certs/ca-certificates.crt aws --endpoint-url https://{p['host']}:{p['port']} {c}")
    def files(s): return sorted(k[3:] for k in json.loads(s.aws(f"s3api list-objects-v2 --bucket {s.place['bucket']} --prefix in/ --query 'Contents[].Key' --output json") or 'null') or [])
    def of(s, name):
        t = tempfile.mktemp(dir=TOP); s.aws(f"s3 cp --quiet 's3://{s.place['bucket']}/in/{name}' {t}"); return t
    def put(s, name, path): s.aws(f"s3 cp --quiet {path} 's3://{s.place['bucket']}/in/{name}'")
    def clear(s): s.aws(f"s3 rm --quiet --recursive s3://{s.place['bucket']}/in/")

def sshd(n):
    subprocess.run(['pkill', '-f', f'sshd -f {TOP}/']); time.sleep(0.4); sh(f'/usr/sbin/sshd -f {TOP}/sshd{n}'); time.sleep(0.4)

# ---- the tests -------------------------------------------------------------------

tests = []
def test(f): tests.append((f.__name__, f, None)); return f
def everywhere(f): tests.append((f.__name__, f, 'each')); return f

@everywhere
def test_command(d):
    r = job('test', {'to': d.place}, 'ok')
    assert [l['step'] for l in r.lines if l['event'] == 'step'] == ['reach', 'sign-in', 'write', 'check', 'delete']
    assert d.files() == [], d.files()
    return f"free: {r.r.get('freeBytes', 'not told')}"

@everywhere
def small_file_twice(d):
    p = big('Émile & co 1.bin', 3)
    r = job('send', {'path': p, 'to': d.place}, 'ok')
    assert d.files() == ['Émile & co 1.bin'], d.files()
    assert sha(d.of('Émile & co 1.bin')) == sha(p) == r.r['sha256']
    r = job('send', {'path': p, 'to': d.place}, 'ok'); assert r.r.get('wasThere') == 1
    job('check', {'at': d.place, 'name': 'Émile & co 1.bin', 'sha256': sha(p)}, 'ok')
    job('check', {'at': d.place, 'name': 'Émile & co 1.bin', 'sha256': '0' * 64}, 'mismatch')
    job('check', {'at': d.place, 'name': 'not here', 'sha256': '0' * 64}, 'not-found')

@everywhere
def a_new_version_takes_the_old_ones_place(d):
    p = big('v.bin', 9); job('send', {'path': p, 'to': d.place}, 'ok')
    p = big('v.bin', 9, 2); job('send', {'path': p, 'to': d.place}, 'ok')
    assert d.files() == ['v.bin'] and sha(d.of('v.bin')) == sha(p)

@everywhere
def a_folder(d):
    top = f'{HOME}/photos'; shutil.rmtree(top, ignore_errors=True); os.makedirs(f'{top}/a/b'); 
    for n in ('one.txt', 'a/two.txt', 'a/b/three.txt', 'a/empty'): open(f'{top}/{n}', 'w').write('' if n.endswith('empty') else n * 100)
    os.symlink('/etc/passwd', f'{top}/link'); os.mkfifo(f'{top}/pipe'); sh(f'chown -hR {USER} {top}')
    r = job('send', {'path': top, 'to': d.place}, 'ok'); assert (r.r['sent'], r.r['skipped']) == (4, 2), r.r
    if d.kind != 's3': assert sha(d.of('photos/a/b/three.txt')) == sha(f'{top}/a/b/three.txt') and not os.path.lexists(d.of('photos/link'))
    open(f'{top}/one.txt', 'w').write('changed')
    r = job('send', {'path': top, 'to': d.place}, 'ok'); assert (r.r['sent'], r.r['wasThere']) == (1, 3), r.r

@everywhere
def wrong_password(d):
    p = big('s.bin', 1); before = d.files()
    r = job('send', {'path': p, 'to': d.wrong()}, 'sign-in'); assert d.files() == before; return r.r['say']

@everywhere
def other_side_off(d):
    with cut(d.port): r = job('send', {'path': big('s.bin', 1), 'to': d.place}, 'offline')
    return f'{r.took:.0f} s'

@everywhere
def network_cut_in_the_middle(d):
    p = big('cut.bin', 100); j = {'path': p, 'to': d.place, 'limitMbps': 200}
    r = Run('send', j); at = r.sending(0.4)['bytes']
    with cut(d.port): t = time.time(); r.end(); took = time.time() - t
    want(r, 'connection-lost'); assert 'cut.bin' not in d.files(), 'a half file has the real name'
    r = job('send', j, 'ok'); assert d.files() == ['cut.bin'] and sha(d.of('cut.bin')) == sha(p)
    on = [l['bytes'] for l in r.lines if l['event'] == 'resumed']
    assert bool(on) == d.resumes and (not on or on[0] >= at * 0.5), (on, at)
    return f'noticed after {took:.0f} s; ' + (f'went on at {on[0] // MB} of 100 MB' if on else 'WebDAV: the file starts again')

@everywhere
def killed_in_the_middle(d):
    p = big('kill.bin', 100); j = {'path': p, 'to': d.place, 'limitMbps': 80 if d.kind != 's3' else 200}
    r = Run('send', j); r.sending(0.7); r.p.kill(); r.end(); assert r.r is None and r.exit == -9
    assert 'kill.bin' not in d.files()
    r = job('send', {**j, 'limitMbps': 1000}, 'ok'); assert d.files() == ['kill.bin'] and sha(d.of('kill.bin')) == sha(p)
    on = [l['bytes'] for l in r.lines if l['event'] == 'resumed']; assert bool(on) == d.resumes, on
    return f'went on at {on[0] // MB} of 100 MB' if on else 'the file starts again'

@everywhere
def one_byte_damaged_there(d):
    if d.kind == 's3': return 'NOT TESTED: a store keeps its files in its own format'
    p = big('damage.bin', 100); r = Run('send', {'path': p, 'to': d.place, 'limitMbps': 200}); r.sending(0.6)
    # Apache keeps an upload aside until it is whole, so there the byte goes while the check is reading it back
    if d.kind == 'webdav': r.until(lambda l: l.get('phase') == 'checking'); at = 99 * MB
    else: at = 5 * MB + 77
    f = d.of(d.staged()[0])
    with open(f, 'r+b') as h: h.seek(at); b = h.read(1)[0]; h.seek(at); h.write(bytes([b ^ 1]))
    want(r, 'damaged'); assert d.files() == [], d.files()
    job('send', {'path': p, 'to': d.place}, 'ok'); assert sha(d.of('damage.bin')) == sha(p)
    with open(d.of('damage.bin'), 'r+b') as h: h.seek(at); h.write(bytes([b ^ 1]))
    job('check', {'at': d.place, 'name': 'damage.bin', 'sha256': sha(p)}, 'mismatch')

@everywhere
def cancelled(d):
    p = big('stop.bin', 100); j = {'path': p, 'to': d.place, 'limitMbps': 200}
    r = Run('send', j); r.sending(0.4); t = time.time(); r.p.send_signal(signal.SIGTERM); want(r, 'cancelled'); took = time.time() - t
    assert took < 8, took; assert r.r; job('send', j, 'ok'); assert sha(d.of('stop.bin')) == sha(p) and d.files() == ['stop.bin']; return f'ended after {took:.1f} s'

@everywhere
def disk_full_there(d):
    if d.kind == 's3': return 'NOT TESTED'
    owner = os.stat(d.dir); sh(f'mount -t tmpfs -o size=60m tmpfs {d.dir}')
    try:
        os.chown(d.dir, owner.st_uid, owner.st_gid)
        p = big('full.bin', 80); r = job('send', {'path': p, 'to': d.place}, 'no-space-there'); first = r.r['say']; assert d.files() == [], d.files()
        # and filled by somebody else while the file is on its way
        p = big('full2.bin', 40); r = Run('send', {'path': p, 'to': d.place, 'limitMbps': 80}); r.sending(0.2)
        sh(f'dd if=/dev/zero of={d.dir}/other bs=1M 2>/dev/null', ok=False); want(r, 'no-space-there'); assert d.files() == ['other'], d.files()
        os.unlink(f'{d.dir}/other'); job('send', {'path': p, 'to': d.place}, 'ok'); assert sha(d.of('full2.bin')) == sha(p)
    finally: sh(f'umount -l {d.dir}')
    assert not d.staged(); return first

@everywhere
def old_copies(d):
    def copy(day, text):
        p = private(f'buddy-{day}.json', text); t = time.mktime(time.strptime(f'{day} 12:00', '%Y-%m-%d %H:%M')); os.utime(p, (t, t)); return {'path': p, 'to': d.place, 'set': 'buddy'}
    days = ['2026-09-29', '2026-09-30', '2026-10-30', '2026-10-31', '2026-11-29'] + [f'2026-12-{n:02}' for n in range(1, 11)]
    for day in days: job('send', copy(day, f'copy of {day}' * 50), 'ok')
    if d.kind != 's3':
        # not ours, though its name fits; and one of ours that somebody changed since
        open(d.of('buddy-2020-01-01.json'), 'w').write('somebody else\'s'); open(d.of('buddy-2026-12-02.json'), 'w').write('changed by hand')
        sh(f'chmod a+rw {d.dir}/*')
    p = private('other-1.json', 'x'); job('send', {'path': p, 'to': d.place, 'set': 'other'}, 'ok')
    job('send', {'path': p, 'to': d.place, 'keep': {'daily': 1}}, 'bad-job')
    r = job('send', {**copy('2026-12-11', 'the newest'), 'keep': {'daily': 7, 'perMonth': 1}}, 'ok')
    stay = ['buddy-2026-09-30.json', 'buddy-2026-10-31.json', 'buddy-2026-11-29.json'] + [f'buddy-2026-12-{n:02}.json' for n in range(5, 12)] + ['other-1.json']
    if d.kind != 's3': stay += ['buddy-2020-01-01.json', 'buddy-2026-12-02.json']; assert r.r['leftAlone'] == ['buddy-2026-12-02.json'], r.r
    assert d.files() == sorted(stay), d.files(); return r.r['say']

@everywhere
def somebody_elses_file_stays(d):
    p = big('own.bin', 1)
    if d.kind == 's3': d.put('own.bin', '/etc/passwd')
    else: shutil.copy('/etc/passwd', d.of('own.bin')); os.chmod(d.of('own.bin'), 0o666)
    job('send', {'path': p, 'to': d.place}, 'exists'); assert sha(d.of('own.bin')) == sha('/etc/passwd') and d.files() == ['own.bin']
    job('send', {'path': p, 'to': d.place, 'overwrite': True}, 'ok'); assert sha(d.of('own.bin')) == sha(p)
    job('send', {'path': big('own.bin', 1, 5), 'to': d.place}, 'ok')

@everywhere
def goes_on_with_little_space_left(d):
    if d.kind in ('s3', 'webdav'): return 'NOT TESTED: nothing to go on with, or no folder to fill'
    owner = os.stat(d.dir); sh(f'mount -t tmpfs -o size=70m tmpfs {d.dir}')
    try:
        os.chown(d.dir, owner.st_uid, owner.st_gid); p = big('tight.bin', 50); j = {'path': p, 'to': d.place, 'limitMbps': 80}
        r = Run('send', j); r.sending(0.7); r.p.kill(); r.end(); r = job('send', {**j, 'limitMbps': 1000}, 'ok'); assert [l for l in r.lines if l['event'] == 'resumed'] and sha(d.of('tight.bin')) == sha(p)
    finally: sh(f'umount -l {d.dir}')

@test
def pipes_devices_and_waiting_for_the_job():
    d = D['sftp-only']; f = f'{HOME}/pipe'; os.path.exists(f) or os.mkfifo(f); os.chmod(f, 0o600); shutil.chown(f, USER)
    job('send', {'path': f, 'to': d.place}, 'bad-job'); job('check', {'path': '/dev/zero', 'sha256': '0' * 64}, 'bad-job'); job('send', {'path': big('s.bin', 1), 'to': {**d.place, 'passwordFile': f}}, 'secret-file')
    job('send', {'path': big('s.bin', 1), 'to': {**d.place, 'passwordFile': f'{HOME}/key'}}, 'secret-file')
    a, b = os.pipe(); p = subprocess.Popen([PROG, 'send'], stdin=a, stdout=subprocess.PIPE, env={'VERAXFER_PI_STATE': f'{TOP}/rootstate'}); time.sleep(1); p.send_signal(signal.SIGTERM); out = p.communicate(timeout=10)[0]; os.close(b); assert p.returncode == 11 and b'cancelled' in out, out

@test
def names_that_a_share_takes_for_one():
    top = f'{HOME}/two'; os.makedirs(top, exist_ok=True); [open(f'{top}/{n}', 'w').write(n) for n in ('README', 'readme')]; sh(f'chown -R {USER} {top}'); return job('send', {'path': top, 'to': D['smb'].place}, 'bad-job').r['say']

@test
def share_without_a_password():
    sh("sed -i 's/^server role.*/&\\nmap to guest = bad user/; s/^valid users.*/guest ok = yes/' /etc/samba/smb.conf; smbcontrol smbd reload-config; sleep 1")
    try: return job('send', {'path': big('s.bin', 1), 'to': {**D['smb'].place, 'user': 'nobody-here'}}, 'sign-in').r['say']
    finally: sh("sed -i '/^map to guest/d; s/^guest ok.*/valid users = vxsftp/' /etc/samba/smb.conf; smbcontrol smbd reload-config; sleep 1")

@test
def as_a_locked_down_service():
    # As Buddy's own service is: everything read-only but one folder and an empty /tmp
    d = D['sftp-only']; p = big('s.bin', 40); st = f'{TOP}/only'; os.makedirs(st, exist_ok=True); shutil.chown(st, USER, USER)
    j = private('job', json.dumps({'path': p, 'to': d.place})); 
    out = sh(f"unshare -m sh -c 'mount -t tmpfs tmpfs /tmp; chmod 1777 /tmp; mount --bind {st} {st}; mount -o remount,ro,bind /; mount -o remount,rw,bind {st}; exec setpriv --reuid {USER} --regid {USER} --clear-groups --no-new-privs env -i VERAXFER_PI_STATE={st} {PROG} send {j}'", ok=False)
    assert json.loads(out.splitlines()[-1])['code'] == 'ok', out[-500:]; assert os.path.exists(f'{st}/known_hosts.json'); d.clear()

@test
def cannot_be_read_back():
    d = Dest('sftp', f'{TOP}/h-vxblind/in', 2222, {**D['sftp-only'].place, 'user': 'vxblind', 'folder': f'{TOP}/h-vxblind/in'})
    r = job('send', {'path': big('blind.bin', 2), 'to': d.place}, 'unchecked'); assert d.files() == ['blind.bin.unchecked'], d.files(); return r.r['say']

@test
def server_key_changes():
    d = D['sftp-only']; shutil.rmtree(f'{HOME}/state', ignore_errors=True); p = big('s.bin', 1)
    r = job('send', {'path': p, 'to': d.place}, 'ok'); assert [l for l in r.lines if l['event'] == 'new-key']; d.clear()
    sshd(2)
    try:
        job('send', {'path': p, 'to': d.place}, 'server-key-changed'); assert d.files() == []
        job('forget-key', {'to': d.place}, 'ok'); job('send', {'path': p, 'to': d.place}, 'ok')
    finally: sshd(1); shutil.rmtree(f'{HOME}/state', ignore_errors=True)

@test
def folder_missing_and_not_allowed():
    for n, d in D.items():
        if n == 's3': continue
        job('send', {'path': big('s.bin', 1), 'to': {**d.place, 'folder': d.place['folder'] + '-none'}}, 'no-folder')
    p = D['sftp-only'].place; job('send', {'path': big('s.bin', 1), 'to': {**p, 'folder': '/etc'}}, 'no-permission')
    job('send', {'path': big('s.bin', 1), 'to': {**D['smb'].place, 'share': 'none'}}, 'no-folder')

@test
def secret_files_and_bad_jobs():
    p = big('s.bin', 1); d = D['sftp-only']; open_ = private('open', PW); os.chmod(open_, 0o644)
    job('send', {'path': p, 'to': {**d.place, 'passwordFile': open_}}, 'secret-file')
    job('send', {'path': p, 'to': {**d.place, 'typo': 1}}, 'bad-job'); job('send', {'path': 'relative', 'to': d.place}, 'bad-job')
    job('send', {'path': p, 'to': {**d.place, 'folder': '/a/../b'}}, 'bad-job'); job('fetch', {'url': 'http://localhost/x', 'path': f'{HOME}/x'}, 'bad-job')
    f = private('job.json', json.dumps({'path': p, 'to': {**{k: v for k, v in d.place.items() if k != 'passwordFile'}, 'password': PW}}))
    want(Run('send', None, arg=f), 'ok'); os.chmod(f, 0o640); want(Run('send', None, arg=f), 'secret-file'); d.clear()

@test
def share_pauses_for_a_while():
    d = D['smb']; p = big('nap.bin', 60); r = Run('send', {'path': p, 'to': d.place, 'limitMbps': 100}); r.sending(0.4); sh('pkill -STOP smbd'); time.sleep(9); sh('pkill -CONT smbd'); want(r, 'ok'); assert sha(d.of('nap.bin')) == sha(p); d.clear()

@test
def stop_is_heard_every_time():
    d = D['sftp-only']; p = big('often.bin', 200); worst = 0
    for i in range(12):
        d.clear(); r = Run('send', {'path': p, 'to': d.place, 'limitMbps': 100}); r.until(lambda l: l.get('phase') == 'sending'); time.sleep(0.13 * i); r.p.send_signal(signal.SIGTERM); t = time.time(); want(r, 'cancelled'); worst = max(worst, time.time() - t)
    assert worst < 8, worst; d.clear(); return f'12 times, the slowest {worst:.1f} s'

@test
def a_full_disk_and_a_folder():
    d = D['sftp-only']; top = f'{HOME}/many'; os.makedirs(top, exist_ok=True); [open(f'{top}/{i}', 'wb').write(os.urandom(4 * MB)) for i in range(6)]; sh(f'chown -R {USER} {top}'); o = os.stat(d.dir); sh(f'mount -t tmpfs -o size=15m tmpfs {d.dir}')
    try: os.chown(d.dir, o.st_uid, o.st_gid); job('send', {'path': top, 'to': d.place}, 'no-space-there'); sh(f'dd if=/dev/zero of={d.dir}/x bs=4k 2>/dev/null', ok=False); job('send', {'path': big('s.bin', 1), 'to': d.place}, 'no-space-there'); assert not [f for f in d.files() if f.startswith('.vx-')], d.files()
    finally: sh(f'umount -l {d.dir}'); shutil.rmtree(top)

@test
def the_limit_is_the_speed():
    d = D['sftp-only']; r = job('send', {'path': big('limit.bin', 100), 'to': d.place, 'limitMbps': 200}, 'ok'); s = [l for l in r.lines if l.get('phase') == 'sending' and l.get('bytesPerSecond')]
    d.clear(); v = s[-1]['bytesPerSecond'] / 1e6; assert 18 < v < 40, v; return f'{v:.0f} MB/s for a limit of 25 MB/s'

@test
def two_at_once():
    d = D['sftp-only']; p = big('two.bin', 40); r = Run('send', {'path': p, 'to': d.place, 'limitMbps': 100}); r.sending(0.1)
    job('send', {'path': p, 'to': d.place}, 'busy'); want(r, 'ok'); d.clear()

@test
def big_file_little_memory():
    p, out = big('huge.bin', 2500), []
    for n in ('sftp-key', 'smb', 'webdav'):
        d = D[n]; r = job('send', {'path': p, 'to': d.place}, 'ok'); d.clear(); out.append(f'{n} {r.peak} MB in {r.took:.0f} s'); assert r.peak < 160, r.peak
    WEB.file = p; r = job('fetch', {'url': f'https://localhost:{WEB.port}/f', 'path': f'{HOME}/got.bin', 'sha256': sha(p)}, 'ok'); out.append(f'fetch {r.peak} MB in {r.took:.0f} s'); assert r.peak < 160
    os.unlink(p); os.unlink(f'{HOME}/got.bin'); return '2.5 GB: ' + ', '.join(out)

# ---- fetching -------------------------------------------------------------------

class Web(http.server.BaseHTTPRequestHandler):
    protocol_version = 'HTTP/1.1'
    def log_message(s, *a): pass
    def do_GET(s):
        WEB.asked.append((s.path, s.headers.get('Range'), s.headers.get('Authorization')))
        if s.path.startswith('/to/'): s.send_response(302); s.send_header('Location', WEB.to); s.send_header('Content-Length', '0'); s.end_headers(); return
        if s.path == '/none': s.send_response(404); s.send_header('Content-Length', '0'); s.end_headers(); return
        size = os.path.getsize(WEB.file); a = 0; m = re.match(r'bytes=(\d+)-$', s.headers.get('Range') or '')
        if m and WEB.ranges and s.headers.get('If-Range') == WEB.tag: a = int(m[1]); s.send_response(206); s.send_header('Content-Range', f'bytes {a}-{size - 1}/{size}')
        else: s.send_response(200)
        s.send_header('Content-Length', str(size - a)); s.send_header('ETag', WEB.tag); s.end_headers()
        with open(WEB.file, 'rb') as f:
            f.seek(a)
            for b in iter(lambda: f.read(MB), b''): s.wfile.write(b)

class WEB: file = ''; tag = '"1"'; ranges = True; asked = []; to = ''; port = 9443

def web():
    class Quiet(http.server.ThreadingHTTPServer):
        daemon_threads = True
        def handle_error(s, *a): pass
    for port in (9443, 9444):
        h = Quiet(('127.0.0.1', port), Web); c = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER); c.load_cert_chain(f'{TOP}/ca/s.crt', f'{TOP}/ca/s.key')
        h.socket = c.wrap_socket(h.socket, server_side=True, do_handshake_on_connect=False); threading.Thread(target=h.serve_forever, daemon=True).start()

def fetch(name, mb=100, **k): WEB.file = big('src-' + name, mb); WEB.asked.clear(); to = f'{HOME}/{name}'; return to, {'url': f'https://localhost:9443/{name}', 'path': to, 'sha256': sha(WEB.file), **k}

@test
def fetch_network_cut():
    to, j = fetch('f1', limitMbps=200); r = Run('fetch', j); r.sending(0.4, 'fetching')
    with cut(9443): t = time.time(); r.end(); took = time.time() - t
    want(r, 'connection-lost'); assert not os.path.exists(to)
    r = job('fetch', j, 'ok'); assert sha(to) == j['sha256'] and not os.path.exists(to + '.vx-part'); a = [x[1] for x in WEB.asked]; assert a[-1], a
    return f'noticed after {took:.0f} s, went on at {int(a[-1][6:-1]) // MB} of 100 MB'

@test
def fetch_killed():
    to, j = fetch('f2', limitMbps=200); r = Run('fetch', j); r.sending(0.7, 'fetching'); r.p.kill(); r.end(); assert not os.path.exists(to)
    r = job('fetch', j, 'ok'); assert sha(to) == j['sha256']; assert int(WEB.asked[-1][1][6:-1]) > 50 * MB
    r = job('fetch', j, 'ok'); assert r.r['wasThere'] is True; job('fetch', {**j, 'sha256': '1' * 64}, 'exists'); assert sha(to) == j['sha256']

@test
def fetch_after_a_power_cut():
    # What the card never got reads as zeros: the note says which part is sure, and from another start of the machine only that counts
    to, j = fetch('f3', limitMbps=120); r = Run('fetch', j); r.sending(0.75, 'fetching'); r.p.kill(); r.end()
    n = [f for f in os.listdir(f'{HOME}/state/fetches')]; assert len(n) == 1, n; n = f'{HOME}/state/fetches/{n[0]}'
    e = json.load(open(n)); assert e['Safe'] == 64 * MB or e['Safe'] > 60 * MB, e; e['Boot'] = 'another'; json.dump(e, open(n, 'w'))
    with open(to + '.vx-part', 'r+b') as f: f.seek(e['Safe'] + 1000); f.write(bytes(5 * MB))
    job('fetch', j, 'ok'); assert sha(to) == j['sha256'] and WEB.asked[-1][1] == f"bytes={e['Safe']}-", WEB.asked[-1]

@test
def fetch_wrong_file_and_no_sum():
    to, j = fetch('f4', 5); job('fetch', {**j, 'sha256': 'ab' * 32}, 'mismatch'); assert not [f for f in os.listdir(HOME) if f.startswith('f4')]
    del j['sha256']; job('fetch', j, 'unchecked'); assert os.path.exists(to); job('fetch', j, 'exists')

@test
def fetch_when_the_file_changed_meanwhile():
    to, j = fetch('f5', limitMbps=200); r = Run('fetch', j); r.sending(0.4, 'fetching'); r.p.kill(); r.end()
    WEB.file = big('src-f5', 90, 9); WEB.tag = '"2"'; job('fetch', {**j, 'sha256': sha(WEB.file)}, 'ok'); assert sha(to) == sha(WEB.file)
    WEB.ranges = False; to, j = fetch('f6', limitMbps=200); r = Run('fetch', j); r.sending(0.4, 'fetching'); r.p.kill(); r.end(); job('fetch', j, 'ok'); assert sha(to) == j['sha256']; WEB.ranges = True

@test
def fetch_token_stays_home():
    to, j = fetch('f7', 2, token='ghp_secret_token_123'); j['url'] = 'https://localhost:9443/to/f7'; j['path'] = to = f'{HOME}/f7'; WEB.to = 'https://localhost:9444/f7'
    job('fetch', j, 'ok'); assert WEB.asked[0][2] == 'Bearer ghp_secret_token_123' and WEB.asked[1][2] is None, WEB.asked
    WEB.to = 'http://localhost:9444/f7'; job('fetch', {**j, 'path': to + 'b'}, 'server-error'); job('fetch', {**j, 'url': 'https://localhost:9443/none', 'path': to + 'b'}, 'not-found')

@test
def fetch_disk_full_here():
    m = f'{HOME}/small'; os.makedirs(m, exist_ok=True); sh(f'mount -t tmpfs -o size=80m tmpfs {m}'); shutil.chown(m, USER, USER)
    try:
        to, j = fetch('f8'); j['path'] = f'{m}/f8'; r = job('fetch', j, 'no-space-here'); say = r.r['say']
        to, j = fetch('f9', 40, limitMbps=80); j['path'] = f'{m}/f9'; r = Run('fetch', j); r.sending(0.2, 'fetching'); sh(f'dd if=/dev/zero of={m}/other bs=1M 2>/dev/null', ok=False)
        want(r, 'no-space-here'); os.unlink(f'{m}/other'); job('fetch', j, 'ok'); assert sha(j['path']) == j['sha256']
    finally: sh(f'umount -l {m}')
    return say

@test
def fetch_off_and_not_trusted():
    to, j = fetch('f10', 1)
    with cut(9443): r = job('fetch', j, 'offline')
    job('fetch', {**j, 'url': 'https://127.0.0.1:1/x'}, 'offline'); job('fetch', {**j, 'url': 'https://no-such-name.invalid/x'}, 'offline')
    job('fetch', j, 'certificate', env={'SSL_CERT_FILE': '/dev/null', 'SSL_CERT_DIR': '/nonexistent'}); return f'{r.took:.0f} s'

@test
def github_for_real():
    if not os.environ.get('VX_GITHUB'): return 'NOT TESTED: no VX_GITHUB'
    g = json.loads(os.environ['VX_GITHUB']); to = f'{HOME}/gh'; t = private('gh-token', os.environ['GH_TOKEN'])
    job('fetch', {'github': g, 'path': to}, 'not-found'); r = job('fetch', {'github': g, 'path': to, 'tokenFile': t}, 'ok'); assert r.r['expectedFrom'] == 'github'
    return f"{r.r['size']} bytes, only with the token"

@test
def readme_has_every_code():
    root = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
    code = {k: int(v) for k, v in re.findall(r'\["([a-z0-9-]+)"\] = (\d+)', open(f'{root}/src/Veraxfer.Pi/Fail.cs').read())}
    readme = {k: int(v) for k, v in re.findall(r'^\| `([a-z0-9-]+)` \| (\d+) \|', open(f'{root}/pi/README.md').read(), re.M)}
    assert code == readme == EXIT, (code, readme)

@test
def nothing_secret_was_said():
    said = '\n'.join(outputs); assert len(outputs) > 50
    for s in (PW, json.dumps(PW)[1:-1], 'ghp_secret_token_123', 'wrong-pass-1', os.environ.get('GH_TOKEN') or PW, S3PW): assert s not in said
    state = sh(f'grep -rlF -e "ss-word" -e ghp_secret -e wrong-pass {HOME}/state', ok=False); assert not state, state
    return f'{len(outputs)} lines and the state folder looked through'

def main():
    while sh("iptables -S INPUT | grep -E -- '--[ds]port (2222|445|8443|9000|9443) -j DROP'", ok=False): sh("iptables $(iptables -S INPUT | grep -E -- '--[ds]port (2222|445|8443|9000|9443) -j DROP' | head -1 | sed s/-A/-D/)")
    setup(); web()
    print(f'{sh("uname -m")}, {sh(". /etc/os-release; echo $PRETTY_NAME")}, kernel {sh("uname -r")}, {os.cpu_count()} cores, version {sh(PROG + " version")}', flush=True)
    for name, f, each in tests:
        for d in (D if each else [None]):
            label = name + (f' [{d}]' if d else '')
            if ONLY and not any(o in label for o in ONLY): continue
            t = time.time()
            try:
                if d: D[d].clear(); note = f(D[d]); D[d].clear()
                else: note = f()
                ok = 'skip' if str(note or '').startswith('NOT TESTED') else 'ok'
            except Exception as e:
                ok, note = 'FAIL', f'{type(e).__name__}: {e}'
                if not isinstance(e, AssertionError): traceback.print_exc()
            results.append((ok, label, note)); print(f'{ok:4} {label} ({time.time() - t:.0f} s){": " + str(note) if note else ""}', flush=True)
            sh(f'rm -f {HOME}/*.bin', ok=False)
    bad = [r for r in results if r[0] == 'FAIL']; print(f'\n{len(results)} tests: {sum(r[0] == "ok" for r in results)} passed, {len(bad)} failed, {sum(r[0] == "skip" for r in results)} not tested')
    sys.exit(1 if bad else 0)

main()
