// The benefits screen of HR and payroll (slice S1.44a Build item 3; FR-HRM-CMP-05, GHR-06, FR-XM-32): plans, who is enrolled with which dependants and premium, and the claims waiting for a decision.
// Every rule is the server's (eligibility, dependants, the premium component, nobody decides their own claim); this screen shows what it answered. A premium or an amount appears only for a person who may see pay data.
import { useMemo, useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { parseDate, type CalendarDate } from '@internationalized/date';
import { Banner, Button, CheckboxField, DateField, Dialog, EmptyState, ErrorPanel, PageHeader, ScrollRegion, SelectField, Skeleton, Tabs, TextField, useToast, type Option } from '@erp/ui';
import { useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { benefitsApi, CLAIM_STATUSES, PLAN_KINDS, type Claim, type Enrollment, type Plan } from '../../api/benefits';
import { companyName, useShell } from '../../shell/context';
import { EmploymentPicker } from '../hrm/performance-pickers';
import { planName, useRefusal, useShown } from './benefits-common';
import './runs.css';

const KEY = ['hrm', 'benefits'];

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

/** One list's loading, error and empty states in one place. */
function Listed<T>({ query, rows, empty, children }: { query: { isPending: boolean; isError: boolean; error: unknown; refetch: () => unknown }; rows: T[] | undefined; empty: string; children: (rows: T[]) => React.ReactNode }) {
  const { t } = useText();
  if (query.isPending) return <><Skeleton lines={4} /><span className="erp-visually-hidden" role="status">{t('ben.loading')}</span></>;
  if (query.isError || !rows) {
    const denied = query.error instanceof ApiProblem && query.error.status === 403;
    return <ErrorPanel message={denied ? t('ben.denied') : t('ben.error')} reference={query.error instanceof ApiProblem ? query.error.reference : null}
      action={denied ? undefined : <Button variant="secondary" onPress={() => { void query.refetch(); }}>{t('ben.retry')}</Button>} />;
  }
  return rows.length === 0 ? <EmptyState title={empty} /> : <>{children(rows)}</>;
}

function Plans({ companyId }: { companyId: string }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const toast = useToast();
  const queryClient = useQueryClient();
  const refusal = useRefusal();
  const shown = useShown();
  const [problem, setProblem] = useState<string | null>(null);
  const plans = useQuery({ queryKey: [...KEY, 'plans', companyId], queryFn: ({ signal }) => benefitsApi.plans(companyId, signal) });
  const switchPlan = useMutation({
    mutationFn: (p: Plan) => benefitsApi.switchPlan(p.id, !p.isActive),
    onSuccess: async () => { setProblem(null); toast.success(t('ben.plan.switched')); await queryClient.invalidateQueries({ queryKey: KEY }); },
    onError: (e) => setProblem(refusal(e)),
  });
  return (
    <div className="erp-stack">
      {writable && can('hrm.benefit_plans.create', companyId) && <div><NewPlan companyId={companyId} /></div>}
      {problem && <Banner tone="danger">{problem}</Banner>}
      <Listed query={plans} rows={plans.data?.plans} empty={t('ben.plans.empty')}>
        {(rows) => (
          <ScrollRegion label={t('ben.plans.table')}>
            <table className="erp-table erp-run-table">
              <caption className="erp-visually-hidden">{t('ben.plans.table')}</caption>
              <thead><tr><th scope="col">{t('ben.col.code')}</th><th scope="col">{t('ben.col.name')}</th><th scope="col">{t('ben.col.kind')}</th><th scope="col">{t('ben.col.provider')}</th><th scope="col">{t('ben.col.state')}</th><th scope="col"><span className="erp-visually-hidden">{t('ben.col.actions')}</span></th></tr></thead>
              <tbody>
                {rows.map((p) => (
                  <tr key={p.id}>
                    <th scope="row">{p.code}</th>
                    <td>{planName(p.name, p.code, shown.lang)}</td>
                    <td>{t(`ben.kind.${p.kind}` as MessageKey)}</td>
                    <td>{p.provider ?? ''}</td>
                    <td>{t(p.isActive ? 'ben.state.active' : 'ben.state.inactive')}</td>
                    <td>{writable && can('hrm.benefit_plans.update', companyId) && <Button variant="secondary" isPending={switchPlan.isPending} aria-label={`${t(p.isActive ? 'ben.plan.switchOff' : 'ben.plan.switchOn')} ${p.code}`} onPress={() => switchPlan.mutate(p)}>{t(p.isActive ? 'ben.plan.switchOff' : 'ben.plan.switchOn')}</Button>}</td>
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

function NewPlan({ companyId }: { companyId: string }) {
  const { t } = useText();
  const toast = useToast();
  const queryClient = useQueryClient();
  const refusal = useRefusal();
  const shown = useShown();
  const [code, setCode] = useState('');
  const [name, setName] = useState('');
  const [kind, setKind] = useState<string | null>('medical');
  const [provider, setProvider] = useState('');
  const [component, setComponent] = useState<string | null>(null);
  const [dependants, setDependants] = useState(true);
  const [max, setMax] = useState('');
  const [problem, setProblem] = useState<string | null>(null);
  const components = useQuery({ queryKey: [...KEY, 'components', companyId], queryFn: ({ signal }) => benefitsApi.components(companyId, signal) });
  const create = useMutation({
    mutationFn: () => benefitsApi.createPlan({ companyId, code: code.trim(), name: { [shown.lang]: name.trim() }, kind: kind ?? 'medical', provider: provider.trim() || null, employeePremiumComponentId: component,
      dependentsAllowed: dependants, maxDependents: dependants && max.trim() !== '' ? Number(max) : null }),
    onSuccess: async () => { toast.success(t('ben.plan.created')); await queryClient.invalidateQueries({ queryKey: KEY }); },
    onError: (e) => setProblem(refusal(e)),
  });
  const kinds: Option[] = PLAN_KINDS.map((k) => ({ id: k, label: t(`ben.kind.${k}` as MessageKey) }));
  return (
    <Dialog title={t('ben.plan.new')} trigger={<Button variant="primary">{t('ben.plan.new')}</Button>}
      actions={(close) => (
        <>
          <Button variant="secondary" onPress={close}>{t('ben.cancel')}</Button>
          <Button variant="primary" isPending={create.isPending} isDisabled={!code.trim() || !name.trim() || !kind} onPress={() => create.mutate(undefined, { onSuccess: close })}>{t('ben.plan.save')}</Button>
        </>
      )}>
      <TextField label={t('ben.plan.code')} value={code} onChange={setCode} isRequired />
      <TextField label={t('ben.plan.name')} value={name} onChange={setName} isRequired />
      <SelectField label={t('ben.plan.kind')} options={kinds} value={kind} onChange={setKind} />
      <TextField label={t('ben.plan.provider')} value={provider} onChange={setProvider} />
      <SelectField label={t('ben.plan.component')} options={(components.data?.items ?? []).map((c) => ({ id: c.id, label: c.code }))} value={component} onChange={setComponent} />
      <CheckboxField label={t('ben.plan.dependents')} isSelected={dependants} onChange={setDependants} />
      {dependants && <TextField label={t('ben.plan.max')} inputMode="numeric" value={max} onChange={setMax} />}
      <p className="erp-muted">{t('ben.plan.everyone')}</p>
      {problem && <Banner tone="danger">{problem}</Banner>}
    </Dialog>
  );
}

function Enrollments({ companyId }: { companyId: string }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const shown = useShown();
  const list = useQuery({ queryKey: [...KEY, 'enrollments', companyId], queryFn: ({ signal }) => benefitsApi.enrollments(companyId, signal) });
  return (
    <div className="erp-stack">
      {writable && can('hrm.benefit_enrollments.create', companyId) && <div><Enrol companyId={companyId} /></div>}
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
              <tbody>{rows.map((e) => <EnrolRow key={`${e.id}-${e.rowVersion}`} e={e} companyId={companyId} money={shown.money} day={shown.day} lang={shown.lang} />)}</tbody>
            </table>
          </ScrollRegion>
        )}
      </Listed>
    </div>
  );
}

function EnrolRow({ e, companyId, money, day, lang }: { e: Enrollment; companyId: string; money: (v: number | null | undefined, c: string | null | undefined) => string; day: (v: string | null) => string; lang: string }) {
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
      <td>{writable && e.validTo === null && can('hrm.benefit_enrollments.update', companyId) && <EndDialog e={e} label={label} />}</td>
    </tr>
  );
}

function EndDialog({ e, label }: { e: Enrollment; label: string }) {
  const { t } = useText();
  const toast = useToast();
  const queryClient = useQueryClient();
  const refusal = useRefusal();
  const [date, setDate] = useState<CalendarDate | null>(null);
  const [problem, setProblem] = useState<string | null>(null);
  const end = useMutation({
    mutationFn: () => benefitsApi.end(e.id, date?.toString() ?? ''),
    onSuccess: async () => { toast.success(t('ben.enrol.ended')); await queryClient.invalidateQueries({ queryKey: KEY }); },
    onError: (x) => setProblem(refusal(x)),
  });
  return (
    <Dialog title={`${t('ben.enrol.end')} ${label}`} trigger={<Button variant="secondary" aria-label={`${t('ben.enrol.end')} ${label}`}>{t('ben.enrol.end')}</Button>}
      actions={(close) => (
        <>
          <Button variant="secondary" onPress={close}>{t('ben.cancel')}</Button>
          <Button variant="primary" isPending={end.isPending} isDisabled={!date} onPress={() => end.mutate(undefined, { onSuccess: close })}>{t('ben.enrol.end')}</Button>
        </>
      )}>
      <DateField label={t('ben.enrol.endDate')} isRequired value={date} onChange={(v) => setDate(v ? parseDate(v.toString()) : null)} />
      {problem && <Banner tone="danger">{problem}</Banner>}
    </Dialog>
  );
}

function Enrol({ companyId }: { companyId: string }) {
  const { t } = useText();
  const toast = useToast();
  const queryClient = useQueryClient();
  const refusal = useRefusal();
  const shown = useShown();
  const [employee, setEmployee] = useState<Option | null>(null);
  const [plan, setPlan] = useState<string | null>(null);
  const [from, setFrom] = useState<CalendarDate | null>(null);
  const [level, setLevel] = useState('');
  const [premium, setPremium] = useState('');
  const [employer, setEmployer] = useState('');
  const [policy, setPolicy] = useState('');
  const [problem, setProblem] = useState<string | null>(null);
  const plans = useQuery({ queryKey: [...KEY, 'plans', companyId], queryFn: ({ signal }) => benefitsApi.plans(companyId, signal) });
  const number = (v: string) => (v.trim() === '' ? null : Number(v));
  const enrol = useMutation({
    mutationFn: () => benefitsApi.enrol({ planId: plan ?? '', employmentId: employee?.id ?? '', validFrom: from?.toString() ?? '', coverageLevel: level.trim() || null, employeePremium: number(premium), employerPremium: number(employer), policyNumber: policy.trim() || null }),
    onSuccess: async () => { toast.success(t('ben.enrol.done')); await queryClient.invalidateQueries({ queryKey: KEY }); },
    onError: (e) => setProblem(refusal(e)),
  });
  return (
    <Dialog title={t('ben.enrol.new')} trigger={<Button variant="primary">{t('ben.enrol.new')}</Button>}
      actions={(close) => (
        <>
          <Button variant="secondary" onPress={close}>{t('ben.cancel')}</Button>
          <Button variant="primary" isPending={enrol.isPending} isDisabled={!employee || !plan || !from} onPress={() => enrol.mutate(undefined, { onSuccess: close })}>{t('ben.enrol.save')}</Button>
        </>
      )}>
      <EmploymentPicker companyId={companyId} label={t('ben.enrol.employee')} isRequired value={employee} onChange={setEmployee} />
      <SelectField label={t('ben.enrol.plan')} options={(plans.data?.plans ?? []).filter((p) => p.isActive).map((p) => ({ id: p.id, label: planName(p.name, p.code, shown.lang), detail: p.code }))} value={plan} onChange={setPlan} />
      <DateField label={t('ben.enrol.from')} isRequired value={from} onChange={(v) => setFrom(v ? parseDate(v.toString()) : null)} />
      <TextField label={t('ben.enrol.level')} value={level} onChange={setLevel} />
      <TextField label={t('ben.enrol.premium')} inputMode="numeric" value={premium} onChange={setPremium} />
      <TextField label={t('ben.enrol.employer')} inputMode="numeric" value={employer} onChange={setEmployer} />
      <TextField label={t('ben.enrol.policy')} value={policy} onChange={setPolicy} />
      <p className="erp-muted">{t('ben.enrol.dependantsNote')}</p>
      {problem && <Banner tone="danger">{problem}</Banner>}
    </Dialog>
  );
}

function Claims({ companyId }: { companyId: string }) {
  const { t } = useText();
  const shown = useShown();
  const [status, setStatus] = useState<string | null>(null);
  const list = useQuery({ queryKey: [...KEY, 'claims', companyId, status], queryFn: ({ signal }) => benefitsApi.claims(companyId, status, signal) });
  return (
    <div className="erp-stack">
      <SelectField label={t('ben.claims.filter')} options={[{ id: '', label: t('ben.claims.all') }, ...CLAIM_STATUSES.map((s) => ({ id: s, label: t(`ben.status.${s}` as MessageKey) }))]} value={status ?? ''} onChange={(id) => setStatus(id || null)} />
      <Listed query={list} rows={list.data?.claims} empty={t('ben.claims.empty')}>
        {(rows) => (
          <ScrollRegion label={t('ben.claims.table')}>
            <table className="erp-table erp-run-table">
              <caption className="erp-visually-hidden">{t('ben.claims.table')}</caption>
              <thead>
                <tr>
                  <th scope="col">{t('ben.col.employee')}</th><th scope="col">{t('ben.col.plan')}</th><th scope="col">{t('ben.col.date')}</th><th scope="col">{t('ben.col.patient')}</th><th scope="col">{t('ben.col.claimed')}</th>
                  <th scope="col">{t('ben.col.approved')}</th><th scope="col">{t('ben.col.claimStatus')}</th><th scope="col"><span className="erp-visually-hidden">{t('ben.col.actions')}</span></th>
                </tr>
              </thead>
              <tbody>{rows.map((c) => <ClaimRow key={`${c.id}-${c.rowVersion}`} c={c} companyId={companyId} shown={shown} />)}</tbody>
            </table>
          </ScrollRegion>
        )}
      </Listed>
    </div>
  );
}

function ClaimRow({ c, companyId, shown }: { c: Claim; companyId: string; shown: ReturnType<typeof useShown> }) {
  const { t } = useText();
  const toast = useToast();
  const queryClient = useQueryClient();
  const { can, writable } = useShell();
  const refusal = useRefusal();
  const [amount, setAmount] = useState(c.amountClaimed === undefined ? '' : String(c.amountClaimed));
  const [problem, setProblem] = useState<string | null>(null);
  const label = c.employeeNo ?? c.employmentId ?? c.id;
  const done = async (text: MessageKey) => { setProblem(null); toast.success(t(text)); await queryClient.invalidateQueries({ queryKey: KEY }); };
  const decide = useMutation({ mutationFn: (d: 'approve' | 'reject') => benefitsApi.decide(c.id, d, d === 'approve' ? Number(amount) : null), onSuccess: () => done('ben.claim.decided'), onError: (e) => setProblem(refusal(e)) });
  const paid = useMutation({ mutationFn: () => benefitsApi.paid(c.id), onSuccess: () => done('ben.claim.markedPaid'), onError: (e) => setProblem(refusal(e)) });
  const mayDecide = writable && c.status === 'submitted' && can('hrm.benefit_claims.decide', companyId);
  const mayPay = writable && c.status === 'approved' && can('hrm.benefit_claims.update', companyId);
  return (
    <tr>
      <th scope="row">{label}{c.name ? <span className="erp-muted"> · {c.name}</span> : null}</th>
      <td>{planName(c.planName, c.planCode, shown.lang)}</td>
      <td>{shown.day(c.claimDate)}</td>
      <td>{c.patientRelationId ? (c.patient ?? '') : t('ben.claim.self')}</td>
      <td>{c.amountClaimed === undefined ? t('ben.hidden') : shown.money(c.amountClaimed, c.currencyCode)}</td>
      <td>{mayDecide && c.amountClaimed !== undefined
        ? <TextField label={t('ben.claim.amount')} inputMode="numeric" value={amount} onChange={setAmount} />
        : c.amountApproved === undefined ? t('ben.hidden') : shown.money(c.amountApproved, c.currencyCode)}</td>
      <td>{t(`ben.status.${c.status}` as MessageKey)}</td>
      <td>
        <div className="erp-row">
          {mayDecide && <Button variant="primary" isPending={decide.isPending} isDisabled={amount.trim() === ''} aria-label={`${t('ben.claim.approve')} ${label}`} onPress={() => decide.mutate('approve')}>{t('ben.claim.approve')}</Button>}
          {mayDecide && <Button variant="secondary" isPending={decide.isPending} aria-label={`${t('ben.claim.reject')} ${label}`} onPress={() => decide.mutate('reject')}>{t('ben.claim.reject')}</Button>}
          {mayPay && <Button variant="primary" isPending={paid.isPending} aria-label={`${t('ben.claim.paid')} ${label}`} onPress={() => paid.mutate()}>{t('ben.claim.paid')}</Button>}
        </div>
        {problem && <Banner tone="danger">{problem}</Banner>}
      </td>
    </tr>
  );
}
