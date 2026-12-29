// The what-if screen (slice S1.75a item 1; FR-HRM-PAY-36; GHR-06): choose a calculated run, add changes (a raise, a draft tax rule, contribution scheme or later table version, people who leave
// or join like an existing employee), and see what the run would pay, with the reasons. The server works it out from the run's stored snapshots and writes nothing: this screen only asks and
// shows. The answer is never saved except by the export button. Amounts are exact decimal strings from the server.
import { useState } from 'react';
import { useMutation, useQuery } from '@tanstack/react-query';
import { Plus, Trash2 } from 'lucide-react';
import { useDocumentTitle, EngineProvider, ExportButton, type EngineApi } from '@erp/engine';
import { Banner, Button, CheckboxField, EmptyState, ErrorPanel, PageHeader, ScrollRegion, SelectField, Skeleton, TextField, type Option } from '@erp/ui';
import { useLocaleSettings, useText } from '@erp/i18n';
import { ApiProblem, sendText } from '../../api/client';
import { contributionsApi, type VersionChoice } from '../../api/contributions';
import { offCycleApi } from '../../api/offcycle';
import { policiesApi } from '../../api/policies';
import { whatIfApi, type WhatIfAnswer } from '../../api/whatif';
import { useShell } from '../../shell/context';
import { todayIn } from '../hr/policies-model';
import { MOST_CHANGES, SCREEN_KINDS, canAsk, emptyDraft, problem, toChange, type Draft } from './whatif-model';
import { WhatIfResult } from './whatif-result';
import './whatif-messages';
import { byOffset } from '../../api/every-page';
import { useEmployeeLabels } from '../hr/employee-numbers';
import './contributions.css';

const CALCULATED = new Set(['calculated', 'validated', 'in_review', 'approved', 'locked', 'paid', 'posted', 'closed']);
const exportApi: EngineApi = { send: sendText };
const isDenied = (e: unknown) => e instanceof ApiProblem && (e.status === 403 || e.status === 404);

/** What is wrong with a change, in words, while it is being filled in. */
function Hint({ draft }: { draft: Draft }) {
  const { t } = useText();
  const issue = problem(draft);
  return issue === null ? null : <p role="note" className="erp-help">{t(issue)}</p>;
}

export default function WhatIfScreen() {
  const { t, server } = useText();
  const { can, activeCompany } = useShell();
  const { timeZone } = useLocaleSettings();
  useDocumentTitle(t('wif.title'));
  const company = activeCompany?.id ?? '';
  const [run, setRun] = useState('');
  const [drafts, setDrafts] = useState<Draft[]>([]);
  const [next, setNext] = useState(1);
  const runs = useQuery({ queryKey: ['hrm', 'whatif-runs'], queryFn: ({ signal }) => contributionsApi.runs(signal), retry: false, enabled: can('hrm.pay.simulate') });
  const people = useQuery({ queryKey: ['hrm', 'whatif-people', run], enabled: run !== '', retry: false, queryFn: ({ signal }) => byOffset((offset) => offCycleApi.results(run, offset, 500, '', signal), 500) });
  const labels = useEmployeeLabels((people.data ?? []).map((p) => p.employmentId), can('hrm.employments.read'));
  const versions = useQuery({
    queryKey: ['hrm', 'whatif-versions', company], enabled: company !== '' && can('hrm.policies.read'), retry: false,
    queryFn: async ({ signal }): Promise<VersionChoice[]> => {
      const policies = (await policiesApi.list(company)).filter((p) => (p.policyType === 'contribution_scheme' || p.policyType === 'tax_rule') && p.isActive);
      const views = await Promise.all(policies.map((p) => policiesApi.detail(p.id)));
      const drafted = views.flatMap((v) => v.versions.filter((x) => x.status === 'draft').map((x) => ({ id: x.id, kind: 'contribution_scheme' as const, code: v.code, label: `${v.code} v${x.version}` })));
      return [...drafted, ...(await contributionsApi.futureTables(todayIn(timeZone), signal))];
    },
  });
  const ask = useMutation<WhatIfAnswer>({ mutationFn: () => whatIfApi.simulate(run, drafts.map(toChange)) });

  if (!can('hrm.pay.simulate')) return <div className="erp-page"><PageHeader title={t('wif.title')} /><EmptyState title={t('wif.denied')} /></div>;
  if (runs.isPending) return <div className="erp-page"><PageHeader title={t('wif.title')} /><Skeleton lines={4} /><span className="erp-visually-hidden" role="status">{t('wif.loading')}</span></div>;
  if (runs.isError) return <div className="erp-page"><PageHeader title={t('wif.title')} /><ErrorPanel level={2} message={isDenied(runs.error) ? t('wif.denied') : t('wif.error')} /></div>;

  const runOptions: Option[] = runs.data.filter((r) => CALCULATED.has(r.status) && (r.companyId === undefined || r.companyId === company)).map((r) => ({ id: r.id, label: r.runNo }));
  const change = (key: number, patch: Partial<Draft>) => { setDrafts((all) => all.map((d) => (d.key === key ? { ...d, ...patch } : d))); ask.reset(); };
  const add = (kind: Draft['kind']) => { setDrafts((all) => [...all, emptyDraft(next, kind)]); setNext(next + 1); ask.reset(); };
  const refusal = (error: unknown): string => (error instanceof ApiProblem && error.status !== 0 ? server(error.errors[0] ?? error.key) ?? server(error.key) ?? t('wif.error') : t('wif.error'));
  const peopleOptions: Option[] = (people.data ?? []).map((p) => ({ id: p.employmentId, label: labels.get(p.employmentId) ?? p.employeeNo ?? t('engine.value.hidden') }));

  return (
    <div className="erp-page">
      <PageHeader title={t('wif.title')} description={t('wif.description')} />
      <Banner tone="info">{t('wif.nothingSaved')}</Banner>
      <form className="erp-stack" aria-label={t('wif.form')} onSubmit={(e) => { e.preventDefault(); if (canAsk(run, drafts)) ask.mutate(); }}>
        <SelectField label={t('wif.run')} options={[{ id: '', label: t('wif.run.choose') }, ...runOptions]} value={run} onChange={(v) => { setRun(v); setDrafts([]); ask.reset(); }} />
        {run !== '' && drafts.map((d, i) => (
          <fieldset key={d.key} className="erp-stack" aria-label={t('wif.change.n', { n: i + 1 })}>
            <legend>{t('wif.change.n', { n: i + 1 })} · {t(`wif.kind.${d.kind}`)}</legend>
            {d.kind === 'raise' && (
              <div className="erp-row erp-wrap">
                <TextField label={t('wif.raise.percent')} help={t('wif.raise.percent.help')} inputMode="text" value={d.percent} onChange={(v) => change(d.key, { percent: v })} />
                <TextField label={t('wif.raise.from')} help={t('wif.raise.from.help')} value={d.from} onChange={(v) => change(d.key, { from: v })} />
              </div>
            )}
            {d.kind === 'policy_version' && (
              versions.isPending ? <Skeleton lines={1} /> : (versions.data ?? []).length === 0 ? <p>{t('wif.version.none')}</p> : (
                <SelectField label={t('wif.version')} options={[{ id: '', label: t('wif.version.choose') }, ...(versions.data ?? []).map((v) => ({ id: v.id, label: v.kind === 'table' ? t('wif.version.table', { label: v.label }) : t('wif.version.scheme', { label: v.label }) }))]}
                  value={d.versionId} onChange={(v) => change(d.key, { versionId: v })} />
              )
            )}
            {d.kind === 'headcount' && (
              <div className="erp-stack">
                <fieldset className="erp-stack">
                  <legend>{t('wif.headcount.remove')}</legend>
                  {peopleOptions.length === 0 ? <p>{t('wif.headcount.noPeople')}</p> : (
                    <ScrollRegion label={t('wif.headcount.remove')}>
                      {peopleOptions.map((p) => (
                        <CheckboxField key={p.id} label={p.label} isSelected={d.remove.includes(p.id)} onChange={(on) => change(d.key, { remove: on ? [...d.remove, p.id] : d.remove.filter((x) => x !== p.id) })} />
                      ))}
                    </ScrollRegion>
                  )}
                </fieldset>
                <div className="erp-row erp-wrap">
                  <TextField label={t('wif.headcount.count')} help={t('wif.headcount.count.help')} inputMode="numeric" value={d.count} onChange={(v) => change(d.key, { count: v })} />
                  <SelectField label={t('wif.headcount.template')} options={[{ id: '', label: t('wif.headcount.template.choose') }, ...peopleOptions]} value={d.template} onChange={(v) => change(d.key, { template: v })} />
                </div>
              </div>
            )}
            <Hint draft={d} />
            <div className="erp-row"><Button variant="secondary" icon={<Trash2 size={16} aria-hidden="true" />} onPress={() => { setDrafts((all) => all.filter((x) => x.key !== d.key)); ask.reset(); }}>{t('wif.change.remove')}</Button></div>
          </fieldset>
        ))}
        {run !== '' && (
          <div className="erp-row erp-wrap">
            {SCREEN_KINDS.map((k) => (
              <Button key={k} variant="secondary" icon={<Plus size={16} aria-hidden="true" />} isDisabled={drafts.length >= MOST_CHANGES} onPress={() => add(k)}>{t(`wif.add.${k}`)}</Button>
            ))}
          </div>
        )}
        <div className="erp-row"><Button type="submit" variant="primary" isPending={ask.isPending} isDisabled={!canAsk(run, drafts)}>{t('wif.run.go')}</Button></div>
      </form>
      {run === '' && <EmptyState title={t('wif.choose')} />}
      {run !== '' && drafts.length === 0 && !ask.data && <EmptyState title={t('wif.addFirst')} />}
      {ask.isError && <ErrorPanel level={2} title={t('wif.error')} message={isDenied(ask.error) && !(ask.error instanceof ApiProblem && ask.error.errors.length > 0) ? t('wif.denied') : refusal(ask.error)} />}
      {ask.data && (
        <>
          {can('itg.exports.run') && (
            <div className="erp-row erp-wrap">
              <EngineProvider api={exportApi}>
                <ExportButton source="hrm.rpt_pay_whatif" title={t('wif.export.title')} companyId={company} query={{ runId: run, changes: JSON.stringify(drafts.map(toChange)) }}
                  columns={[
                    { field: 'employeeNo', label: t('wif.col.employee') }, { field: 'componentCode', label: t('wif.col.component') }, { field: 'before', label: t('wif.col.before') },
                    { field: 'after', label: t('wif.col.after') }, { field: 'difference', label: t('wif.col.difference') },
                  ]} />
              </EngineProvider>
            </div>
          )}
          <WhatIfResult data={ask.data} />
        </>
      )}
    </div>
  );
}
