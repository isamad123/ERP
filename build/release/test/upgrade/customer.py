#!/usr/bin/env python3
"""The fictional customer of the upgrade rehearsal (slice S1.76d), driven only through the installed API, as its own people would use it.

  customer.py fill   --url ... --host <customer host> --mails <folder> --psql "<libpq uri of the customer database>" --state <file> --admin-token <token>
      On the OLD release: people sign up from their e-mails, the Pakistan pack's tax rule is assigned, employees are hired and paid, attendance and
      leave are recorded, two payroll months are calculated, approved and locked, payslips are made.
  customer.py read   ... --out <file>     what the people of the customer see: payslip figures, the SHA-256 of every payslip PDF, balances, a letter
  customer.py calls  ... --until <file> --out <file>   one person goes on reading, without a pause, until the file exists: every answer must be 200 (while a database is
                                          being upgraded). It writes nothing, so the tables can be compared afterwards; the sign-in is the one the last `read` kept
  customer.py work   ...                  on the NEW release: the same people go on (sign in with the old password, a raise, a leave request, the next payroll month
                                          locked, payslips made)

Every name, number and amount is made up. TEST ONLY: roles are given in the database, because Release 1.0 had no way for the first administrator to give the HR and
payroll roles (CR-210). Standard library only; psql on PATH.
"""
import argparse
import datetime as dt
import glob
import hashlib
import json
import os
import random
import re
import subprocess
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
import email
import email.policy

PASSWORD = "Rehearsal-Horse-76!"
PEOPLE = {  # who acts, with the shipped roles they hold
    "admin2": ["tenant_admin"],
    "hr": ["hr_admin"],
    "hr2": ["hr_admin"],
    "payroll": ["payroll_manager"],
    "approver": ["payroll_approver"],
    "manager": ["employee", "line_manager"],
    "emp1": ["employee"],
    "emp2": ["employee"],
}
KARACHI = dt.timezone(dt.timedelta(hours=5))


class Refused(Exception):
    def __init__(self, method, path, status, body):
        super().__init__(f"{method} {path} answered {status}: {body[:1500]}")
        self.status, self.body = status, body


class Customer:
    def __init__(self, a):
        self.a = a
        self.tokens = {}
        self.state = json.load(open(a.state, encoding="utf-8")) if os.path.exists(a.state) else {}

    def save(self):
        with open(self.a.state, "w", encoding="utf-8") as f:
            json.dump(self.state, f, indent=1)
        os.chmod(self.a.state, 0o600)

    # ---------------------------------------------------------------- transport
    def raw(self, method, path, body=None, token=None):
        headers = {"Host": self.a.host, "Accept": "application/json"}
        data = None
        if body is not None:
            data, headers["Content-Type"] = json.dumps(body).encode(), "application/json"
        if token:
            headers["Authorization"] = "Bearer " + token
        request = urllib.request.Request(self.a.url + path, data=data, method=method, headers=headers)
        try:
            with urllib.request.urlopen(request, timeout=180) as r:
                return r.status, r.read()
        except urllib.error.HTTPError as e:
            return e.code, e.read()

    def token(self, who):
        kept = self.tokens.get(who)
        if kept and time.time() - kept[1] < 200:  # an access token lives five minutes
            return kept[0]
        status, body = self.raw("POST", "/api/iam/auth/sign-in", {"login": self.login(who), "password": PASSWORD})
        answer = json.loads(body or b"{}")
        if status != 200 or not answer.get("accessToken"):
            raise Refused("POST", "/api/iam/auth/sign-in (" + who + ")", status, body.decode())
        self.tokens[who] = (answer["accessToken"], time.time())
        return answer["accessToken"]

    def login(self, who):
        return "hr.admin@acme.install.test" if who == "admin" else f"{who}@acme.install.test"

    def call(self, who, method, path, body=None, ok=(200, 201, 202, 204)):
        status, data = self.raw(method, path, body, self.token(who))
        if status not in ok:
            raise Refused(method, path, status, data.decode("utf-8", "replace"))
        answer = json.loads(data) if data and data[:1] in b"{[" else data
        if os.environ.get("REHEARSAL_TRACE"):
            print(f"    {who} {method} {path} -> {status} {str(answer)[:300]}", file=sys.stderr)
        return answer

    def post(self, who, path, body=None):
        return self.call(who, "POST", path, body if body is not None else {})

    def put(self, who, path, body):
        return self.call(who, "PUT", path, body)

    def get(self, who, path):
        return self.call(who, "GET", path)

    def sql(self, text):
        done = subprocess.run(["psql", self.a.psql, "-v", "ON_ERROR_STOP=1", "-qAt", "-c", text], capture_output=True, text=True)
        if done.returncode:
            raise SystemExit("psql: " + done.stderr)
        return done.stdout.strip()

    def wait(self, what, question, seconds=300):
        end = time.time() + seconds
        while time.time() < end:
            answer = question()
            if answer:
                return answer
            time.sleep(1)
        raise SystemExit(f"waited {seconds} s for {what}")

    # ---------------------------------------------------------------- people
    def link(self, address):
        for path in sorted(glob.glob(os.path.join(self.a.mails, "*.eml")), reverse=True):
            with open(path, encoding="utf-8") as f:
                message = email.message_from_string(f.read(), policy=email.policy.default)
            if address not in str(message.get("To", "")).lower():
                continue
            body = message.get_body(preferencelist=("plain", "html"))
            found = re.search(r"[?&]token=([^\s\"<&]+)", body.get_content() if body else "")
            if found:
                return urllib.parse.unquote(found.group(1))
        return None

    def activate(self, who, token):
        status, body = self.raw("POST", "/api/iam/auth/activate", {"token": token, "newPassword": PASSWORD})
        answer = json.loads(body or b"{}")
        if status != 200 or not answer.get("accessToken"):
            raise Refused("POST", "/api/iam/auth/activate (" + who + ")", status, body.decode())
        self.tokens[who] = (answer["accessToken"], time.time())

    def setting(self, key, value):
        answer = self.put("admin", "/api/cfg/settings/" + key, {"layer": "company", "scopeId": self.state["company"], "value": value, "reason": "rehearsal"})
        if isinstance(answer, dict) and answer.get("requestId"):
            self.post("admin2", f"/api/iam/maker-checker-requests/{answer['requestId']}/approve", {"reason": "agreed"})

    def approve(self, who, document_type, document):
        task = self.wait(f"the {document_type} task", lambda: self.sql(
            "select t.id from wf.workflow_tasks t join wf.workflow_instances i on i.id = t.instance_id "
            f"where i.document_type = '{document_type}' and i.document_id = '{document}' and t.status = 'pending' order by t.created_at desc limit 1"), 30)
        return self.post(who, f"/api/wf/tasks/{task}/approve", {"comment": "agreed"})

    # ---------------------------------------------------------------- payroll
    def run_month(self, period, payslips=True):
        run = self.post("payroll", "/api/hrm/pay-runs", {"payGroupId": self.state["group"], "payPeriodId": period})["id"]
        self.post("payroll", f"/api/hrm/pay-runs/{run}/calculate", {"acceptOpenItems": True})
        def calculated():
            summary = self.get("payroll", f"/api/hrm/pay-runs/{run}/summary")
            if summary.get("incomplete"):
                raise SystemExit("the calculation stopped for: " + json.dumps(summary["incomplete"])[:2000])
            return summary["status"] == "calculated"
        self.wait("the calculation", calculated, 240)
        checked = self.post("payroll", f"/api/hrm/pay-runs/{run}/validate")
        if not checked.get("passed"):
            raise SystemExit("validation did not pass: " + json.dumps(checked)[:3000])
        self.post("payroll", f"/api/hrm/pay-runs/{run}/review", {})
        self.approve("approver", "hrm.pay_run", run)
        self.post("payroll", f"/api/hrm/pay-runs/{run}/lock")
        if payslips:
            self.post("payroll", f"/api/hrm/pay-runs/{run}/payslips", {})
            people = int(self.sql(f"select count(*) from hrm.pay_results where pay_run_id = '{run}'"))
            self.wait("the payslips", lambda: int(self.sql(f"select count(*) from hrm.payslips p join hrm.pay_results r on r.id = p.result_id where r.pay_run_id = '{run}' and p.status = 'generated'")) == people, 600)
            # The notices go out in a job of their own: what people see is stable only after it.
            self.wait("the payslip notices", lambda: int(self.sql(f"select count(*) from hrm.payslip_deliveries d join hrm.payslips p on p.id = d.payslip_id where p.pay_run_id = '{run}'")) >= people, 300)
        return run

    def component(self, code, kind, order, version, one_time=False):
        return self.post("payroll", "/api/hrm/pay-components", {"companyId": self.state["company"], "code": code, "nameI18n": {"en": code.title(), "ur": "جزو " + code},
                         "kind": kind, "payslipOrder": order, "isRecurring": not one_time, "isOneTimeAllowed": one_time, "version": version})["id"]


def iso(d):
    return d.isoformat()


def month_start(d, back=0):
    y, m = d.year, d.month - back
    while m < 1:
        y, m = y - 1, m + 12
    return dt.date(y, m, 1)


def iban(rng):
    bban = "MEZN" + "".join(str(rng.randrange(10)) for _ in range(16))
    digits = "".join(c if c.isdigit() else str(ord(c) - 55) for c in bban + "PK00")
    return f"PK{98 - int(digits) % 97:02d}{bban}"


FIRST = ["Ayesha", "Bilal", "Farah", "Hamza", "Iqra", "Junaid", "Kiran", "Laiba", "Moiz", "Nida", "Omar", "Rabia", "Saad", "Tania", "Usman", "Zara"]
LAST = ["Rehearsal", "Testwala", "Sampleson", "Fictional", "Madeup", "Example"]


def fill(c):
    """Step by step; a step that is done is noted in the state file, so a run that stopped goes on where it was."""
    done = c.state.setdefault("done", [])
    for step in (sign_up, set_up, own_things, hire, attend, ask, first_month, second_month):
        if step.__name__ not in done:
            step(c)
            done.append(step.__name__)
            c.save()


def today_there():
    return dt.datetime.now(KARACHI).date()


def sign_up(c):
    c.activate("admin", c.a.admin_token)
    for who in PEOPLE:
        c.post("admin", "/api/iam/users", {"username": c.login(who), "email": c.login(who), "displayName": "Rehearsal " + who, "language": "en", "timeZone": "Asia/Karachi"})
    ids = dict(line.split("|") for line in c.sql("select split_part(email::text, '@', 1), id from iam.users where not is_system").splitlines())
    for who, roles in PEOPLE.items():
        for role in roles:
            c.sql("insert into iam.user_roles (id, user_id, role_id, reason, valid_from, created_at, created_by, updated_at, updated_by) "
                  f"select gen_random_uuid(), '{ids[who]}', r.id, 'rehearsal', current_date - 1, now(), u.id, now(), u.id from iam.roles r, iam.users u where r.code = '{role}' and u.is_system limit 1")
        c.post("admin", f"/api/iam/users/{ids[who]}/invitation")
    for who in PEOPLE:
        c.activate(who, c.wait("the invitation of " + who, lambda who=who: c.link(c.login(who)), 240))
    c.state["users"] = ids
    print(f"people: {len(PEOPLE) + 1} signed up from their e-mails")


def set_up(c):
    s, today = c.state, today_there()
    s["company"] = c.sql("select id from org.companies where not is_deleted order by created_at limit 1")
    s["branch"] = c.sql(f"select id from org.branches where company_id = '{s['company']}' order by created_at limit 1")
    c.setting("hrm.employment_events.approval_kinds", [])
    c.setting("hrm.pay.change_approval", False)
    c.setting("hrm.bank_accounts.requires_approval", False)
    unit_type = c.post("admin", "/api/org/org-unit-types", {"code": "TEAM", "nameI18n": {"en": "Team", "ur": "ٹیم"}, "levelHint": 1, "isActive": True})["id"]
    units = [c.post("admin", "/api/org/org-units", {"companyId": s["company"], "code": code, "nameI18n": {"en": name, "ur": ur}, "unitTypeId": unit_type, "isActive": True})["id"]
             for code, name, ur in (("OPS", "Operations", "آپریشنز"), ("FIN", "Finance", "مالیات"))]

    # Two whole months are paid on the old release, the third (the one before today's) on the new one.
    from_date = month_start(today, 26)
    group = c.post("payroll", "/api/hrm/pay-groups", {"companyId": s["company"], "code": "MONTHLY", "nameI18n": {"en": "Monthly staff", "ur": "ماہانہ عملہ"}, "frequency": "monthly", "taxYearStartMonth": 7})["id"]
    s["group"] = group
    tax_year = today.year if today.month >= 7 else today.year - 1
    for year in (tax_year - 1, tax_year, tax_year + 1):
        c.post("payroll", f"/api/hrm/pay-groups/{group}/periods/generate", {"taxYear": year})
    s["periods"] = [c.sql(f"select id from hrm.pay_periods where pay_group_id = '{group}' and start_date = '{iso(month_start(today, back))}'") for back in (3, 2, 1)]

    # Components, the Pakistan pack's income tax and EOBI (draft values of the pack: a rehearsal, not a check of the law).
    taxed = {"taxable": True, "basic": True, "eobi_salary": True}
    version = lambda method, flags=None, **more: {"validFrom": iso(from_date), "method": method, "proRataRule": more.pop("rule", "none"), "statutoryFlags": flags or {}, **more}
    basic = c.component("BASIC", "earning", 1, version("fixed", taxed, rule="calendar_days"))
    rent = c.component("HOUSE_RENT", "earning", 2, version("percent_of", {"taxable": True}, rule="calendar_days", baseComponentIds=[basic]))
    formula = c.component("ATTENDANCE_BONUS", "earning", 3, version("formula", {"taxable": True}, formula="if($paid_days >= 28, min(BASIC * 0.05, 5000), 0)"))
    tax = c.component("INCOME_TAX", "deduction", 8, version("manual", {"statutory": True, "income_tax": True}))
    overtime = c.component("SPECIAL", "earning", 4, version("manual", {"taxable": True}), one_time=True)
    s["special"] = overtime
    structure = c.post("payroll", "/api/hrm/salary-structures", {"companyId": s["company"], "code": "STAFF", "nameI18n": {"en": "Staff", "ur": "عملہ"}})["id"]
    c.put("payroll", f"/api/hrm/salary-structures/{structure}", {"rowVersion": 1, "components": {"validFrom": iso(from_date), "items": [
        {"componentId": basic, "evaluationOrder": 1, "isMandatory": True}, {"componentId": rent, "evaluationOrder": 2, "defaultPercent": 45, "isMandatory": False},
        {"componentId": formula, "evaluationOrder": 3, "isMandatory": False}, {"componentId": tax, "evaluationOrder": 8, "isMandatory": False}]}})
    s["basic"], s["structure"] = basic, structure
    everyone = [{"attribute": "employee_type", "operator": "in", "values": ["permanent"]}]

    def assign(kind, policy, start):
        c.post("hr", "/api/hrm/policy-assignment-sets/activate", {"companyId": s["company"], "policyType": kind, "effectiveFrom": iso(start), "basedOn": None,
               "assignments": [{"policyId": policy, "precedence": 1, "rule": {"conditions": everyone}}]})

    def policy(kind, code, parameters, start):
        made = c.post("hr", "/api/hrm/policies", {"companyId": s["company"], "policyType": kind, "code": code, "name": {"en": code.title(), "ur": "پالیسی"}, "parameters": parameters})
        draft = made["versions"][0]
        c.post("hr", f"/api/hrm/policy-versions/{draft['id']}/activate", {"effectiveFrom": iso(start), "rowVersion": draft["rowVersion"]})
        assign(kind, made["id"], start)
        return made["id"]

    # The pack's policies are in force from the day the pack was installed (R-962), its tables from July 2026: the rehearsal's payroll months are earlier, so
    # the customer keeps the pack's rule as a policy of its own from the start of the tax year.
    rule = json.loads(c.sql("select v.parameters from hrm.policies p join hrm.policy_versions v on v.policy_id = p.id where p.policy_type = 'tax_rule' and p.code = 'pk_salaried'"))
    first = month_start(today, 3)
    policy("tax_rule", "OWN_TAX_RULE", rule, dt.date(first.year if first.month >= 7 else first.year - 1, 7, 1))
    policy("attendance", "ATTENDANCE", {"lateGraceMinutes": 10, "earlyGraceMinutes": 10, "absentBelowMinutes": 240, "breakMode": "fixed", "breakMinutes": 60, "roundingMode": "none",
                                        "shiftWindowMinutes": 120, "weeklyOffWork": "record", "holidayWork": "record"}, from_date)
    leave_type = c.post("hr", "/api/hrm/leave-types", {"companyId": s["company"], "code": "ANNUAL", "nameI18n": {"en": "Annual leave", "ur": "سالانہ رخصت"}, "isPaid": True, "counting": "working_days",
                        "unit": "day", "requiresDocument": False, "isCompOff": False, "isUnpaidDeduction": False})["id"]
    s["leaveType"] = leave_type
    policy("leave", "LEAVE", {"types": [{"leaveType": "ANNUAL", "entitlement": {"model": "manual"}}]}, from_date)
    s["units"] = units
    s["shift"] = c.post("hr", "/api/hrm/shifts", {"companyId": s["company"], "code": "DAY", "nameI18n": {"en": "Day shift", "ur": "دن کی شفٹ"}, "shiftType": "fixed", "startTime": "09:00", "endTime": "17:00",
                   "crossesMidnight": False, "minFullDayMinutes": 1})["id"]
    print("set up: company, units, pay group, components, structure, tax rule of the pack, attendance and leave policies, shift")


def own_things(c):
    """What a customer makes in the tables the product fills too: an upgrade may bring those up to date, but not touch these rows."""
    held = lambda answer: c.post("admin2", f"/api/iam/maker-checker-requests/{answer['requestId']}/approve", {"reason": "agreed"}) if isinstance(answer, dict) and answer.get("requestId") else None
    held(c.post("admin", "/api/iam/roles", {"code": "rehearsal_helper", "name": {"en": "Branch helper", "ur": "شاخ معاون"}}))
    role = c.sql("select id from iam.roles where code = 'rehearsal_helper'")
    held(c.put("admin", f"/api/iam/roles/{role}/permissions", {"permissions": ["org.branches.read", "org.companies.read"], "reason": "rehearsal"}))
    held(c.put("admin", f"/api/iam/roles/{role}/field-policies", {"fields": [{"resource": "iam.users", "field": "email", "access": "masked"}], "reason": "rehearsal"}))
    options = c.sql("select id from cfg.option_lists where code = 'hrm.exit_reasons'")
    c.post("admin", f"/api/cfg/option-lists/{options}/items", {"code": "rehearsal_reason", "label": {"en": "Moved to the hills", "ur": "پہاڑوں میں منتقل"}, "isActive": True})
    event, subject, body = json.loads(c.sql("select json_build_array(event_code, subject, body) from ntf.templates where channel = 'email' and language = 'en' and status = 'active' order by event_code limit 1"))
    c.post("admin", "/api/ntf/text-templates", {"eventCode": event, "channel": "email", "language": "en", "subject": subject, "body": body + "\nRehearsal: the customer's own words."})
    layout = c.post("admin", "/api/doc/templates", {"code": "rehearsal_letter", "name": {"en": "Own letter", "ur": "اپنا خط"}, "kind": "letter", "entityType": "hrm.employee_letters", "companyId": None,
                    "language": "en", "outputFormat": "pdf", "body": "<p>{{ employee.full_name }}: the customer's own layout.</p>"})
    c.state["ownLayout"] = layout.get("id")
    for table, where in (("iam.roles", "source = 'tenant'"), ("cfg.option_list_items", "code = 'rehearsal_reason'"), ("ntf.templates", "body like '%own words.'"), ("doc.templates", "source = 'tenant'"),
                         ("iam.field_policies", f"role_id = '{role}'"), ("iam.role_permissions", f"role_id = '{role}'")):
        if c.sql(f"select count(*) from {table} where {where}") == "0":
            raise SystemExit(f"the customer's own row is not in {table}")
    print("the customer's own role with a field rule, list entry, message text and letter layout")


def hire(c):
    s, today, rng = c.state, today_there(), random.Random(76)
    group, structure, basic, leave_type, units, ids = s["group"], s["structure"], s["basic"], s["leaveType"], s["units"], s["users"]
    bank = c.sql("select id from ref.banks order by code limit 1")
    employments, manager = [], None
    for i in range(c.a.employees):
        gender = "female" if i % 2 == 0 else "male"
        body = {"person": {"firstName": FIRST[i % len(FIRST)], "lastName": f"{LAST[i % len(LAST)]} {i + 1}", "fatherOrSpouseName": "Fictional Parent", "nameLocal": "آزمائشی نام", "gender": gender,
                           "dateOfBirth": iso(dt.date(1980, 1, 1) + dt.timedelta(days=rng.randrange(7000))), "nationalityCode": "PK",
                           "identifiers": [{"kind": "cnic", "countryCode": "PK", "value": "".join(str(rng.randrange(1, 10)) for _ in range(13)), "expiryDate": "2034-05-01"}],
                           "contacts": [{"kind": "mobile", "value": f"0300-{1000000 + i}", "isPrimary": True}],
                           "addresses": [{"kind": "permanent", "address": {"line1": f"House {i + 1}, Test Street", "city": "Lahore"}, "validFrom": "2015-01-01"}]},
                "companyId": s["company"], "employeeType": "permanent", "joiningDate": iso(month_start(today, 20) + dt.timedelta(days=i % 20)),
                "assignment": {"orgUnitId": units[i % 2], "branchId": s["branch"], "title": "Officer" if i else "Head of Operations", "payGroupId": group, "managerEmploymentId": manager}}
        employment = c.post("hr", "/api/hrm/employments", body)["employment"]["id"]
        manager = manager or employment
        employments.append(employment)
        c.post("payroll", f"/api/hrm/employments/{employment}/compensation", {"structureId": structure, "validFrom": iso(month_start(today, 18)), "reasonCode": "initial_pay",
               "lines": [{"componentId": basic, "amount": 40000 + 7350 * i}]})
        c.post("hr", f"/api/hrm/employments/{employment}/bank-accounts", {"reason": "salary account", "duplicates": "review", "changes": [
            {"action": "add", "paymentMode": "bank_transfer", "bankId": bank, "accountTitle": f"Rehearsal account {i + 1}", "iban": iban(rng), "splitKind": "remainder", "priority": 1, "validFrom": iso(month_start(today, 18))}]})
        for year in sorted({month_start(today, 3).year, today.year}):
            c.post("hr", f"/api/hrm/employments/{employment}/leave-ledger", {"leaveTypeId": leave_type, "kind": "opening", "quantity": 14, "entryDate": iso(dt.date(year, 1, 1)), "reason": "Opening balance"})
    s["employments"] = employments
    for who, employment in (("manager", employments[0]), ("emp1", employments[1]), ("emp2", employments[2])):
        c.sql(f"update hrm.employments set user_ref = '{ids[who]}' where id = '{employment}'")
    print(f"employees: {len(employments)} hired, paid, with bank accounts and leave balances")


def attend(c):
    today = today_there()
    work_time(c, month_start(today, 3), month_start(today, 1))


def work_time(c, start, end):
    """Attendance of the first six people from the day until (not including) the other: roster, punches, the engine's day results."""
    s, rng = c.state, random.Random(str(start))
    timed, shift = s["employments"][:6], s["shift"]
    days = [start + dt.timedelta(days=n) for n in range((end - start).days)]
    roster = c.post("hr", "/api/hrm/rosters", {"companyId": s["company"], "name": f"Rehearsal roster {iso(start)}", "orgUnitId": s["units"][0], "periodStart": iso(days[0]), "periodEnd": iso(days[-1])})["id"]
    months = [[d for d in days if d.replace(day=1) == m] for m in sorted({d.replace(day=1) for d in days})]
    for month in months:
        c.put("hr", f"/api/hrm/rosters/{roster}/days", {"changes": [
            {"employmentId": e, "workDate": iso(d), "dayType": "weekly_off" if d.weekday() == 6 else "working", "shiftId": None if d.weekday() == 6 else shift, "reason": None}
            for e in timed for d in month]})
    c.post("hr", f"/api/hrm/rosters/{roster}/publish", {"rowVersion": int(c.sql(f"select row_version from hrm.rosters where id = '{roster}'"))})
    for n, employment in enumerate(timed):
        events = []
        for d in days:
            if d.weekday() == 6 or rng.random() < 0.03:
                continue
            at_in = dt.datetime(d.year, d.month, d.day, 9, 0, tzinfo=KARACHI) + dt.timedelta(minutes=rng.randrange(-5, 25))
            for at, way in ((at_in, "in"), (at_in + dt.timedelta(hours=8, minutes=rng.randrange(0, 15)), "out")):
                events.append({"employmentId": employment, "eventAt": at.isoformat(), "direction": way, "source": "hr_entry", "idempotencyKey": f"reh:{n}:{iso(d)}:{way}"})
        c.post("hr", "/api/hrm/attendance/events", {"events": events})
        for month in months:
            c.post("hr", f"/api/hrm/employments/{employment}/attendance-days/process", {"from": iso(month[0]), "to": iso(month[-1])})
    print(f"attendance: {len(days)} days of {len(timed)} people rostered, punched and worked out")


def ask(c):
    s, today = c.state, today_there()
    employments, leave_type = s["employments"], s["leaveType"]
    # Leave taken in the first month (asked by the employee, approved by the manager), and one request left waiting over the upgrade.
    first = month_start(today, 3) + dt.timedelta(days=(7 - month_start(today, 3).weekday()) % 7)
    taken = c.post("emp1", "/api/hrm/leave-requests", {"employmentId": employments[1], "leaveTypeId": leave_type, "startDate": iso(first), "endDate": iso(first + dt.timedelta(days=1)), "submit": True, "reason": "Family event"})["id"]
    c.approve("manager", "hrm.leave_request", taken)
    later = today if today.weekday() != 6 else today - dt.timedelta(days=1)  # this leave year still has the opening balance
    s["waitingLeave"] = c.post("emp2", "/api/hrm/leave-requests", {"employmentId": employments[2], "leaveTypeId": leave_type, "startDate": iso(later), "endDate": iso(later), "submit": True, "reason": "Personal"})["id"]

    # A letter in Urdu, issued with its number and PDF, and a one-time payment of the second month.
    letter = c.post("hr", "/api/hrm/letters", {"employmentId": employments[1], "letterType": "experience", "language": "ur"})
    c.post("hr", f"/api/hrm/letters/{letter['id']}/issue", {"rowVersion": letter["rowVersion"]})
    s["letter"] = letter["id"]
    c.post("payroll", "/api/hrm/pay-inputs", {"items": [{"employmentId": employments[1], "payPeriodId": s["periods"][1], "componentId": s["special"], "amount": 7500, "sourceType": "bonus"}]})


def first_month(c):
    s = c.state
    c.post("admin", "/api/cfg/readiness/hrm/go-live", {"companyId": s["company"]})
    s["runs"] = [c.run_month(s["periods"][0])]
    print("first payroll month locked, payslips made")


def second_month(c):
    s = c.state
    s["runs"].append(c.run_month(s["periods"][1]))
    print("second payroll month locked, payslips made")


def read(c):
    s = c.state
    slips = []
    for run in s["runs"]:
        for row in c.sql(f"select p.id, r.employment_id, r.gross, r.net from hrm.payslips p join hrm.pay_results r on r.id = p.result_id where r.pay_run_id = '{run}' order by r.employment_id").splitlines():
            slip, employment, gross, net = row.split("|")
            shown = c.get("payroll", f"/api/hrm/payslips/{slip}")
            pdf = c.call("payroll", "GET", f"/api/hrm/payslips/{slip}/file")
            slips.append({"payslip": slip, "employment": employment, "gross": gross, "net": net, "pdfSha256": hashlib.sha256(pdf).hexdigest(), "pdfBytes": len(pdf),
                          "shown": shown})
    own = c.get("emp1", "/api/hrm/my/payslips")
    out = {
        "payslips": slips,
        "ownPayslipsOfEmp1": len(own.get("items", own) if isinstance(own, dict) else own),
        "leaveBalanceOfEmp1": c.get("emp1", "/api/hrm/my/leave-balances"),
        "letter": c.get("hr", f"/api/hrm/letters/{s['letter']}"),
        "waitingLeaveStatus": c.get("emp2", f"/api/hrm/leave-requests/{s['waitingLeave']}")["status"],
        "whoIsEmp1": c.get("emp1", "/api/hrm/me/profile"),
        "attendanceOfEmp1": c.get("hr", f"/api/hrm/employments/{s['employments'][1]}/attendance-days?from={month_start(today_there(), 3)}&to={month_start(today_there(), 2) - dt.timedelta(days=1)}"),
    }
    with open(c.a.out, "w", encoding="utf-8") as f:
        json.dump(out, f, indent=1, ensure_ascii=False)
    print(f"read through the API: {len(slips)} payslips ({sum(float(x['net']) for x in slips):,.2f} net in all), emp1 sees {out['ownPayslipsOfEmp1']} of their own")
    s["keptToken"] = c.token("emp1")
    c.save()


def calls(c):
    token, count, wrong, start = c.state["keptToken"], 0, [], time.time()
    while not os.path.exists(c.a.until) and time.time() - start < 280:
        for path in ("/api/kernel/me", "/api/hrm/my/leave-balances", "/api/kernel/branding"):
            status, body = c.raw("GET", path, token=token)
            count += 1
            if status != 200:
                wrong.append(f"{path} answered {status}: {body[:200].decode('utf-8', 'replace')}")
        time.sleep(0.05)
    text = f"{count} calls in {time.time() - start:.0f} s, {len(wrong)} of them not answered as usual"
    with open(c.a.out, "w", encoding="utf-8") as f:
        f.write("\n".join([text, *wrong[:20]]) + "\n")
    print(text)
    return 1 if wrong or count < 50 else 0


def work(c):
    s = c.state
    today = today_there()
    c.approve("manager", "hrm.leave_request", s["waitingLeave"])
    print("the leave request that waited over the upgrade was approved by the manager")
    c.post("payroll", f"/api/hrm/employments/{s['employments'][3]}/compensation", {"structureId": s["structure"], "validFrom": iso(month_start(today, 1)), "reasonCode": "increment",
           "lines": [{"componentId": s["basic"], "amount": 99000}]})
    work_time(c, month_start(today, 1), month_start(today))
    s["runs"].append(c.run_month(s["periods"][2]))
    print("the next payroll month was calculated, approved and locked on the new release, payslips made")
    c.save()


def main():
    p = argparse.ArgumentParser()
    p.add_argument("action", choices=["fill", "read", "calls", "work"])
    for name in ("url", "host", "mails", "psql", "state", "admin-token", "out", "until"):
        p.add_argument("--" + name)
    p.add_argument("--employees", type=int, default=12)
    a = p.parse_args()
    c = Customer(a)
    try:
        return {"fill": fill, "read": read, "calls": calls, "work": work}[a.action](c) or 0
    except Refused as e:
        c.save()
        print("refused: " + str(e), file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
