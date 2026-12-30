// The allowances and perquisites report (slice S1.44a Build item 4; FR-HRM-CMP-03, GHR-06): each person's allowances by type on a day with the total per component. The report is salary-class data:
// without access to it the server refuses and this screen says so; the numbers are the server's, shown through the money formatter. The export is the same report as a file.
import { useMemo, useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { Banner, Button, EmptyState, ErrorPanel, PageHeader, ScrollRegion, SelectField, Skeleton } from '@erp/ui';
import { EngineProvider, ExportButton, useDocumentTitle, type EngineApi } from '@erp/engine';
import { useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem, sendText } from '../../api/client';
import { benefitsApi } from '../../api/benefits';
import { companyName, useShell } from '../../shell/context';
import { useShown } from './benefits-common';
import './runs.css';

const exportApi: EngineApi = { send: sendText };
const KINDS = ['earning', 'reimbursement', 'informational'] as const;

export default function AllowancesScreen() {
  const { t } = useText();
  const { me, can, activeCompany } = useShell();
  const { locale } = useLocaleSettings();
  const shown = useShown();
  useDocumentTitle(t('alw.title'));
  const readable = useMemo(() => me.companies.filter((c) => can('hrm.comp.allowances.read', c.id)), [me.companies, can]);
  const [picked, setPicked] = useState<string | null>(null);
  const [kind, setKind] = useState<string | null>(null);
  const companyId = picked ?? readable.find((c) => c.id === activeCompany?.id)?.id ?? readable.find((c) => c.id === me.defaultCompanyId)?.id ?? readable[0]?.id ?? null;
  const report = useQuery({ queryKey: ['hrm', 'allowances', companyId, kind], enabled: companyId !== null, queryFn: ({ signal }) => benefitsApi.allowances(companyId ?? '', kind, null, signal) });
  if (!companyId) return <div className="erp-page"><PageHeader title={t('alw.title')} /><ErrorPanel level={1} message={t('alw.denied')} /></div>;
  return (
    <div className="erp-page erp-stack">
      <PageHeader title={t('alw.title')} description={t('alw.description')} />
      <div className="erp-row">
        {readable.length > 1 && <SelectField label={t('ben.company')} options={readable.map((c) => ({ id: c.id, label: companyName(c, locale), detail: c.code }))} value={companyId} onChange={setPicked} />}
        <SelectField label={t('alw.kind')} options={[{ id: '', label: t('alw.kind.all') }, ...KINDS.map((k) => ({ id: k, label: t(`alw.kind.${k}` as MessageKey) }))]} value={kind ?? ''} onChange={(id) => setKind(id || null)} />
        {can('itg.exports.run') && (
          <EngineProvider api={exportApi}>
            <ExportButton source="hrm.rpt_comp_allowances" title={t('alw.export')} companyId={companyId} query={{ companyId, kind }}
              columns={[
                { field: 'employeeNo', label: t('alw.col.employee') }, { field: 'name', label: t('ben.col.name') }, { field: 'componentCode', label: t('alw.col.component') },
                { field: 'kind', label: t('alw.col.kind') }, { field: 'currencyCode', label: t('ben.col.employer') }, { field: 'amount', label: t('alw.col.amount') }, { field: 'allowance', label: t('alw.col.allowance') },
              ]} />
          </EngineProvider>
        )}
      </div>
      {report.isPending ? <><Skeleton lines={4} /><span className="erp-visually-hidden" role="status">{t('alw.loading')}</span></>
        : report.isError ? (() => {
          const denied = report.error instanceof ApiProblem && report.error.status === 403;
          return <ErrorPanel message={denied ? t('alw.denied') : t('alw.error')} reference={report.error instanceof ApiProblem ? report.error.reference : null}
            action={denied ? undefined : <Button variant="secondary" onPress={() => { void report.refetch(); }}>{t('ben.retry')}</Button>} />;
        })()
        : report.data.rows.length === 0 ? <EmptyState title={t('alw.empty')} />
        : (
          <div className="erp-stack">
            <p className="erp-muted">{t('alw.asOf')} {shown.day(report.data.asOf)}</p>
            {report.data.undecided.length > 0 && (
              <Banner tone="info">
                {t('alw.undecided')} {report.data.undecided.map((x, i) => <bdi key={x.componentId} className="erp-code">{i > 0 && ', '}{x.componentCode}</bdi>)}
              </Banner>
            )}
            <ScrollRegion label={t('alw.totals')}>
              <table className="erp-table erp-run-table">
                <caption className="erp-visually-hidden">{t('alw.totals')}</caption>
                <thead><tr><th scope="col">{t('alw.col.component')}</th><th scope="col">{t('alw.col.kind')}</th><th scope="col">{t('alw.col.people')}</th><th scope="col">{t('alw.col.total')}</th></tr></thead>
                <tbody>
                  {report.data.totals.map((x) => (
                    <tr key={`${x.componentId}-${x.currencyCode}`}>
                      <th scope="row">{x.componentCode}</th><td>{t(`alw.kind.${x.kind}` as MessageKey)}</td><td>{x.people}</td><td>{shown.money(x.total, x.currencyCode)}</td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </ScrollRegion>
            <ScrollRegion label={t('alw.rows')}>
              <table className="erp-table erp-run-table">
                <caption className="erp-visually-hidden">{t('alw.rows')}</caption>
                <thead><tr><th scope="col">{t('alw.col.employee')}</th><th scope="col">{t('alw.col.component')}</th><th scope="col">{t('alw.col.kind')}</th><th scope="col">{t('alw.col.amount')}</th><th scope="col">{t('alw.col.percent')}</th></tr></thead>
                <tbody>
                  {report.data.rows.map((r) => (
                    <tr key={`${r.employmentId}-${r.componentId}`}>
                      <th scope="row">{r.employeeNo}<span className="erp-muted"> · {r.name}</span></th>
                      <td>{r.componentCode}</td><td>{t(`alw.kind.${r.kind}` as MessageKey)}</td><td>{r.amount === null && r.variable ? <span className="erp-muted">{t('alw.variable')}</span> : shown.money(r.amount, r.currencyCode)}</td><td>{r.percent ?? ''}</td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </ScrollRegion>
          </div>
        )}
    </div>
  );
}
