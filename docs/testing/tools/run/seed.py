"""Fills the customer of tenant.sh: people with the shipped roles, employees, policies, leave, a roster with punches, pay and one paid month.

  CODE=sample python3 seed.py        a step that is done is noted in the state file; a run that stopped goes on where it was
All names, numbers and amounts are invented; none says anything about the law. The dates are fixed (December 2026): move them for another month.
"""
import re, subprocess, urllib.parse
from company import *
c = Company(); s = c.state; done = s.setdefault('done', [])


def step(name):
    def run(f):
        if name not in done:
            f(); done.append(name); c.save(); print('ok', name, flush=True)
    return run


def must(answer, what):
    status, body = answer
    if status >= 300:
        raise SystemExit(f'{what}: {status} {json.dumps(body, ensure_ascii=False)[:600]}')
    return body


def version(table, row): return int(c.sql(f"select row_version from {table} where id='{row}'"))
def hr(who): return 'omar' if who == 'sana' else 'sana'  # nobody changes their own record


@step('people')
def _():
    s['company'] = c.sql("select id from org.companies where not is_deleted order by created_at limit 1")
    s['branch'] = c.sql("select id from org.branches order by created_at limit 1")
    s['roles'] = dict(l.split('|') for l in c.sql("select code,id from iam.roles").splitlines())
    ids = s['users'] = dict(l.split('|') for l in c.sql("select split_part(email::text,'@',1),id from iam.users where not is_system").splitlines())
    if 'tariq' not in s.setdefault('active', []):  # the first administrator's link is printed when the customer is made
        c.activate('tariq', urllib.parse.unquote(re.search(r'[?&]token=(\S+)', open(f'{DIR}/inst/provision-{CODE}.log').read())[1])); s['active'].append('tariq'); c.save()
    for w, (name, _r) in PEOPLE.items():
        if w not in ids:
            ids[w] = c.post('tariq', '/api/iam/users', {"username": c.login(w), "email": c.login(w), "displayName": name, "language": "en", "timeZone": "Asia/Karachi"})['id']
            c.post('tariq', f'/api/iam/users/{ids[w]}/invitation')
    for w in PEOPLE:
        if w not in s['active']:
            c.activate(w, c.wait('invitation ' + w, lambda w=w: c.link(c.login(w)), 120)); s['active'].append(w); c.save()


@step('roles')
def _():
    # The first administrator gives the shipped roles; a sensitive one waits for the second administrator, danish.
    give = lambda w, role: must(c.tryc('tariq', 'POST', '/api/iam/user-roles', {'userId': s['users'][w], 'roleId': s['roles'][role], 'companyId': None, 'validFrom': None, 'validTo': None, 'reason': 'test company'}), f'{w} {role}')
    if not c.sql(f"select 1 from iam.user_roles where user_id='{s['users']['danish']}' and role_id='{s['roles']['tenant_admin']}'"):
        subprocess.run([str(pathlib.Path(__file__).with_name('second-admin.sh'))], check=True, stdout=subprocess.DEVNULL)
    for w, (_n, roles) in PEOPLE.items():
        if w not in ('tariq', 'danish'):
            for r in [*roles, 'business_user']:
                c.held(give(w, r))


@step('units')
def _():
    kind = c.post('tariq', '/api/org/org-unit-types', {"code": "DEP", "nameI18n": {"en": "Department", "ur": "شعبہ"}, "levelHint": 1, "isActive": True})['id']
    s['units'] = {k: c.post('tariq', '/api/org/org-units', {"companyId": s['company'], "code": k, "nameI18n": {"en": e, "ur": u}, "unitTypeId": kind, "isActive": True})['id']
                  for k, e, u in (('HR', 'Human Resources', 'انسانی وسائل'), ('PRO', 'Production', 'پیداوار'), ('SAL', 'Sales', 'فروخت'))}
    # Off while the company is filled: otherwise every salary and account waits for a second person. Switch on again to look at those approvals.
    c.setting('hrm.employment_events.approval_kinds', []); c.setting('hrm.bank_accounts.requires_approval', False); c.setting('hrm.pay.change_approval', False)


STAFF = [  # user, number, first, last, gender, joining, line manager, unit, title
    ('sana', 'E-101', 'Sana', 'Qureshi', 'female', '2024-01-01', None, 'HR', 'HR manager'), ('omar', 'E-102', 'Omar', 'Siddiqui', 'male', '2024-01-01', None, 'HR', 'HR officer'),
    ('hamza', 'E-103', 'Hamza', 'Khan', 'male', '2024-01-01', None, 'PRO', 'Production manager'), ('ayesha', 'E-104', 'Ayesha', 'Malik', 'female', '2025-01-01', 'hamza', 'PRO', 'Quality inspector'),
    ('bilal', 'E-105', 'Bilal', 'Ahmed', 'male', '2025-07-01', 'hamza', 'PRO', 'Machine operator'), ('nadia', 'E-106', 'Nadia', 'Iqbal', 'female', '2026-10-01', 'hamza', 'PRO', 'Machine operator'),
    ('usman', 'E-107', 'Usman', 'Raza', 'male', '2026-12-01', 'hamza', 'PRO', 'Helper'), ('zara', 'E-108', 'Zara', 'Sheikh', 'female', '2026-07-01', None, 'SAL', 'Sales assistant'),
    ('rabia', 'E-109', 'Rabia', 'Noor', 'female', '2024-01-01', None, 'SAL', 'Sales manager'), ('kiran', 'E-110', 'Kiran', 'Shah', 'female', '2025-02-01', 'sana', 'HR', 'Recruiter')]
JOINED = {x[0]: x[5] for x in STAFF}


@step('hire')
def _():
    e, rng = s.setdefault('emp', {}), random.Random(11)
    for i, (w, no, first, last, g, joined, boss, unit, title) in enumerate(STAFF):
        number = "".join(str(rng.randrange(1, 10)) for _ in range(13))
        if w not in e:
            e[w] = must(c.tryc('sana', 'POST', '/api/hrm/employments', {
                "person": {"firstName": first, "lastName": last, "fatherOrSpouseName": "Invented Parent", "nameLocal": "آزمائشی نام", "gender": g, "dateOfBirth": f"19{88 + i % 8}-0{1 + i % 9}-1{i % 9}",
                           "nationalityCode": "PK", "maritalStatus": "single", "identifiers": [{"kind": "cnic", "countryCode": "PK", "value": number, "expiryDate": "2034-05-01"}],
                           "contacts": [{"kind": "mobile", "value": f"0300-55500{10 + i}", "isPrimary": True}, {"kind": "email_work", "value": c.login(w), "isPrimary": True}],
                           "addresses": [{"kind": "permanent", "address": {"line1": f"House {i + 1}, Sample Street", "city": "Lahore"}, "validFrom": "2015-01-01"}]},
                "companyId": s['company'], "employeeNo": no, "employeeType": "contract" if w == 'zara' else "permanent", "joiningDate": joined,
                "assignment": {"orgUnitId": s['units'][unit], "branchId": s['branch'], "title": title, "managerEmploymentId": e.get(boss)}}), w)['employment']['id']; c.save()
        if w in s['users']:
            must(c.tryc(hr(w), 'PUT', f'/api/hrm/employments/{e[w]}/user', {'userId': s['users'][w], 'rowVersion': version('hrm.employments', e[w])}), 'link ' + w)


def policy(kind, code, parameters, start="2024-01-01"):
    m = must(c.tryc('sana', 'POST', '/api/hrm/policies', {"companyId": s['company'], "policyType": kind, "code": code, "name": {"en": code.title(), "ur": "پالیسی"}, "parameters": parameters}), kind)
    d = m['versions'][0]
    c.post('sana', f"/api/hrm/policy-versions/{d['id']}/activate", {"effectiveFrom": start, "rowVersion": d['rowVersion']})
    c.post('sana', '/api/hrm/policy-assignment-sets/activate', {"companyId": s['company'], "policyType": kind, "effectiveFrom": start, "basedOn": None, "assignments": [
        {"policyId": m['id'], "precedence": 1, "rule": {"conditions": [{"attribute": "employee_type", "operator": "in", "values": ["permanent", "contract"]}]}}]})


@step('attendance policy')
def _(): policy("attendance", "ATTENDANCE", {"lateGraceMinutes": 10, "earlyGraceMinutes": 10, "absentBelowMinutes": 240, "breakMode": "fixed", "breakMinutes": 60, "roundingMode": "none",
                                             "shiftWindowMinutes": 120, "weeklyOffWork": "record", "holidayWork": "record"})
@step('notice policy')
def _(): policy("notice_period", "NOTICE", {"bands": [{"serviceMonthsFrom": 0, "days": 30}]})


@step('leave')
def _():
    s['lt'] = {code: c.post('sana', '/api/hrm/leave-types', {"companyId": s['company'], "code": code, "nameI18n": {"en": en, "ur": ur}, "isPaid": True, "counting": "working_days", "unit": unit,
                                                             "requiresDocument": False, "isCompOff": False, "isUnpaidDeduction": False})['id']
               for code, en, ur, unit in (("AL", "Annual leave", "سالانہ رخصت", "half_day"), ("CL", "Casual leave", "اتفاقی رخصت", "day"))}
    policy("leave", "LEAVE", {"types": [{"leaveType": x, "entitlement": {"model": "manual"}} for x in ("AL", "CL")]})
    for w, e in s['emp'].items():
        for kind, day in (('opening', max('2026-01-01', JOINED[w])), ('grant', '2027-01-01')):
            for t, q in (('AL', 20), ('CL', 10)):
                must(c.tryc(hr(w), 'POST', f'/api/hrm/employments/{e}/leave-ledger', {"leaveTypeId": s['lt'][t], "kind": kind, "quantity": q, "entryDate": day, "reason": "Yearly leave"}), f'leave {w} {day}')


TEAM = ('hamza', 'ayesha', 'bilal', 'nadia', 'usman')


@step('roster and punches')
def _():
    shift = c.post('sana', '/api/hrm/shifts', {"companyId": s['company'], "code": "DAY", "nameI18n": {"en": "Day shift", "ur": "دن کی شفٹ"}, "shiftType": "fixed", "startTime": "09:00", "endTime": "17:00",
                                               "crossesMidnight": False, "minFullDayMinutes": 400})['id']
    r = c.post('sana', '/api/hrm/rosters', {"companyId": s['company'], "name": "December and January", "orgUnitId": s['units']['PRO'], "periodStart": "2026-12-01", "periodEnd": "2027-01-31"})['id']
    days = [dt.date(2026, 12, 1) + dt.timedelta(n) for n in range(62)]
    for month in (12, 1):
        c.put('sana', f'/api/hrm/rosters/{r}/days', {"changes": [{"employmentId": s['emp'][w], "workDate": d.isoformat(), "dayType": "weekly_off" if d.weekday() >= 5 else "working",
                                                                   "shiftId": None if d.weekday() >= 5 else shift, "reason": None} for w in TEAM for d in days if d.month == month]})
    c.post('sana', f'/api/hrm/rosters/{r}/publish', {"rowVersion": version('hrm.rosters', r)})
    today, events = C.today_there(), []
    for n, w in enumerate(('ayesha', 'bilal', 'nadia')):
        for d in days:
            if d >= today or d.weekday() >= 5 or (w == 'bilal' and d.day == 15):  # one absence
                continue
            start = dt.datetime(d.year, d.month, d.day, 8, 55, tzinfo=C.KARACHI) + dt.timedelta(minutes=n * 2 + (25 if w == 'ayesha' and d.day in (10, 21) else 0))  # two late days
            events.append({"employmentId": s['emp'][w], "eventAt": start.isoformat(), "direction": "in", "source": "hr_entry", "idempotencyKey": f"p:{w}:{d}:i"})
            if not (w == 'ayesha' and d.day == 17):  # one forgotten check-out
                events.append({"employmentId": s['emp'][w], "eventAt": (start + dt.timedelta(hours=8, minutes=10)).isoformat(), "direction": "out", "source": "hr_entry", "idempotencyKey": f"p:{w}:{d}:o"})
    for i in range(0, len(events), 50):
        c.post('sana', '/api/hrm/attendance/events', {"events": events[i:i + 50]})
    for w in TEAM:
        c.post('sana', f"/api/hrm/employments/{s['emp'][w]}/attendance-days/process", {"from": "2026-12-01", "to": today.isoformat()})


@step('pay set-up')
def _():
    co = s['company']
    g = s['group'] = c.post('farah', "/api/hrm/pay-groups", {"companyId": co, "code": "MONTHLY", "nameI18n": {"en": "Monthly staff", "ur": "ماہانہ عملہ"}, "frequency": "monthly", "taxYearStartMonth": 7})['id']
    c.post('farah', f"/api/hrm/pay-groups/{g}/periods/generate", {"taxYear": 2026})
    s['per'] = {m: c.sql(f"select id from hrm.pay_periods where pay_group_id='{g}' and start_date='{m}-01'") for m in ('2026-11', '2026-12')}
    part = lambda code, name, order, method, **k: c.post('farah', "/api/hrm/pay-components", {"companyId": co, "code": code, "nameI18n": {"en": name, "ur": "جزو " + code}, "kind": "earning", "payslipOrder": order,
        "isRecurring": True, "isOneTimeAllowed": False, "version": {"validFrom": "2024-01-01", "method": method, "proRataRule": "none", "statutoryFlags": {}, **k}})['id']
    b = s['basic'] = part("BASIC", "Basic salary", 1, "fixed"); h = part("HOUSE_RENT", "House rent", 2, "percent_of", baseComponentIds=[b])
    st = s['structure'] = c.post('farah', "/api/hrm/salary-structures", {"companyId": co, "code": "STAFF", "nameI18n": {"en": "Staff", "ur": "عملہ"}})['id']
    c.put('farah', f"/api/hrm/salary-structures/{st}", {"rowVersion": 1, "components": {"validFrom": "2024-01-01", "items": [
        {"componentId": b, "evaluationOrder": 1, "isMandatory": True}, {"componentId": h, "evaluationOrder": 2, "defaultPercent": 45, "isMandatory": False}]}})
    s['bank'] = must(c.tryc('tariq', 'POST', '/api/ref/banks', {"code": "SAMPLEBK", "nameI18n": {"en": "Sample Bank", "ur": "نمونہ بینک"}, "countryCode": "PK", "ibanPrefix": "MEZN", "isActive": True}), 'bank')['id']


@step('pay of the people')
def _():
    rng = random.Random(5)
    for i, (w, e) in enumerate(s['emp'].items()):
        must(c.tryc('farah', 'POST', f"/api/hrm/employments/{e}/compensation", {"structureId": s['structure'], "validFrom": JOINED[w], "reasonCode": "initial_pay",
                                                                                "lines": [{"componentId": s['basic'], "amount": 40000 + 5000 * i}]}), 'pay ' + w)
        must(c.tryc(hr(w), 'POST', f'/api/hrm/employments/{e}/events', {"kind": "transfer", "reasonCode": "business_need", "effectiveDate": max(JOINED[w], '2026-11-01'),
                                                                        "assignment": {"payGroupId": s['group']}, "rowVersion": version('hrm.employments', e)}), 'pay group ' + w)
        must(c.tryc(hr(w), 'POST', f"/api/hrm/employments/{e}/bank-accounts", {"reason": "salary account", "duplicates": "review", "changes": [
            {"action": "add", "paymentMode": "bank_transfer", "bankId": s['bank'], "accountTitle": f"Invented account {i + 1}", "iban": C.iban(rng), "splitKind": "remainder", "priority": 1, "validFrom": JOINED[w]}]}), 'account ' + w)


@step('November paid')
def _():
    print('go-live', c.tryc('tariq', 'POST', '/api/cfg/readiness/hrm/go-live', {"companyId": s['company']})[0])
    approve = c.approve; c.approve = lambda _who, kind, document: approve('faisal', kind, document)
    for w, e in s['emp'].items():
        if JOINED[w] <= '2026-11-30':
            c.tryc('sana', 'POST', f"/api/hrm/employments/{e}/attendance-days/process", {"from": "2026-11-01", "to": "2026-11-30"})
    s['run'] = c.run_month(s['per']['2026-11'])
