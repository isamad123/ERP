import sys; sys.path.insert(0,sys.path[0]); from lib import *
src=open(sys.path[0]+'/people.py').read(); exec(src[src.index('P=['):src.index('roles=')])
for w,n,rs in P:
    if sql(f"select status from iam.users where id='{st['users'][w]}'")=='invited' and not link(w+'@sample.test'): post('tariq',f"/api/iam/users/{st['users'][w]}/invitation")
for w,n,rs in P:
    if w in tok: continue
    for _ in range(100):
        t=link(w+'@sample.test')
        if t: break
        time.sleep(1)
    activate(w,t)
print('activated')
roles={r['code']:r['id'] for r in get('tariq','/api/iam/roles?limit=200')['items']}
for w,n,rs in P:
    if w in('amna','imran'): continue
    for r in rs:
        s,j=c('tariq','POST','/api/iam/user-roles',{'userId':st['users'][w],'roleId':roles[r],'companyId':None,'validFrom':'2026-12-28','validTo':None,'reason':'joins the test company'}); h=held('amna',j); print(w,r,s,j if s>=300 else j['outcome'],h and h[0])
