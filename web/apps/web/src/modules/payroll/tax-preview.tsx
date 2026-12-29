// The tax preview (slice S1.36b Build item 12; FR-HRM-PAY-21, GHR-08): before a new table version or tax rule version is used, what the income tax of a calculated run's employees would be with
// it, worked out by the server from the run's stored snapshots. Nothing is saved: the run, its results and the tables stay as they are. A pack release that brings tax tables links here.
import { useState } from 'react';
import { useMutation, useQuery } from '@tanstack/react-query';
import { Banner, Button, CheckboxField, EmptyState, ErrorPanel, ScrollRegion, SelectField, Skeleton } from '@erp/ui';
import { useLocaleSettings, useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { taxApi, type PreviewAnswer } from '../../api/tax';
import { useShell } from '../../shell/context';
import { isDenied, useDates, useMoneyIn, useTaxRefusal } from './tax-support';
import { describe, useKindText, useTables } from './tax-tables';
import './tax-messages';
import { RecordPicker } from '../organization/org-record-picker';

const NO_RULE = '__none';

export function PreviewTab() {
  const { t, server } = useText();
  const { can } = useShell();
  const { locale } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const dates = useDates();
  const kindText = useKindText();
  const refusal = useTaxRefusal();
  const runs = useQuery({ queryKey: ['hrm', 'tax', 'preview-runs'], queryFn: ({ signal }) => taxApi.runs(signal), retry: false });
  const tables = useTables(can('hrm.statutory_tables.read'));
  const [runId, setRunId] = useState<string | null>(null);
  const [versions, setVersions] = useState<string[]>([]);
  const [rule, setRule] = useState('');
  const [only, setOnly] = useState<string[]>([]);
  const [shown, setShown] = useState(false);
  const rules = useQuery({ queryKey: ['hrm', 'tax', 'preview-rules'], queryFn: ({ signal }) => taxApi.rules(signal), retry: false });
  const ids = [...versions, ...(rule ? [rule] : [])];
  const preview = useMutation({
    mutationFn: (employmentIds: string[]) => taxApi.preview({ runId: runId ?? '', versionIds: ids, ...(employmentIds.length > 0 ? { employmentIds } : {}) }),
    onSuccess: () => setOnly([]),
  });
  const ready = runId !== null && ids.length > 0;
  const ask = (employmentIds: string[]) => { setShown(true); if (ready) preview.mutate(employmentIds); };
  return (
    <div className="erp-stack">
      <p>{t('tax.preview.help')}</p>
      <Banner tone="info">{t('tax.preview.nothingSaved')}</Banner>
      {runs.isPending && <Skeleton lines={2} />}
      {runs.isError && <ErrorPanel message={isDenied(runs.error) ? t('tax.preview.runsDenied') : t('tax.preview.runsError')} reference={runs.error instanceof ApiProblem ? runs.error.reference : null}
        action={isDenied(runs.error) ? undefined : <Button variant="secondary" onPress={() => { void runs.refetch(); }}>{t('tax.retry')}</Button>} />}
      {runs.data && (runs.data.length === 0 ? <EmptyState title={t('tax.preview.noRuns')} /> : (
        <SelectField label={t('tax.preview.run')} isRequired options={runs.data.map((r) => ({ id: r.id, label: r.runNo, detail: r.status }))} value={runId}
          onChange={setRunId} error={shown && runId === null ? t('tax.preview.err.run') : null} />
      ))}
      <fieldset className="erp-stack">
        <legend>{t('tax.preview.versions')}</legend>
        {!can('hrm.statutory_tables.read') ? <p className="erp-muted">{t('tax.preview.noTablesRight')}</p>
          : tables.isPending ? <Skeleton lines={2} />
            : tables.isError ? <p className="erp-muted">{t('tax.tables.error')}</p>
              : tables.data.items.length === 0 ? <p className="erp-muted">{t('tax.tables.empty')}</p>
                : tables.data.items.map((v) => (
                  <CheckboxField key={v.id} label={t('tax.preview.version', { code: v.code, date: dates.day(v.validFrom), kind: kindText(v.kind), description: describe(v, lang) })}
                    isSelected={versions.includes(v.id)} onChange={(on) => setVersions((cur) => (on ? [...cur, v.id] : cur.filter((x) => x !== v.id)))} />
                ))}
      </fieldset>
      <RecordPicker emptyId={NO_RULE} label={t('tax.preview.rule')} help={t(rules.isError ? 'tax.preview.rule.failed' : 'tax.preview.rule.help')}
        options={[{ id: NO_RULE, label: t('tax.preview.rule.none') }, ...(rules.data?.items ?? []).map((r) => ({ id: r.versionId, label: `${r.code} v${r.version} (${dates.day(r.validFrom)})`, detail: r.status }))]}
        value={rule || NO_RULE} onChange={(v) => setRule(v === NO_RULE ? '' : v)} />
      {shown && ids.length === 0 && <p className="erp-field-error" role="alert">{t('tax.preview.err.versions')}</p>}
      <div><Button variant="primary" isPending={preview.isPending} onPress={() => ask([])}>{t('tax.preview.run.button')}</Button></div>
      {preview.isError && <Banner tone="danger">{refusal(preview.error, 'versionIds')}</Banner>}
      {preview.data && <PreviewResult answer={preview.data} only={only} setOnly={setOnly} busy={preview.isPending} problemText={(key) => server(key) ?? key} onAgain={() => ask(only)} />}
    </div>
  );
}

function PreviewResult({ answer, only, setOnly, busy, problemText, onAgain }: {
  answer: PreviewAnswer; only: string[]; setOnly: (ids: string[]) => void; busy: boolean; problemText: (key: string) => string; onAgain: () => void;
}) {
  const { t } = useText();
  const dates = useDates();
  const money = useMoneyIn(answer.currencyCode);
  const label = t('tax.preview.table', { run: answer.runNo });
  return (
    <section className="erp-stack" aria-labelledby="erp-tax-preview-result">
      <h3 id="erp-tax-preview-result" className="erp-h4">{t('tax.preview.result', { run: answer.runNo })}</h3>
      <p className="erp-muted">{answer.versions.map((v) => (v.kind === 'tax_rule' ? t('tax.preview.usedRule', { code: v.code }) : t('tax.preview.usedTable', { code: v.code, date: dates.day(v.validFrom) }))).join(' · ')}</p>
      <dl className="erp-run-facts" aria-label={t('tax.preview.totals')}>
        <dt>{t('tax.preview.employees')}</dt><dd>{dates.count(answer.totals.employees)}</dd>
        <dt>{t('tax.preview.oldTotal')}</dt><dd>{money(answer.totals.oldTax)}</dd>
        <dt>{t('tax.preview.newTotal')}</dt><dd>{money(answer.totals.newTax)}</dd>
        <dt>{t('tax.preview.difference')}</dt><dd>{money(answer.totals.difference)}</dd>
      </dl>
      {answer.truncated && <Banner tone="warning">{t('tax.preview.truncated')}</Banner>}
      {answer.employees.length === 0 ? <EmptyState title={t('tax.preview.empty')} /> : (
        <ScrollRegion label={label}>
          <table className="erp-table erp-run-table">
            <caption className="erp-visually-hidden">{label}</caption>
            <thead><tr>
              <th scope="col">{t('tax.col.employee')}</th><th scope="col" className="erp-run-num">{t('tax.preview.old')}</th><th scope="col" className="erp-run-num">{t('tax.preview.new')}</th>
              <th scope="col" className="erp-run-num">{t('tax.preview.difference')}</th><th scope="col">{t('tax.preview.problems')}</th><th scope="col">{t('tax.preview.pick')}</th>
            </tr></thead>
            <tbody>
              {answer.employees.map((e) => (
                <tr key={e.employmentId}>
                  <th scope="row"><bdi>{e.employeeNo ?? e.employmentId}</bdi></th>
                  <td className="erp-run-num">{money(e.oldTax)}</td>
                  <td className="erp-run-num">{money(e.newTax)}</td>
                  <td className="erp-run-num">{money(e.difference)}</td>
                  <td>{[e.oldProblem && t('tax.preview.oldProblem', { text: problemText(e.oldProblem) }), e.newProblem && t('tax.preview.newProblem', { text: problemText(e.newProblem) })].filter(Boolean).join(' ') || '—'}</td>
                  <td><CheckboxField label={t('tax.preview.pick.one', { employee: e.employeeNo ?? e.employmentId })} isSelected={only.includes(e.employmentId)}
                    onChange={(on) => setOnly(on ? [...only, e.employmentId] : only.filter((x) => x !== e.employmentId))} /></td>
                </tr>
              ))}
            </tbody>
          </table>
        </ScrollRegion>
      )}
      {only.length > 0 && <div><Button variant="secondary" isPending={busy} onPress={onAgain}>{t('tax.preview.again', { count: only.length })}</Button></div>}
    </section>
  );
}
