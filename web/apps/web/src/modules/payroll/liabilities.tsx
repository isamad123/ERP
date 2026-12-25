// The liability accruals (slice S1.44b Build item 6; FR-HRM-CMP-07, FR-XM-05, GHR-06, Q3): per pay period and kind the balance and the movement of the gratuity and any other liability that has a rule, a
// preview and the accrual of a period whose regular run is locked, and the list of people whose liability could not be worked out (rule not configured: never accrued as zero). The numbers are the
// server's; a recalculation shows as a reversal and a new row, never as an edit.
import { useMemo, useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, EmptyState, ErrorPanel, PageHeader, ScrollRegion, SelectField, Skeleton, useToast } from '@erp/ui';
import { useDocumentTitle } from '@erp/engine';
import { useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { fundApi, LIABILITY_KINDS, type RunResult } from '../../api/fund';
import { payApi } from '../../api/pay';
import { companyName, useShell } from '../../shell/context';
import { useRefusal, useShown } from './fund-common';
import './runs.css';

export default function LiabilitiesScreen() {
  const { t } = useText();
  const { me, can, writable, activeCompany } = useShell();
  const { locale } = useLocaleSettings();
  const shown = useShown();
  const toast = useToast();
  const queryClient = useQueryClient();
  const refusal = useRefusal();
  useDocumentTitle(t('liab.title'));
  const readable = useMemo(() => me.companies.filter((c) => can('hrm.liability_accruals.read', c.id)), [me.companies, can]);
  const [picked, setPicked] = useState<string | null>(null);
  const [period, setPeriod] = useState<string | null>(null);
  const [kind, setKind] = useState<string | null>(null);
  const [result, setResult] = useState<RunResult | null>(null);
  const [problem, setProblem] = useState<string | null>(null);
  const companyId = picked ?? readable.find((c) => c.id === activeCompany?.id)?.id ?? readable.find((c) => c.id === me.defaultCompanyId)?.id ?? readable[0]?.id ?? null;
  const summary = useQuery({ queryKey: ['hrm', 'liabilities', companyId], enabled: companyId !== null, queryFn: ({ signal }) => fundApi.summary(companyId ?? '', signal) });
  const periods = useQuery({ queryKey: ['hrm', 'liab-periods'], queryFn: () => payApi.calendar(null, null) });
  const periodOptions = (periods.data?.items ?? []).filter((p) => p.companyId === companyId).map((p) => ({ id: p.id, label: `${p.taxYear}/${p.periodNo} · ${shown.day(p.endDate)}`, detail: p.payGroupCode ?? '' }));
  const run = useMutation({
    mutationFn: (preview: boolean) => fundApi.accrue(period ?? '', kind, preview),
    onSuccess: async (r) => {
      setProblem(null);
      setResult(r);
      if (!r.preview) { toast.success(t('liab.done')); await queryClient.invalidateQueries({ queryKey: ['hrm', 'liabilities'] }); }
    },
    onError: (e) => { setResult(null); setProblem(refusal(e)); },
  });
  if (!companyId) return <div className="erp-page"><PageHeader title={t('liab.title')} /><ErrorPanel level={1} message={t('liab.denied')} /></div>;
  const canRun = writable && can('hrm.liability_accruals.create', companyId);
  return (
    <div className="erp-page erp-stack">
      <PageHeader title={t('liab.title')} description={t('liab.description')} />
      <div className="erp-row">
        {readable.length > 1 && <SelectField label={t('fnd.company')} options={readable.map((c) => ({ id: c.id, label: companyName(c, locale), detail: c.code }))} value={companyId} onChange={(id) => { setPicked(id); setPeriod(null); }} />}
        {canRun && (
          <>
            <SelectField label={t('liab.period')} options={periodOptions} value={period} onChange={setPeriod} />
            <SelectField label={t('liab.kind')} options={[{ id: '', label: t('liab.kind.all') }, ...LIABILITY_KINDS.map((k) => ({ id: k, label: t(`liab.kind.${k}` as MessageKey) }))]} value={kind ?? ''} onChange={(id) => setKind(id || null)} />
            <Button variant="secondary" isPending={run.isPending} isDisabled={!period} onPress={() => run.mutate(true)}>{t('liab.preview')}</Button>
            <Button variant="primary" isPending={run.isPending} isDisabled={!period} onPress={() => run.mutate(false)}>{t('liab.accrue')}</Button>
          </>
        )}
      </div>
      {problem && <Banner tone="danger">{problem}</Banner>}
      {result && (
        <ScrollRegion label={t('liab.result')}>
          <table className="erp-table erp-run-table">
            <caption>{result.preview ? t('liab.result.preview') : t('liab.result')} · {shown.day(result.periodEnd)}</caption>
            <thead><tr><th scope="col">{t('liab.col.kind')}</th><th scope="col">{t('liab.col.employees')}</th><th scope="col">{t('liab.col.added')}</th><th scope="col">{t('liab.col.corrected')}</th><th scope="col">{t('liab.col.unchanged')}</th><th scope="col">{t('liab.col.notConfigured')}</th></tr></thead>
            <tbody>
              {result.kinds.map((k) => (
                <tr key={k.kind}>
                  <th scope="row">{t(`liab.kind.${k.kind}` as MessageKey)}{!k.hasCalculator && <span className="erp-muted"> · {t('liab.noRule')}</span>}</th>
                  <td>{k.employees}</td><td>{k.added}</td><td>{k.corrected}</td><td>{k.unchanged}</td><td>{k.notConfigured}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </ScrollRegion>
      )}
      {summary.isPending ? <><Skeleton lines={3} /><span className="erp-visually-hidden" role="status">{t('fnd.loading')}</span></>
        : summary.isError ? <ErrorPanel message={summary.error instanceof ApiProblem && summary.error.status === 403 ? t('liab.denied') : t('liab.error')} reference={summary.error instanceof ApiProblem ? summary.error.reference : null}
          action={<Button variant="secondary" onPress={() => { void summary.refetch(); }}>{t('fnd.retry')}</Button>} />
        : (
          <>
            {summary.data.kindsWithoutRule.length > 0 && <Banner tone="info">{t('liab.withoutRule')}: {summary.data.kindsWithoutRule.map((k) => t(`liab.kind.${k}` as MessageKey)).join(', ')}</Banner>}
            {summary.data.summary.length === 0 ? <EmptyState title={t('liab.empty')} /> : (
              <ScrollRegion label={t('liab.table')}>
                <table className="erp-table erp-run-table">
                  <caption className="erp-visually-hidden">{t('liab.table')}</caption>
                  <thead><tr><th scope="col">{t('liab.period')}</th><th scope="col">{t('liab.col.kind')}</th><th scope="col">{t('liab.col.people')}</th><th scope="col">{t('liab.col.rows')}</th><th scope="col">{t('liab.col.movement')}</th></tr></thead>
                  <tbody>
                    {summary.data.summary.map((r) => (
                      <tr key={`${r.payPeriodId}-${r.kind}`}>
                        <th scope="row">{shown.day(r.periodEnd)}</th><td>{t(`liab.kind.${r.kind}` as MessageKey)}</td><td>{r.people}</td><td>{r.rows}</td>
                        <td>{r.movement === null ? t('fnd.hiddenShort') : shown.money(r.movement, r.currencyCode)}</td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </ScrollRegion>
            )}
          </>
        )}
    </div>
  );
}
