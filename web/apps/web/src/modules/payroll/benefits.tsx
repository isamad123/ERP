// The benefits screen of HR and payroll (slice S1.44a Build item 3; FR-HRM-CMP-05, GHR-06, FR-XM-32): plans, who is enrolled with which dependants and premium, and the claims waiting for a decision.
// Every rule is the server's (eligibility, dependants, the premium component, nobody decides their own claim); this screen shows what it answered. A premium or an amount appears only for a person who may see pay data.
import { lazy, Suspense, useMemo, useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { parseDate, type CalendarDate } from '@internationalized/date';
import { Banner, Button, CheckboxField, DateField, Dialog, ErrorPanel, PageHeader, ScrollRegion, SelectField, Tabs, TextField, useToast, type Option } from '@erp/ui';
import { useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { benefitsApi, type Dependant, type EnrolChange, type Enrollment, type Plan } from '../../api/benefits';
import { employeesApi } from '../../api/employees';
import { companyName, useShell } from '../../shell/context';
import { EmploymentPicker } from '../hrm/performance-pickers';
import { Claims } from './benefits-claims';
import { KEY, Listed, planName, useBenefitChange, useShown } from './benefits-common';
import { decimalText, isDay } from './salary-model';
import { ChangeDialog, DayField } from './salary-parts';
import './runs.css';

const PlanDialog = lazy(() => import('./benefits-plan').then((m) => ({ default: m.PlanDialog })));

export default function BenefitsScreen() {
  const { t } = useText();
  const { me, can, activeCompany } = useShell();
  const readable = useMemo(() => me.companies.filter((c) => can('hrm.benefit_plans.read', c.id) || can('hrm.benefit_enrollments.read', c.id)), [me.companies, can]);
  const [picked, setPicked] = useState<string | null>(null);
  const companyId = picked ?? readable.find((c) => c.id === activeCompany?.id)?.id ?? readable.find((c) => c.id === me.defaultCompanyId)?.id ?? readable[0]?.id ?? null;
  const { locale } = useLocaleSettings();
  if (!companyId) return <div className="erp-page"><PageHeader title={t('ben.title')} /><ErrorPanel level={1} message={t('ben.denied')} /></div>;
  const tabs = [
    ...(can('hrm.benefit_plans.read', companyId) ? [{ id: 'plans', title: t('ben.tab.plans'), content: <Plans companyId={companyId} /> }] : []),
    ...(can('hrm.benefit_enrollments.read', companyId) ? [{ id: 'enrollments', title: t('ben.tab.enrollments'), content: <Enrollments companyId={companyId} /> }] : []),
    ...(can('hrm.benefit_claims.read', companyId) ? [{ id: 'claims', title: t('ben.tab.claims'), content: <Claims companyId={companyId} /> }] : []),
  ];
  return (
    <div className="erp-page erp-stack">
      <PageHeader title={t('ben.title')} description={t('ben.description')} />
      {readable.length > 1 && <SelectField label={t('ben.company')} options={readable.map((c) => ({ id: c.id, label: companyName(c, locale), detail: c.code }))} value={companyId} onChange={setPicked} />}
      <Tabs label={t('ben.tabs')} tabs={tabs} />
    </div>
  );
}

function Plans({ companyId }: { companyId: string }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const toast = useToast();
  const queryClient = useQueryClient();
  const shown = useShown();
  const [editing, setEditing] = useState<Plan | 'new' | null>(null);
  const change = useBenefitChange();
  const plans = useQuery({ queryKey: [...KEY, 'plans', companyId], queryFn: ({ signal }) => benefitsApi.plans(companyId, signal) });
  const switchPlan = (p: Plan) => { void change.run(() => benefitsApi.switchPlan(p.id, !p.isActive), async () => { toast.success(t('ben.plan.switched')); await queryClient.invalidateQueries({ queryKey: KEY }); }); };
  return (
    <div className="erp-stack">
      {writable && can('hrm.benefit_plans.create', companyId) && <div><Button variant="primary" onPress={() => setEditing('new')}>{t('ben.plan.new')}</Button></div>}
      {editing && plans.data && <Suspense fallback={null}><PlanDialog companyId={companyId} plan={editing === 'new' ? null : editing} choices={plans.data} onClose={() => setEditing(null)}
        onDone={async () => { toast.success(t(editing === 'new' ? 'ben.plan.created' : 'ben.plan.switched')); setEditing(null); await queryClient.invalidateQueries({ queryKey: KEY }); }} /></Suspense>}
      {change.problem && <Banner tone="danger">{change.problem}</Banner>}
      <Listed query={plans} rows={plans.data?.plans} empty={t('ben.plans.empty')}>
        {(rows) => (
          <ScrollRegion label={t('ben.plans.table')}>
            <table className="erp-table erp-run-table">
              <caption className="erp-visually-hidden">{t('ben.plans.table')}</caption>
              <thead><tr><th scope="col">{t('ben.col.code')}</th><th scope="col">{t('ben.col.name')}</th><th scope="col">{t('ben.col.kind')}</th><th scope="col">{t('ben.col.provider')}</th><th scope="col">{t('ben.col.state')}</th><th scope="col">{t('ben.col.paidVia')}</th><th scope="col"><span className="erp-visually-hidden">{t('ben.col.actions')}</span></th></tr></thead>
              <tbody>
                {rows.map((p) => (
                  <tr key={p.id}>
                    <th scope="row">{p.code}</th>
                    <td>{planName(p.name, p.code, shown.lang)}</td>
                    <td>{t(`ben.kind.${p.kind}` as MessageKey)}</td>
                    <td>{p.provider ?? ''}</td>
                    <td>{t(p.isActive ? 'ben.state.active' : 'ben.state.inactive')}</td>
                    <td>{t(`ben.via.${p.claimsPaidVia ?? 'outside'}` as MessageKey)}</td>
                    <td>{writable && can('hrm.benefit_plans.update', companyId) && <div className="erp-row"><Button variant="secondary" aria-label={t('ben.plan.changeOf', { plan: p.code })} onPress={() => setEditing(p)}>{t('ben.edit')}</Button><Button variant="secondary" isPending={change.busy} aria-label={`${t(p.isActive ? 'ben.plan.switchOff' : 'ben.plan.switchOn')} ${p.code}`} onPress={() => switchPlan(p)}>{t(p.isActive ? 'ben.plan.switchOff' : 'ben.plan.switchOn')}</Button></div>}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </ScrollRegion>
        )}
      </Listed>
    </div>
  );
}

function Enrollments({ companyId }: { companyId: string }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const shown = useShown();
  const [open, setOpen] = useState<Enrollment | 'new' | null>(null);
  const [ending, setEnding] = useState<Enrollment | null>(null);
  const list = useQuery({ queryKey: [...KEY, 'enrollments', companyId], queryFn: ({ signal }) => benefitsApi.enrollments(companyId, signal) });
  return (
    <div className="erp-stack">
      {writable && can('hrm.benefit_enrollments.create', companyId) && <div><Button variant="primary" onPress={() => setOpen('new')}>{t('ben.enrol.new')}</Button></div>}
      {open && <EnrolDialog companyId={companyId} change={open === 'new' ? null : open} onClose={() => setOpen(null)} />}
      {ending && <EndDialog e={ending} label={ending.employeeNo ?? ending.employmentId} onClose={() => setEnding(null)} />}
      <Listed query={list} rows={list.data?.enrollments} empty={t('ben.enrol.empty')}>
        {(rows) => (
          <ScrollRegion label={t('ben.enrol.table')}>
            <table className="erp-table erp-run-table">
              <caption className="erp-visually-hidden">{t('ben.enrol.table')}</caption>
              <thead>
                <tr>
                  <th scope="col">{t('ben.col.employee')}</th><th scope="col">{t('ben.col.plan')}</th><th scope="col">{t('ben.col.from')}</th><th scope="col">{t('ben.col.to')}</th><th scope="col">{t('ben.col.level')}</th>
                  <th scope="col">{t('ben.col.dependants')}</th><th scope="col">{t('ben.col.premium')}</th><th scope="col">{t('ben.col.employer')}</th><th scope="col"><span className="erp-visually-hidden">{t('ben.col.actions')}</span></th>
                </tr>
              </thead>
              <tbody>{rows.map((e) => <EnrolRow key={e.id} e={e} companyId={companyId} onChange={() => setOpen(e)} onEnd={() => setEnding(e)} money={shown.money} day={shown.day} lang={shown.lang} />)}</tbody>
            </table>
          </ScrollRegion>
        )}
      </Listed>
    </div>
  );
}

function EnrolRow({ e, companyId, onChange, onEnd, money, day, lang }: { e: Enrollment; companyId: string; onChange: () => void; onEnd: () => void; money: (v: number | string | null | undefined, c: string | null | undefined) => string; day: (v: string | null) => string; lang: string }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const label = e.employeeNo ?? e.employmentId;
  return (
    <tr>
      <th scope="row">{label}{e.name ? <span className="erp-muted"> · {e.name}</span> : null}</th>
      <td>{planName(e.planName, e.planCode, lang)}</td>
      <td>{day(e.validFrom)}</td>
      <td>{day(e.validTo)}</td>
      <td>{e.coverageLevel ?? ''}</td>
      <td>{e.covered.map((d) => d.name ?? d.relation ?? '').filter(Boolean).join(', ') || e.covered.length}</td>
      <td>{e.employeePremium === undefined ? t('ben.hidden') : money(e.employeePremium, e.currencyCode)}</td>
      <td>{e.employerPremium === undefined ? t('ben.hidden') : money(e.employerPremium, e.currencyCode)}</td>
      <td>
        <div className="erp-row">
          {writable && e.validTo === null && can('hrm.benefit_enrollments.create', companyId) && <Button variant="secondary" aria-label={t('ben.edit.of', { who: label })} onPress={onChange}>{t('ben.edit')}</Button>}
          {writable && e.validTo === null && can('hrm.benefit_enrollments.update', companyId) && <Button variant="secondary" aria-label={`${t('ben.enrol.end')} ${label}`} onPress={onEnd}>{t('ben.enrol.end')}</Button>}
        </div>
      </td>
    </tr>
  );
}

function EndDialog({ e, label, onClose }: { e: Enrollment; label: string; onClose: () => void }) {
  const { t } = useText();
  const toast = useToast();
  const queryClient = useQueryClient();
  const change = useBenefitChange();
  const [date, setDate] = useState<CalendarDate | null>(null);
  const end = () => { void change.run(() => benefitsApi.end(e.id, date?.toString() ?? ''), async () => { toast.success(t('ben.enrol.ended')); onClose(); await queryClient.invalidateQueries({ queryKey: KEY }); }); };
  return (
    <Dialog title={`${t('ben.enrol.end')} ${label}`} isOpen onOpenChange={(open) => { if (!open && !change.busy) onClose(); }}
      actions={() => (
        <>
          <Button variant="secondary" isDisabled={change.busy} onPress={onClose}>{t('ben.cancel')}</Button>
          <Button variant="primary" isPending={change.busy} isDisabled={!date} onPress={end}>{t('ben.enrol.end')}</Button>
        </>
      )}>
      <DateField label={t('ben.enrol.endDate')} isRequired value={date} onChange={(v) => setDate(v ? parseDate(v.toString()) : null)} />
      {change.problem && <Banner tone="danger">{change.problem}</Banner>}
    </Dialog>
  );
}

/** Who is covered: the employee's dependants in the family records, for whoever may read them; otherwise those covered now, who can still be left out. The server checks that each is a dependant. */
function Covered({ employmentId, now, value, onChange }: { employmentId: string; now: Dependant[]; value: string[]; onChange: (ids: string[]) => void }) {
  const { t } = useText();
  const { can } = useShell();
  const family = useQuery({
    queryKey: [...KEY, 'family', employmentId], enabled: employmentId !== '' && can('hrm.person_relations.read'), gcTime: 0, retry: false,
    queryFn: async () => (await employeesApi.relations((await employeesApi.employment(employmentId)).personId)).items.filter((r) => r.isDependent),
  });
  const people = new Map([...now.map((d) => [d.id, d.name ?? d.relation ?? t('ben.edit.unnamed')] as const), ...(family.data ?? []).map((r) => [r.id, r.fullName] as const)]);
  if (employmentId === '') return null;
  const denied = !can('hrm.person_relations.read') || (family.error instanceof ApiProblem && (family.error.status === 403 || family.error.status === 404));
  const unread = family.isError && !denied; // a line that is down is no missing right (R-3095)
  return (
    <fieldset className="erp-fieldset"><legend className="erp-label">{t('ben.edit.covered')}</legend>
      {unread && <Banner tone="warning" action={<div><Button variant="secondary" isPending={family.isFetching} onPress={() => { void family.refetch(); }}>{t('ben.retry')}</Button></div>}>{t('ben.edit.familyUnread')}</Banner>}
      {people.size === 0 ? (!unread && !family.isFetching && <p className="erp-muted">{t(denied ? 'ben.edit.familyHidden' : 'ben.edit.noFamily')}</p>)
        : [...people].map(([id, name]) => <CheckboxField key={id} label={name} isSelected={value.includes(id)} onChange={(on) => onChange(on ? [...value, id] : value.filter((x) => x !== id))} />)}
    </fieldset>
  );
}

/**
 * An enrolment, or a change of one from a day (S1.97, R-2945): the server ends the enrolment in force on that day and starts the changed one. Only what was changed is sent; a premium the person may not
 * see is not offered and stays, and one that is set cannot be emptied (0 takes it away).
 */
function EnrolDialog({ companyId, change, onClose }: { companyId: string; change: Enrollment | null; onClose: () => void }) {
  const { t } = useText();
  const toast = useToast();
  const queryClient = useQueryClient();
  const shown = useShown();
  const [employee, setEmployee] = useState<Option | null>(null);
  const [plan, setPlan] = useState<string | null>(null);
  const before = { level: change?.coverageLevel ?? '', premium: change?.employeePremium ?? '', employer: change?.employerPremium ?? '', policy: change?.policyNumber ?? '' };
  const [v, setV] = useState({ ...before, from: '' });
  const nowCovered = change?.coveredRelationIds ?? change?.covered.map((d) => d.id) ?? [];
  const [covered, setCovered] = useState<string[]>(nowCovered);
  const [tried, setTried] = useState(false);
  const set = (part: Partial<typeof v>) => setV({ ...v, ...part });
  const plans = useQuery({ queryKey: [...KEY, 'plans', companyId], queryFn: ({ signal }) => benefitsApi.plans(companyId, signal), enabled: !change });
  const amounts = [['premium', 'ben.enrol.premium', change?.employeePremium], ['employer', 'ben.enrol.employer', change?.employerPremium]] as const;
  const wrong = (k: 'premium' | 'employer') => (v[k].trim() !== '' && decimalText(v[k]) === null ? t('sal.need.number') : change && before[k] !== '' && v[k].trim() === '' ? t('ben.edit.zero') : null);
  const cleared = (k: 'level' | 'policy') => change !== null && before[k] !== '' && v[k].trim() === '';
  const sameCovered = covered.length === nowCovered.length && covered.every((id) => nowCovered.includes(id));
  const amount = (k: 'premium' | 'employer') => { const typed = decimalText(v[k]); return typed !== null && typed !== before[k] ? typed : undefined; };
  const changed = () => ({
    validFrom: v.from, ...(v.level.trim() !== before.level ? { coverageLevel: v.level.trim() } : {}), ...(v.policy.trim() !== before.policy ? { policyNumber: v.policy.trim() } : {}),
    ...(amount('premium') !== undefined ? { employeePremium: amount('premium') } : {}), ...(amount('employer') !== undefined ? { employerPremium: amount('employer') } : {}), ...(sameCovered ? {} : { coveredRelationIds: covered }),
  }) as EnrolChange;
  const nothing = change !== null && Object.keys(changed()).length === 1; // only the day: a change nobody made has no place in the history (R-3090)
  const who = change ? (change.employeeNo ?? change.employmentId) : '';
  return (
    <ChangeDialog title={change ? t('ben.edit.of', { who }) : t('ben.enrol.new')} action={t(change ? 'ben.edit.save' : 'ben.enrol.save')} reload={KEY} onClose={onClose} {...(change ? { help: t('ben.edit.help') } : {})}
      ready={() => { setTried(true); return !nothing && (change !== null || (employee !== null && plan !== null)) && isDay(v.from) && !wrong('premium') && !wrong('employer') && !cleared('level') && !cleared('policy'); }}
      send={() => (change ? benefitsApi.change(change.id, changed()) : benefitsApi.enrol({
        planId: plan ?? '', employmentId: employee?.id ?? '', validFrom: v.from, coverageLevel: v.level.trim() || null, employeePremium: decimalText(v.premium), employerPremium: decimalText(v.employer), policyNumber: v.policy.trim() || null, coveredRelationIds: covered,
      }))}
      onDone={async () => { toast.success(t(change ? 'ben.edit.done' : 'ben.enrol.done')); onClose(); await queryClient.invalidateQueries({ queryKey: KEY }); }}>
      {!change && <EmploymentPicker companyId={companyId} label={t('ben.enrol.employee')} isRequired value={employee} onChange={(e) => { setEmployee(e); setCovered([]); }} error={tried && employee === null ? t('sal.need.choice') : null} />}
      {!change && <SelectField label={t('ben.enrol.plan')} isRequired options={(plans.data?.plans ?? []).filter((p) => p.isActive).map((p) => ({ id: p.id, label: planName(p.name, p.code, shown.lang), detail: p.code }))} value={plan} onChange={setPlan} error={tried && plan === null ? t('sal.need.choice') : null} />}
      <DayField label={t(change ? 'ben.edit.from' : 'ben.enrol.from')} value={v.from} onChange={(from) => set({ from })} error={tried && !isDay(v.from) ? t('sal.need.date') : null} />
      <TextField label={t('ben.enrol.level')} value={v.level} onChange={(level) => set({ level })} error={cleared('level') ? t('ben.edit.kept') : null} />
      {amounts.map(([k, label, now]) => (change === null || now !== undefined) && <TextField key={k} label={t(label)} autoComplete="off" maxLength={24} value={v[k]} onChange={(x) => set({ [k]: x })} error={wrong(k)} />)}
      <TextField label={t('ben.enrol.policy')} value={v.policy} onChange={(policy) => set({ policy })} error={cleared('policy') ? t('ben.edit.kept') : null} />
      {tried && nothing && <Banner tone="info">{t('ans.nothing')}</Banner>}
      <Covered employmentId={change?.employmentId ?? employee?.id ?? ''} now={change?.covered ?? []} value={covered} onChange={setCovered} />
    </ChangeDialog>
  );
}
