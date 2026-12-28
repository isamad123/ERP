import sys; sys.path.insert(0,sys.path[0]); from lib import *
log=open(S+'/inst/provision.log').read(); t=urllib.parse.unquote(re.search(r'token=(\S+)',log).group(1))
if 'tariq' not in tok: activate('tariq',t)
P=[('amna','Amna Javed',['tenant_admin']),('sana','Sana Akram',['hr_admin','employee']),('omar','Omar Farooq',['hr_admin','employee']),('hamza','Hamza Khan',['line_manager','employee']),('rabia','Rabia Noor',['line_manager','employee']),
('ayesha','Ayesha Malik',['employee']),('bilal','Bilal Ahmed',['employee']),('nadia','Nadia Iqbal',['employee']),('usman','Usman Raza',['employee']),('zara','Zara Sheikh',['employee']),
('farah','Farah Siddiqui',['payroll_manager']),('faisal','Faisal Qureshi',['payroll_officer']),('kamran','Kamran Shah',['payroll_approver']),('aliya','Aliya Hassan',['auditor']),('imran','Imran Baig',['executive'])]
roles={r['code']:r['id'] for r in get('tariq','/api/iam/roles?limit=200')['items']}; print(list(roles))
U=st.setdefault('users',{})
for w,n,rs in P:
    if w not in U: U[w]=post('tariq','/api/iam/users',{'username':w+'@sample.test','email':w+'@sample.test','displayName':n,'language':'en','timeZone':'Asia/Karachi','defaultCompanyId':None,'accessValidTo':None})['id']; save()
    for r in rs:
        s,j=c('tariq','POST','/api/iam/user-roles',{'userId':U[w],'roleId':roles[r],'companyId':None,'validFrom':'2026-12-28','validTo':None,'reason':'joins the test company'}); print(w,r,s,j)
