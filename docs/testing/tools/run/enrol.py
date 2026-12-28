import sys,hmac,hashlib,base64,struct,re; sys.path.insert(0,'.'); from lib import *
def totp(sec): 
  k=base64.b32decode(sec+'='*(-len(sec)%8)); h=hmac.new(k,struct.pack('>Q',int(utc().timestamp())//30),hashlib.sha1).digest(); o=h[-1]&15; return '%06d'%((struct.unpack('>I',h[o:o+4])[0]&0x7fffffff)%10**6)
def mailcode(a,since):
  for p in sorted(glob.glob(S+'/inst/mails/*.eml'),key=os.path.getmtime,reverse=True):
    if os.path.getmtime(p)<since: return
    m=email.message_from_string(open(p,encoding='utf-8').read(),policy=email.policy.default)
    if a not in str(m.get('To','')).lower(): continue
    b=m.get_body(preferencelist=('plain','html')).get_content(); f=re.search(r'\b(\d{6,8})\b',b)
    if f: return f.group(1)
ws=sys.argv[1:]; z={}; t0=time.time()
for w in ws:
  s,b=raw('POST','/api/iam/auth/sign-in',{'login':w+'@sample.test','password':PW}); a=json.loads(b); print(w,a.get('outcome')); ch=a['challengeToken']
  s,b=raw('POST','/api/iam/auth/mfa-enrolment',{'challengeToken':ch,'kind':'totp'}); e=json.loads(b); z[w]=(ch,e); print(s,{k:v for k,v in e.items() if k!='secret' and k!='otpAuthUri'})
sec=json.load(open('totp.json')) if os.path.exists('totp.json') else {}
for w in ws:
  ch,e=z[w]
  for _ in range(90):
    k=mailcode(w+'@',t0-2)
    if k: break
    time.sleep(1)
  s,b=raw('POST','/api/iam/auth/mfa-enrolment/confirm',{'challengeToken':ch,'deviceId':e['deviceId'],'code':totp(e['secret']),'emailCode':k}); a=json.loads(b); print(w,s,str(a)[:200]); 
  if a.get('accessToken'): tok[w]=(a['accessToken'],time.time()); sec[w]=e['secret']
json.dump(tok,open(TF,'w')); json.dump(sec,open('totp.json','w'))
