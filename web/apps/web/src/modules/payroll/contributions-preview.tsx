// The impact preview of new contribution versions (slice S1.37 Build item 10; GHR-08, FR-HRM-PAY-21): a calculated run is worked out again by the server from its stored snapshots with a draft
// of a contribution scheme or a later table version put in place of what was frozen. The answer is old and new amounts per component and employee; nothing is saved. Every figure is the server's.
import { useState } from 'react';
import { useMutation, useQuery } from '@tanstack/react-query';
import { Banner, Button, CheckboxField, EmptyState, ErrorPanel, ScrollRegion, SelectField, Skeleton, type Option } from '@erp/ui';
import { useLocaleSettings, useText } from '@erp/i18n';
import { contributionsApi, type PreviewAnswer, type VersionChoice } from '../../api/contributions';
import { policiesApi } from '../../api/policies';
import { useShell } from '../../shell/context';
import { todayIn } from '../hr/policies-model';
import { isDenied, useAmount, useRefusal } from './contributions-support';

const CALCULATED = new Set(['calculated', 'validated', 'in_review', 'approved', 'locked', 'paid', 'posted', 'closed']);

export default function PreviewTab() {
  const { t } = useText();
  const refusal = useRefusal();
  const { activeCompany } = useShell();
  const { timeZone } = useLocaleSettings();
  const [run, setRun] = useState('');
  const [chosen, setChosen] = useState<string[]>([]);
  const company = activeCompany?.id ?? '';
  const runs = useQuery({ queryKey: ['hrm', 'contribution-runs'], queryFn: ({ signal }) => contributionsApi.runs(signal), retry: false });
  const versions = useQuery({
    queryKey: ['hrm', 'contribution-versions', company], enabled: company !== '', retry: false,
    queryFn: async ({ signal }): Promise<VersionChoice[]> => {
      const policies = (await policiesApi.list(company)).filter((p) => p.policyType === 'contribution_scheme' && p.isActive);
      const views = await Promise.all(policies.map((p) => policiesApi.detail(p.id)));
      const drafts = views.flatMap((v) => v.versions.filter((x) => x.status === 'draft').map((x) => ({ id: x.id, kind: 'contribution_scheme' as const, code: v.code, label: `${v.code} v${x.version}` })));
      return [...drafts, ...(await contributionsApi.futureTables(todayIn(timeZone), signal))];
    },
  });
  const preview = useMutation({ mutationFn: () => contributionsApi.preview(run, chosen) });
  if (runs.isPending || (company !== '' && versions.isPending)) return <div className="erp-stack"><Skeleton lines={4} /><span className="erp-visually-hidden" role="status">{t('pay.contrib.loading')}</span></div>;
  const failed = runs.error ?? versions.error;
  if (failed) return <ErrorPanel level={2} message={isDenied(failed) ? t('pay.contrib.denied') : refusal(failed)} />;
  // Only runs of the company whose versions are offered (review S1.37b finding 7).
  const options: Option[] = (runs.data ?? []).filter((r) => CALCULATED.has(r.status) && (r.companyId === undefined || r.companyId === company)).map((r) => ({ id: r.id, label: r.runNo }));
  const choices = versions.data ?? [];
  const toggle = (id: string, on: boolean) => setChosen((list) => (on ? [...list, id] : list.filter((x) => x !== id)));
  return (
    <div className="erp-stack">
      <p>{t('pay.contrib.preview.intro')}</p>
      <form className="erp-stack" aria-label={t('pay.contrib.tab.preview')} onSubmit={(e) => { e.preventDefault(); if (run && chosen.length > 0) preview.mutate(); }}>
        <SelectField label={t('pay.contrib.run')} options={[{ id: '', label: t('pay.contrib.run.choose') }, ...options]} value={run} onChange={setRun} />
        <fieldset className="erp-stack">
          <legend>{t('pay.contrib.preview.versions')}</legend>
          {choices.length === 0 ? <p>{t('pay.contrib.preview.noVersions')}</p> : choices.map((c) => (
            <CheckboxField key={c.id} label={c.kind === 'table' ? t('pay.contrib.preview.table', { label: c.label }) : t('pay.contrib.preview.scheme', { label: c.label })}
              isSelected={chosen.includes(c.id)} onChange={(on) => toggle(c.id, on)} />
          ))}
        </fieldset>
        <div className="erp-row"><Button type="submit" variant="primary" isPending={preview.isPending} isDisabled={run === '' || chosen.length === 0}>{t('pay.contrib.preview.run')}</Button></div>
      </form>
      {(run === '' || chosen.length === 0) && !preview.data && <EmptyState title={t('pay.contrib.preview.choose')} />}
      {preview.isError && <ErrorPanel level={2} title={t('pay.contrib.error')} message={isDenied(preview.error) ? t('pay.contrib.denied') : refusal(preview.error)} />}
      {preview.data && <Result data={preview.data} />}
    </div>
  );
}

function Result({ data }: { data: PreviewAnswer }) {
  const { t, server } = useText();
  const money = useAmount(data.currencyCode);
  const affected = data.employees.filter((e) => e.changed);
  return (
    <div className="erp-stack">
      {data.truncated && <Banner tone="warning">{t('pay.contrib.preview.truncated')}</Banner>}
      <ScrollRegion label={t('pay.contrib.preview.totals')}>
        <table className="erp-table erp-contrib-table">
          <caption className="erp-visually-hidden">{t('pay.contrib.preview.totals')}</caption>
          <thead><tr><th scope="col">{t('pay.contrib.preview.component')}</th><th scope="col">{t('pay.contrib.preview.old')}</th><th scope="col">{t('pay.contrib.preview.new')}</th><th scope="col">{t('pay.contrib.preview.difference')}</th></tr></thead>
          <tbody>
            {data.totals.map((x) => (
              <tr key={x.component}><th scope="row">{x.component}</th><td className="erp-contrib-num">{money(x.old)}</td><td className="erp-contrib-num">{money(x.new)}</td><td className="erp-contrib-num">{money(x.difference)}</td></tr>
            ))}
          </tbody>
        </table>
      </ScrollRegion>
      {affected.length === 0 ? <EmptyState title={t('pay.contrib.preview.empty')} /> : (
        <ScrollRegion label={t('pay.contrib.preview.people')}>
          <table className="erp-table erp-contrib-table">
            <caption className="erp-visually-hidden">{t('pay.contrib.preview.people')}</caption>
            <thead>
              <tr>
                <th scope="col">{t('pay.contrib.employeeNo')}</th><th scope="col">{t('pay.contrib.preview.component')}</th><th scope="col">{t('pay.contrib.preview.old')}</th>
                <th scope="col">{t('pay.contrib.preview.new')}</th><th scope="col">{t('pay.contrib.preview.difference')}</th><th scope="col">{t('pay.contrib.preview.problem')}</th>
              </tr>
            </thead>
            <tbody>
              {affected.flatMap((e) => e.lines.map((l, i) => (
                <tr key={`${e.employmentId}:${l.component}`}>
                  {i === 0 ? <th scope="row" rowSpan={e.lines.length}>{e.employeeNo}</th> : null}
                  <td>{l.component}</td><td className="erp-contrib-num">{money(l.old)}</td><td className="erp-contrib-num">{money(l.new)}</td><td className="erp-contrib-num">{money(l.difference)}</td>
                  <td>{i === 0 ? [e.oldProblem ? `${t('pay.contrib.preview.old')}: ${server(e.oldProblem) ?? ''}` : '', e.newProblem ? `${t('pay.contrib.preview.new')}: ${server(e.newProblem) ?? ''}` : ''].filter(Boolean).join('; ') : ''}</td>
                </tr>
              )))}
            </tbody>
          </table>
        </ScrollRegion>
      )}
    </div>
  );
}
