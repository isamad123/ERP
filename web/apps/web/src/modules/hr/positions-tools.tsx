// Job catalogue, restructure plans and bulk updates (slice S1.73a instalment 2; FR-HRM-POS-07, POS-05, EMP-12). One screen with three tabs. The lists are the generated reads;
// every write goes through the services, which check permissions, scope and approvals again. A refusal is shown in the server's words.
import { useState, type ReactNode } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, EmptyState, PageHeader, Skeleton, Tabs, TextField, useToast } from '@erp/ui';
import { useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { posTools, type Row } from '../../api/postools';
import { useShell } from '../../shell/context';
import { linked } from '../../shell/linked';
import './positions-tools-messages';
import JobDialog from './positions-job';
import Restructures from './positions-restructure';

function useRefusalText() {
  const { t, server } = useText();
  return (error: unknown) => (error instanceof ApiProblem ? t('ptl.refused', { reason: server(error.errors[0] ?? error.key) ?? '' }) : t('ptl.loadError'));
}

function RowList({ path, columns, actions }: { path: string; columns: string[]; actions?: (row: Row) => ReactNode }) {
  const { t } = useText();
  const q = useQuery({ queryKey: ['ptl', path], queryFn: ({ signal }) => posTools.list(path, signal) });
  if (q.isPending) return <Skeleton lines={4} />;
  if (q.isError) return <Banner tone="danger">{t('ptl.loadError')}</Banner>;
  if (q.data.items.length === 0) return <EmptyState title={t('ptl.empty')} />;
  return (
    <table className="erp-table erp-table-stack">
      <thead><tr>{columns.map((c) => <th key={c} scope="col">{c}</th>)}{actions && <th scope="col" />}</tr></thead>
      <tbody>{q.data.items.map((row) => (<tr key={row.id}>{columns.map((c) => <td key={c}>{String(row[c] ?? '')}</td>)}{actions && <td>{actions(row)}</td>}</tr>))}</tbody>
    </table>
  );
}

function useAct(path: string) {
  const toast = useToast();
  const { t } = useText();
  const client = useQueryClient();
  const refusal = useRefusalText();
  const [problem, setProblem] = useState<string | null>(null);
  const run = useMutation({
    mutationFn: (fn: () => Promise<unknown>) => fn(),
    onSuccess: () => { setProblem(null); toast.success(t('ptl.done')); void client.invalidateQueries({ queryKey: ['ptl', path] }); },
    onError: (e) => setProblem(refusal(e)),
  });
  return { run: (fn: () => Promise<unknown>) => run.mutate(fn), pending: run.isPending, problem };
}

const today = () => new Date().toISOString().slice(0, 10);

function Jobs() {
  const { t } = useText();
  const { activeCompany } = useShell();
  const { run, pending, problem } = useAct('/api/hrm/jobs');
  const [code, setCode] = useState('');
  const [title, setTitle] = useState('');
  const [opened, setOpened] = useState<string | null>(null);
  return (
    <section>
      <p>{t('ptl.jobs.description')}</p>
      {problem && <Banner tone="danger">{problem}</Banner>}
      <form onSubmit={(e) => { e.preventDefault(); if (activeCompany) run(() => posTools.createJob({ companyId: activeCompany.id, jobCode: code, title })); }}>
        <TextField label={t('ptl.code')} value={code} onChange={setCode} isRequired />
        <TextField label={t('ptl.jobs.title')} value={title} onChange={setTitle} isRequired />
        <Button type="submit" variant="primary" isPending={pending} isDisabled={!activeCompany || !code || !title}>{t('ptl.create')}</Button>
      </form>
      <RowList path="/api/hrm/jobs" columns={['jobCode', 'status']} actions={(row) => (<>
        <Button variant="quiet" aria-label={t('ptl.job.openNamed', { code: String(row.jobCode ?? '') })} onPress={() => setOpened(row.id)}>{t('ptl.job.open')}</Button>
        <Button variant="quiet" onPress={() => run(() => posTools.jobStatus(row.id, row.status === 'active' ? 'retired' : 'active', row.rowVersion))}>{row.status === 'active' ? t('ptl.jobs.retire') : t('ptl.jobs.activate')}</Button></>)} />
      {opened && <JobDialog id={opened} onClose={() => setOpened(null)} />}
    </section>
  );
}

function Bulk() {
  const { t } = useText();
  const { activeCompany } = useShell();
  const { run, pending, problem } = useAct('/api/hrm/bulk-updates');
  const [field, setField] = useState('title');
  const [value, setValue] = useState('');
  const [kind, setKind] = useState('promotion');
  const [reasonCode, setReasonCode] = useState('merit');
  const [date, setDate] = useState(today());
  const [ids, setIds] = useState('');
  return (
    <section>
      <p>{t('ptl.bulk.description')}</p>
      {problem && <Banner tone="danger">{problem}</Banner>}
      <form onSubmit={(e) => { e.preventDefault(); if (activeCompany) run(() => posTools.createBulk({ companyId: activeCompany.id, field, value, kind, reasonCode, effectiveDate: date, selection: { mode: 'list', ids: ids.split(',').map((x) => x.trim()).filter(Boolean) } })); }}>
        <TextField label={t('ptl.bulk.field')} value={field} onChange={setField} isRequired />
        <TextField label={t('ptl.bulk.value')} value={value} onChange={setValue} />
        <TextField label={t('ptl.bulk.kind')} value={kind} onChange={setKind} isRequired />
        <TextField label={t('ptl.reasonCode')} value={reasonCode} onChange={setReasonCode} isRequired />
        <TextField label={t('ptl.date')} value={date} onChange={setDate} isRequired />
        <TextField label={t('ptl.bulk.ids')} value={ids} onChange={setIds} isRequired />
        <Button type="submit" variant="primary" isPending={pending} isDisabled={!activeCompany || !ids}>{t('ptl.create')}</Button>
      </form>
      <RowList path="/api/hrm/bulk-updates" columns={['field', 'newValue', 'status']} actions={(row) => (
        <>
          <Button variant="quiet" onPress={() => run(() => posTools.bulkAction(row.id, 'submit'))}>{t('ptl.bulk.submit')}</Button>
          <Button variant="quiet" onPress={() => run(() => posTools.bulkAction(row.id, 'apply', { limit: 500 }))}>{t('ptl.bulk.apply')}</Button>
          <Button variant="quiet" onPress={() => run(() => posTools.bulkAction(row.id, 'rollback', { reasonCode, limit: 500 }))}>{t('ptl.bulk.rollback')}</Button>
          <Button variant="quiet" onPress={() => run(() => posTools.bulkAction(row.id, 'cancel'))}>{t('ptl.bulk.cancel')}</Button>
        </>)} />
    </section>
  );
}

export default function PositionToolsScreen() {
  const { t } = useText();
  const [tab, setTab] = useState(() => (linked('restructure') ? 'restructures' : 'jobs'));
  return (
    <div className="erp-page">
      <PageHeader title={t('ptl.title')} />
      <Tabs label={t('ptl.tabs')} selectedKey={tab} onSelectionChange={setTab} tabs={[
        { id: 'jobs', title: t('ptl.tab.jobs'), content: <Jobs /> },
        { id: 'restructures', title: t('ptl.tab.restructures'), content: <Restructures /> },
        { id: 'bulk', title: t('ptl.tab.bulk'), content: <Bulk /> },
      ]} />
    </div>
  );
}
