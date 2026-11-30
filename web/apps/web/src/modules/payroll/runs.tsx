// Payroll runs (slice S1.38c Build items 11 and 12; FR-HRM-PAY-10 to PAY-15, GHR-06): the list of runs per pay group and period (the generated read, in the person's data scope; totals
// are salary-class fields the server leaves out without that field class) with the dialog that starts a run, and the run page (`run-page.tsx`). Every decision is the server's.
import { lazy, Suspense, useMemo, useState } from 'react';
import { Route, Routes, useNavigate } from 'react-router';
import { useQuery } from '@tanstack/react-query';
import { EngineProvider, ListPage, useDocumentTitle, type EngineApi, type Row, type TableMetadata } from '@erp/engine';
import { Banner, Button, Dialog, Skeleton, SelectField, useToast, type Option } from '@erp/ui';
import { formatDate, useLocaleSettings, useText } from '@erp/i18n';
import metadataJson from '@erp/generated/metadata/hrm.pay_runs.json';
import { sendText } from '../../api/client';
import { payApi } from '../../api/pay';
import { payRunApi } from '../../api/payruns';
import { companyName, useShell } from '../../shell/context';
import { RUNS_PATH, useRefusal } from './run-support';
import './pay-messages';
import './runs-messages';

const metadata = metadataJson as TableMetadata;
const api: EngineApi = { send: sendText };
const RunPage = lazy(() => import('./run-page'));

export default function RunsScreen() {
  return (
    <EngineProvider api={api}>
      <Routes>
        <Route index element={<RunList />} />
        <Route path=":id" element={<Suspense fallback={<Skeleton lines={6} />}><RunPage /></Suspense>} />
      </Routes>
    </EngineProvider>
  );
}

function RunList() {
  const navigate = useNavigate();
  const { can, writable, activeCompany, me } = useShell();
  const { t } = useText();
  const { locale } = useLocaleSettings();
  const [starting, setStarting] = useState(false);
  useDocumentTitle(t('run.title'));
  const options = useMemo(() => me.companies.map((c) => ({ id: c.id, label: companyName(c, locale), detail: c.code })), [me.companies, locale]);
  const canStart = writable && can('hrm.pay.run');
  return (
    <>
      <ListPage metadata={metadata} columns={['runNo', 'payGroupId', 'payPeriodId', 'kind', 'status', 'employeeCount', 'totalNet']}
        companies={{ activeId: activeCompany?.id ?? null, options }}
        canCreate={canStart} canShare={can('cfg.saved_views.share')} canExport={can('itg.exports.run')}
        description={t('run.description')}
        onCreate={() => setStarting(true)} onOpen={(row: Row) => { void navigate(`${RUNS_PATH}/${String(row.id)}`); }}
        rowLabel={(row) => String(row.runNo ?? '')} />
      {starting && <StartDialog onClose={() => setStarting(false)} onStarted={(id) => { setStarting(false); void navigate(`${RUNS_PATH}/${id}`); }} />}
    </>
  );
}

/** Start a run: a pay group and one of its periods that is open or being processed (the server checks everything again, including one regular run per period). */
function StartDialog({ onClose, onStarted }: { onClose: () => void; onStarted: (id: string) => void }) {
  const { t } = useText();
  const toast = useToast();
  const refusal = useRefusal();
  const [group, setGroup] = useState<string | null>(null);
  const [period, setPeriod] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [problem, setProblem] = useState<string | null>(null);
  const groups = useQuery({ queryKey: ['hrm', 'pay', 'groups'], queryFn: () => payApi.groups() });
  const calendar = useQuery({ queryKey: ['hrm', 'pay', 'calendar', group, null], queryFn: () => payApi.calendar(group, null), enabled: group !== null });
  const { locale, timeZone, numbers } = useLocaleSettings();
  const day = (d: string) => formatDate(`${d}T12:00:00Z`, locale === 'ur' ? 'ur' : 'en', timeZone, numbers);
  const groupOptions: Option[] = (groups.data?.items ?? []).filter((g) => g.isActive).map((g) => ({ id: g.id, label: g.code }));
  const periods = (calendar.data?.items ?? []).filter((p) => p.status === 'open' || p.status === 'processing');
  const periodOptions: Option[] = periods.map((p) => ({ id: p.id, label: `${p.periodNo} · ${day(p.startDate)} – ${day(p.endDate)}` }));
  const start = async () => {
    if (!group || !period) return;
    setBusy(true);
    setProblem(null);
    try {
      const run = await payRunApi.create(group, period);
      toast.success(t('run.new.done', { run: run.runNo ?? '' }));
      onStarted(run.id);
    } catch (e) {
      setProblem(refusal(e));
      setBusy(false);
    }
  };
  return (
    <Dialog title={t('run.new.title')} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={() => (
        <>
          <Button variant="secondary" onPress={onClose}>{t('run.cancel')}</Button>
          <Button variant="primary" isPending={busy} isDisabled={!group || !period} onPress={() => { void start(); }}>{t('run.new.start')}</Button>
        </>
      )}>
      <div className="erp-stack">
        {problem && <Banner tone="danger">{problem}</Banner>}
        <SelectField label={t('run.new.group')} options={groupOptions} {...(group ? { value: group } : {})} onChange={(v) => { setGroup(v); setPeriod(null); }} />
        {group && !calendar.isPending && periodOptions.length === 0 && <p className="erp-muted" role="status">{t('run.new.period.none')}</p>}
        {group && periodOptions.length > 0 && <SelectField label={t('run.new.period')} options={periodOptions} {...(period ? { value: period } : {})} onChange={setPeriod} />}
      </div>
    </Dialog>
  );
}
