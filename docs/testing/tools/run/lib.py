import json,os,re,glob,time,subprocess,urllib.request,urllib.error,urllib.parse,email,email.policy,datetime as dt
S=os.environ['ERP_TEST_DIR']; URL='http://127.0.0.1:5280'; HOST='sample.install.test'; PW='Sample-Horse-2026!'
DB='host=127.0.0.1 port=5432 user=postgres password=postgres dbname=erp_t_sample'
TF=S+'/tokens.json'; SF=S+'/state.json'
st=json.load(open(SF)) if os.path.exists(SF) else {}
tok=json.load(open(TF)) if os.path.exists(TF) else {}
def save(): json.dump(st,open(SF,'w'),indent=1)
class R(Exception): pass
OFF=int(open(S+'/offset').read()) if os.path.exists(S+'/offset') else 0
def utc(): return dt.datetime.now(dt.timezone.utc)+dt.timedelta(seconds=OFF)
def raw(m,p,b=None,t=None,h=None,data=None,ct=None):
    H={'Host':HOST,'Accept':'application/json'}; H.update(h or {})
    if b is not None: data=json.dumps(b).encode(); H['Content-Type']='application/json'
    if ct: H['Content-Type']=ct
    if t: H['Authorization']='Bearer '+t
    q=urllib.request.Request(URL+p,data=data,method=m,headers=H)
    try:
        with urllib.request.urlopen(q,timeout=120) as r: return r.status,r.read()
    except urllib.error.HTTPError as e: return e.code,e.read()
def token(w):
    k=tok.get(w)
    if k and time.time()-k[1]<200: return k[0]
    s,b=raw('POST','/api/iam/auth/sign-in',{'login':w+'@sample.test','password':PW}); a=json.loads(b or b'{}')
    if s!=200 or not a.get('accessToken'): raise R(f'sign-in {w} {s} {b[:300]}')
    tok[w]=(a['accessToken'],time.time()); json.dump(tok,open(TF,'w')); return a['accessToken']
def c(w,m,p,b=None,show=False,h=None):
    """returns (status, json)"""
    s,d=raw(m,p,b,token(w) if w else None,h)
    try: j=json.loads(d) if d else None
    except Exception: j=d
    if show: print(w,m,p,'->',s,json.dumps(j,ensure_ascii=False)[:show if isinstance(show,int) and show>1 else 700] if not isinstance(j,bytes) else j[:200])
    return s,j
def ok(w,m,p,b=None):
    s,j=c(w,m,p,b)
    if s not in(200,201,202,204): raise R(f'{w} {m} {p} -> {s} {json.dumps(j)[:1200] if not isinstance(j,bytes) else j[:400]}')
    return j
def get(w,p): return ok(w,'GET',p)
def post(w,p,b=None): return ok(w,'POST',p,{} if b is None else b)
def put(w,p,b): return ok(w,'PUT',p,b)
def sql(t):
    d=subprocess.run(['psql',DB,'-v','ON_ERROR_STOP=1','-qAt','-c',t],capture_output=True,text=True)
    if d.returncode: raise R(d.stderr)
    return d.stdout.strip()
def link(a):
    for p in sorted(glob.glob(S+'/inst/mails/*.eml'),reverse=True):
        m=email.message_from_string(open(p,encoding='utf-8').read(),policy=email.policy.default)
        if a not in str(m.get('To','')).lower(): continue
        b=m.get_body(preferencelist=('plain','html')); f=re.search(r'[?&#]token=([^\s"<&]+)',b.get_content() if b else '')
        if f: return urllib.parse.unquote(f.group(1))
def activate(w,t):
    s,b=raw('POST','/api/iam/auth/activate',{'token':t,'newPassword':PW}); a=json.loads(b or b'{}')
    if s!=200: raise R(f'activate {w} {s} {b[:400]}')
    if a.get('accessToken'): tok[w]=(a['accessToken'],time.time()); json.dump(tok,open(TF,'w'))
    return a
def approve(w,doctype,docid,action='approve',comment='agreed',wait=15):
    for _ in range(wait*2):
        t=sql(f"select t.id from wf.workflow_tasks t join wf.workflow_instances i on i.id=t.instance_id where i.document_type='{doctype}' and i.document_id='{docid}' and t.status='pending' order by t.created_at desc limit 1")
        if t: break
        time.sleep(.5)
    return c(w,'POST',f'/api/wf/tasks/{t}/{action}',{'comment':comment})
def held(w,ans,reason='agreed'):
    if isinstance(ans,dict) and ans.get('requestId'): return c(w,'POST',f"/api/iam/maker-checker-requests/{ans['requestId']}/approve",{'reason':reason})
def setting(key,val,layer='company',scope=None,w='tariq',w2='amna'):
    a=put(w,'/api/cfg/settings/'+key,{'layer':layer,'scopeId':scope or (st['company'] if layer=='company' else None),'value':val,'reason':'test company'})
    return a,held(w2,a)
T={}
for f in glob.glob(os.path.join(os.path.dirname(os.path.abspath(__file__)),'../../../../src/**/Localization/*.en.json'),recursive=True):
    if '/bin/' not in f and '/obj/' not in f: T.update({k:v for k,v in json.load(open(f,encoding='utf-8')).items() if isinstance(v,str)})
def say(r):
    s,j=r
    if isinstance(j,dict) and s>=400:
        e={k:[T.get(x,x) for x in v] for k,v in (j.get('errors') or {}).items()}
        x={k:v for k,v in j.items() if k not in('type','title','status','errors','traceId')}
        return f"{s} {j.get('title')} = {T.get(j.get('title'),'?')} {e or ''} {x or ''}"
    return f"{s} {json.dumps(j,ensure_ascii=False)[:500] if not isinstance(j,bytes) else j[:100]}"
def phone(w):
    k='ph:'+w
    if k in tok and time.time()-tok[k][1]<200: return tok[k][0]
    dv={'installId':'inst-'+w+'-0001-aaaa-bbbb-cccc','platform':'android','appVersion':'1.1.0','osVersion':'15','model':'Test phone','riskSignals':{},'deviceTime':utc().isoformat()}
    s,b=raw('POST','/api/iam/auth/sign-in',{'login':w+'@sample.test','password':PW,'device':dv}); a=json.loads(b)
    if not a.get('accessToken'): raise R(f'phone {w} {s} {b[:400]}')
    tok[k]=(a['accessToken'],time.time()); json.dump(tok,open(TF,'w')); return a['accessToken']
import uuid
def mp(w,direction,lat=None,lon=None,acc=10,status='ok',reason=None,offline=False,mock=False,cap=None,key=None):
    n=utc()
    h={'Idempotency-Key':key or 'loc-'+uuid.uuid4().hex,'X-Device-Time':n.isoformat().replace('+00:00','Z')}
    if cap: h['X-Captured-At']=cap
    s,d=raw('POST','/api/hrm/attendance/mobile-punches',{'companyId':st['company'],'direction':direction,'locationStatus':status,'latitude':lat,'longitude':lon,'accuracyM':acc if status=='ok' else None,'mockLocation':mock,'offline':offline,'reason':reason},phone(w),h)
    return s,json.loads(d) if d else None
