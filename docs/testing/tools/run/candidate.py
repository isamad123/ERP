"""Candidates of the invented company over the public careers addresses."""
import http.client,json,uuid,time,os,re,email,glob
from email import policy
from company import HOST as H, MAILS
M=MAILS+'/'
def pub(m,p,b=None,sess=None,ct='application/json'):
    k=http.client.HTTPConnection('127.0.0.1',5180); h={'Host':H}
    if b is not None: h['Content-Type']=ct
    if sess: h['X-Candidate-Session']=sess
    k.request(m,p,(b if isinstance(b,bytes) else json.dumps(b).encode()) if b is not None else None,h); r=k.getresponse(); d=r.read()
    try: return r.status,json.loads(d or b'null')
    except Exception: return r.status,d
def mails(to,since=0):
    out=[]
    for f in glob.glob(M+'*'):
        if os.path.getmtime(f)>=since:
            msg=email.message_from_bytes(open(f,'rb').read(),policy=policy.default)
            if to in str(msg.get('To','')): out.append((os.path.getmtime(f),str(msg['Subject']),(msg.get_body(('plain','html')) or msg).get_content()))
    return sorted(out)
def code(to,since,sec=25):
    end=time.time()+sec
    while time.time()<end:
        for t,s,b in reversed(mails(to,since)):
            m=re.search(r'(?<!\d)(\d{6})(?!\d)',b)
            if m: return m[1]
        time.sleep(1)
def multipart(fields,files):
    B=uuid.uuid4().hex; o=b''
    for n,v in fields: o+=f'--{B}\r\nContent-Disposition: form-data; name="{n}"\r\n\r\n{v}\r\n'.encode()
    for n,fn,ct,d in files: o+=f'--{B}\r\nContent-Disposition: form-data; name="{n}"; filename="{fn}"\r\nContent-Type: {ct}\r\n\r\n'.encode()+d+b'\r\n'
    return o+f'--{B}--\r\n'.encode(),f'multipart/form-data; boundary={B}'
