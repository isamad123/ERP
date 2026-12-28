import sys; sys.path.insert(0,sys.path[0]); from lib import *
st['company']=sql("select id from org.companies where not is_deleted order by created_at limit 1")
st['branch']=sql("select id from org.branches order by created_at limit 1"); save()
print(sql("select code,name_i18n from org.companies"), sql("select code,name_i18n from org.branches"), sql("select code,name_i18n,id from org.locations"), sql("select code,id from org.org_unit_types"), sql("select code,company_id,year from ref.calendars" ) if 0 else '')
C=st['company']
def mk(k,path,body,w='tariq'):
    if k not in st: st[k]=post(w,path,body)['id']; save()
    return st[k]
mk('loc_mill','/api/org/locations',{'companyId':C,'branchId':st['branch'],'code':'MILL','nameI18n':{'en':'Lahore mill','ur':'لاہور مل'},'timeZone':'Asia/Karachi','isActive':True,'regionCode':'PK-PB','address':{'line1':'1 Test Road','city':'Lahore'}})
mk('loc_office','/api/org/locations',{'companyId':C,'branchId':st['branch'],'code':'OFFICE','nameI18n':{'en':'Head office','ur':'صدر دفتر'},'timeZone':'Asia/Karachi','isActive':True,'regionCode':'PK-PB','address':{'line1':'1 Test Road','city':'Lahore'}})
mk('ut','/api/org/org-unit-types',{'code':'DEPT','nameI18n':{'en':'Department','ur':'شعبہ'},'levelHint':1,'isActive':True})
for k,code,en,ur in (('u_prod','PROD','Production','پیداوار'),('u_sales','SALES','Sales','فروخت'),('u_hr','HR','Human resources','انسانی وسائل')): mk(k,'/api/org/org-units',{'companyId':C,'code':code,'nameI18n':{'en':en,'ur':ur},'unitTypeId':st['ut'],'isActive':True})
# approvals of employment events stay as shipped
mk('pg','/api/hrm/pay-groups',{'companyId':C,'code':'MONTHLY','nameI18n':{'en':'Monthly staff','ur':'ماہانہ عملہ'},'frequency':'monthly','taxYearStartMonth':7},'farah')
print(c('farah','POST',f"/api/hrm/pay-groups/{st['pg']}/periods/generate",{'taxYear':2026}))
