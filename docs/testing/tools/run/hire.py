import sys; sys.path.insert(0,sys.path[0]); from lib import *
import random
C=st['company']; E=st.setdefault('emp',{})
L=[('sana','E-101','Sana','Akram','female','2024-01-01','u_hr',None,'loc_office','permanent','HR administrator'),
('omar','E-102','Omar','Farooq','male','2024-01-01','u_hr',None,'loc_office','permanent','HR administrator'),
('hamza','E-103','Hamza','Khan','male','2024-01-01','u_prod',None,'loc_mill','permanent','Production manager'),
('rabia','E-109','Rabia','Noor','female','2024-01-01','u_sales',None,'loc_office','permanent','Sales manager'),
('ayesha','E-104','Ayesha','Malik','female','2025-01-01','u_prod','hamza','loc_mill','permanent','Machine operator'),
('bilal','E-105','Bilal','Ahmed','male','2025-07-01','u_prod','hamza','loc_mill','permanent','Machine operator'),
('nadia','E-106','Nadia','Iqbal','female','2026-10-01','u_prod','hamza','loc_mill','permanent','Quality checker'),
('usman','E-107','Usman','Raza','male','2026-12-01','u_sales','rabia','loc_office','permanent','Field sales officer'),
('zara','E-108','Zara','Sheikh','female','2026-07-01','u_hr',None,'loc_office','contract','Office assistant')]
rng=random.Random(5)
for w,no,f,l,g,j,u,m,loc,typ,title in L:
    if w not in E:
        a=post('sana','/api/hrm/employments',{'person':{'firstName':f,'lastName':l,'fatherOrSpouseName':'Invented Parent','gender':g,'dateOfBirth':f'19{rng.randrange(80,99)}-05-12','nationalityCode':'PK','identifiers':[{'kind':'cnic','countryCode':'PK','value':''.join(str(rng.randrange(1,10)) for _ in range(13)),'expiryDate':'2034-05-01'}],'contacts':[{'kind':'mobile','value':f'0300-55500{no[-2:]}','isPrimary':True}]},
         'companyId':C,'employeeType':typ,'joiningDate':j,'employeeNo':no,'expectedEndDate':'2027-06-30' if typ=='contract' else None,'assignment':{'orgUnitId':st[u],'branchId':st['branch'],'locationId':st[loc],'title':title,'payGroupId':st['pg'],'managerEmploymentId':E.get(m)}})
        E[w]=a['employment']['id']; save(); print(w,a['employment'].get('employeeNo'),a['employment'].get('status'))
    rv=int(sql(f"select row_version from hrm.employments where id='{E[w]}'"))
    s,j2=c('sana','PUT',f"/api/hrm/employments/{E[w]}/user",{'userId':st['users'][w],'rowVersion':rv}); print('  link',s, j2 if s>=300 else '')
