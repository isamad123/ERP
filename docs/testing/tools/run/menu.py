import json,glob,fnmatch,sys
L={}
for f in glob.glob('web/packages/i18n/messages/*.en.json')+['web/packages/i18n/messages/en.json','web/packages/i18n/messages/menu.en.json']: L.update(json.load(open(f)))
roles={}
for f in glob.glob('src/**/Access/baseline-roles.json',recursive=True):
    if '/bin/' in f or '/obj/' in f: continue
    d=json.load(open(f)); 
    for r in (d.get('roles') if isinstance(d,dict) else d):
        x=roles.setdefault(r['code'],[[],[]]); 
        for g in r.get('grants',r.get('permissions',[])):
            p=g if isinstance(g,str) else g.get('permission') or g.get('permissions')
            x[0]+= p if isinstance(p,list) else [p]
        x[1]+=r.get('except',[])
def has(role,p):
    a,b=roles[role]; return any(fnmatch.fnmatchcase(p,q) for q in a if q) and not any(fnmatch.fnmatchcase(p,q) for q in b)
if __name__=='__main__':
    if len(sys.argv)>1 and sys.argv[1]=='p':
        for p in sys.argv[2:]: print(p,[r for r in roles if has(r,p)])
        sys.exit()
    for f in glob.glob('src/**/Access/menu.json',recursive=True):
        if '/bin/' in f or '/obj/' in f: continue
        d=json.load(open(f)); m=d if isinstance(d,list) else d.get('screens')
        for e in m: print(str(e.get('group')),'|',L.get('nav.group.'+str(e.get('group')),'?'),'›',L.get(e['labelKey'],e['labelKey']),'|',e['path'],'|',e.get('permission'),'|',e.get('feature'),e.get('setting',''),'|',','.join(r for r in roles if has(r,e.get('permission') or '') or any(has(r,q) for q in e.get('orPermissions',[]))))
