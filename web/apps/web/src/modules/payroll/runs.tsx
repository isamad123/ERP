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
import { offCycleApi } from '../../api/offcycle';
import { companyName, useShell } from '../../shell/context';
import { RUNS_PATH, useRefusal } from './run-support';
import { useOffCycleCodes } from './offcycle-support';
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

/**
 * Start a run: a pay group and one of its periods that is open or being processed, and its kind (S1.39b): a regular run, a correction run (the people whose result was reversed and those
 * with retroactive adjustments waiting) or an advance run (approved salary advances paid out as the chosen component). The server checks everything again and picks the people itself;
 * bonus runs come from an approved bonus batch and final-settlement runs from the separation, not from here.
 */
function StartDialog({ onClose, onStarted }: { onClose: () => void; onStarted: (id: string) => void }) {
  const { t } = useText();
  const toast = useToast();
  const refusal = useRefusal();
  const [group, setGroup] = useState<string | null>(null);
  const [period, setPeriod] = useState<string | null>(null);
  const [kind, setKind] = useState('regular');
  const [component, setComponent] = useState<string | null>(null);
  const kinds = useOffCycleCodes();
  const [busy, setBusy] = useState(false);
  const [problem, setProblem] = useState<string | null>(null);
  const groups = useQuery({ queryKey: ['hrm', 'pay', 'groups'], queryFn: () => payApi.groups() });
  const calendar = useQuery({ queryKey: ['hrm', 'pay', 'calendar', group, null], queryFn: () => payApi.calendar(group, null), enabled: group !== null });
  const { locale, timeZone, numbers } = useLocaleSettings();
  const day = (d: string) => formatDate(`${d}T12:00:00Z`, locale === 'ur' ? 'ur' : 'en', timeZone, numbers);
  const groupOptions: Option[] = (groups.data?.items ?? []).filter((g) => g.isActive).map((g) => ({ id: g.id, label: g.code }));
  const companyId = groups.data?.items.find((g) => g.id === group)?.companyId ?? null;
  const components = useQuery({ queryKey: ['hrm', 'pay', 'components', companyId], queryFn: () => offCycleApi.components(companyId ?? ''), enabled: kind === 'advance' && companyId !== null });
  const componentOptions: Option[] = (components.data?.items ?? []).filter((c) => c.isActive !== false && (c.kind === 'earning' || c.kind === 'reimbursement')).map((c) => ({ id: c.id, label: c.code }));
  const kindOptions: Option[] = ['regular', 'correction', 'advance'].map((k) => ({ id: k, label: kinds.kind(k) }));
  // What the server accepts: every period that is not closed. The first period of a pay group is never "open": only closing the one before opens the next (R-2428, R-2544).
  const periods = (calendar.data?.items ?? []).filter((p) => p.status !== 'closed');
  const periodOptions: Option[] = periods.map((p) => ({ id: p.id, label: `${p.periodNo} · ${day(p.startDate)} – ${day(p.endDate)}` }));
  const start = async () => {
    if (!group || !period || (kind === 'advance' && !component)) return;
    setBusy(true);
    setProblem(null);
    try {
      const run = await offCycleApi.createRun({ payGroupId: group, payPeriodId: period, ...(kind === 'regular' ? {} : { kind }), ...(kind === 'advance' && component ? { advanceComponentId: component } : {}) });
      toast.success(kind === 'regular' ? t('run.new.done', { run: run.runNo ?? '' }) : t('ofc.new.done', { run: run.runNo ?? '', count: String(run.members ?? 0) }));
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
          <Button variant="primary" isPending={busy} isDisabled={!group || !period || (kind === 'advance' && !component)} onPress={() => { void start(); }}>{t('run.new.start')}</Button>
        </>
      )}>
      <div className="erp-stack">
        {problem && <Banner tone="danger">{problem}</Banner>}
        <SelectField label={t('ofc.new.kind')} options={kindOptions} value={kind} onChange={(v) => { setKind(v); setComponent(null); }} />
        {kind !== 'regular' && <p className="erp-muted">{t(`ofc.new.kind.help.${kind}` as 'ofc.new.kind.help.correction')}</p>}
        <SelectField label={t('run.new.group')} isDisabled={groups.isPending} options={groupOptions} {...(group ? { value: group } : {})} onChange={(v) => { setGroup(v); setPeriod(null); }} />
        {group && !calendar.isPending && periodOptions.length === 0 && <p className="erp-muted" role="status">{t('run.new.period.none')}</p>}
        {group && periodOptions.length > 0 && <SelectField label={t('run.new.period')} options={periodOptions} {...(period ? { value: period } : {})} onChange={setPeriod} />}
        {kind === 'advance' && group && components.isSuccess && componentOptions.length === 0 && <p className="erp-muted" role="status">{t('ofc.new.component.none')}</p>}
        {kind === 'advance' && componentOptions.length > 0 && <SelectField label={t('ofc.new.component')} help={t('ofc.new.component.help')} options={componentOptions} {...(component ? { value: component } : {})} onChange={setComponent} isRequired />}
      </div>
    </Dialog>
  );
}
