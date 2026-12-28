"""The invented company "Sample Textiles", driven only through the installed API, as its own people. See ../README.md.

  from company import *;  c = Company();  c.tryc('ayesha', 'GET', '/api/kernel/me')  ->  (status, answer)
  tasks(c, who, document type)   decide(c, who, document type, 'approve', match='text in the task')   c.sql('select ...') looks into the database
"""
import datetime as dt, json, os, pathlib, random, sys, types
ROOT = pathlib.Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / 'build/release/test/upgrade'))
import customer as C
DIR, CODE = os.environ.get('TEST_DIR', '/srv/erp-test'), os.environ.get('CODE', 'sample')
URL, HOST, MAILS = 'http://127.0.0.1:5180', f'{CODE}.localhost', f'{DIR}/inst/mails'
C.PASSWORD = open(f'{DIR}/password').read().strip()
PEOPLE = {'tariq': ('Tariq (administrator)', []), 'danish': ('Danish (administrator)', []),
 'sana': ('Sana (HR)', ['hr_admin', 'employee']), 'omar': ('Omar (HR)', ['hr_admin', 'employee']),
 'hamza': ('Hamza Khan', ['line_manager', 'employee']), 'rabia': ('Rabia Noor', ['line_manager', 'employee']),
 'ayesha': ('Ayesha Malik', ['employee']), 'bilal': ('Bilal Ahmed', ['employee']), 'nadia': ('Nadia Iqbal', ['employee']), 'usman': ('Usman Raza', ['employee']),
 'farah': ('Farah', ['payroll_manager']), 'imran': ('Imran', ['executive']), 'faisal': ('Faisal', ['payroll_approver']), 'kiran': ('Kiran Shah', ['recruiter', 'employee'])}
class Company(C.Customer):
    def __init__(s, state=f'{DIR}/state-{CODE}.json'):
        super().__init__(types.SimpleNamespace(url=URL, host=HOST, mails=MAILS, psql=f'postgresql://postgres:postgres@127.0.0.1/erp_t_{CODE}', state=state))
    def token(s, who): return super().token({'payroll':'farah','approver':'faisal','hr':'sana','admin':'tariq','admin2':'danish'}.get(who,who))
    def login(s, who): return f'{who}@{CODE}.test'
    def tryc(s, who, m, p, b=None):
        st, d = s.raw(m, p, b, s.token(who)); 
        try: d = json.loads(d or b'null')
        except Exception: pass
        return st, d
    def held(s, a, who='danish'):
        if isinstance(a, dict) and a.get('requestId'): return s.post(who, f"/api/iam/maker-checker-requests/{a['requestId']}/approve", {'reason': 'agreed'})
        return a
    def setting(s, key, value, layer='company'):
        a = s.put('tariq', '/api/cfg/settings/' + key, {'layer': layer, 'scopeId': s.state['company'] if layer == 'company' else None, 'value': value, 'reason': 'test set-up'}); s.held(a); return a
def tasks(c,who,doc=None):
    st,a=c.tryc(who,'GET','/api/wf/inbox?pageSize=100'); 
    return [t for t in (a if isinstance(a,list) else a.get('items',[])) if not doc or t.get('documentType')==doc]
def decide(c,who,doc,verb='approve',comment='fine',match=''):
    out=[]
    for t in tasks(c,who,doc):
        if match and match not in json.dumps(t,ensure_ascii=False): continue
        tid=t.get('taskId') or t.get('id'); st,a=c.tryc(who,'POST',f'/api/wf/tasks/{tid}/{verb}',{'comment':comment}); out.append((st,json.dumps(a,ensure_ascii=False)[:160]))
    return out
