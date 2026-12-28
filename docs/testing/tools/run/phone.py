from company import *
import uuid, email.utils
class Phone:
    """the app's requests, as mobile/packages/api-client sends them"""
    def __init__(s,c,who,model='Test phone',install=None,ver='1.1.0'):
        s.c=c;s.who=who;s.install=install or str(uuid.uuid4());s.ver=ver;s.model=model
    def dev(s): return {'installId':s.install,'platform':'android','model':s.model,'osVersion':'15','appVersion':s.ver,'signals':[]}
    def sign(s,pw=None):
        st,b=s.req('POST','/api/iam/auth/sign-in',{'login':s.c.login(s.who),'password':pw or C.PASSWORD,'device':s.dev()},auth=False); s.t=(b or {}).get('accessToken') if isinstance(b,dict) else None; s.r=(b or {}).get('refreshToken') if isinstance(b,dict) else None; return st,b
    def req(s,m,p,b=None,auth=True,h={}):
        H={'Host':HOST,'Content-Type':'application/json','Api-Version':'1',**h}
        if auth: H['Authorization']='Bearer '+(s.t or '')
        r=C.urllib.request.Request(URL+p,data=None if b is None else json.dumps(b).encode(),method=m,headers=H)
        try:
            with C.urllib.request.urlopen(r,timeout=60) as x: d=x.read(); st=x.status
        except C.urllib.error.HTTPError as e: d=e.read(); st=e.code
        try: d=json.loads(d or b'null')
        except Exception: d=str(d[:80])
        return st,d
    def cmd(s,p,b,at=None,key=None):
        n=dt.datetime.now(dt.timezone.utc); return s.req('POST',p,b,h={'Idempotency-Key':key or str(uuid.uuid4()),'X-Captured-At':(at or n).isoformat(),'X-Device-Time':n.isoformat()})
def P(l,r,n=600): print('##',l,r[0],json.dumps(r[1],ensure_ascii=False)[:n]); return r[1]
