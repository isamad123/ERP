// The helpdesk for HR agents and managers (slice S1.72c instalment 4; FR-HRM-ERL-05, -08, WSP-17): the queue of live tickets with their deadlines, the setup (queues,
// categories with their service levels, canned responses) and the report (counts and exact percentages, never a request's text).
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, Dialog, EmptyState, ErrorPanel, Link, PageHeader, ScrollRegion, SelectField, Skeleton, Tabs, TextField, useToast } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { helpdeskApi, type CategoryRow } from '../../api/helpdesk';
import { useShell } from '../../shell/context';
import { HELPDESK_KEY, TicketChip, useHelpdeskFormat, useHelpdeskRefusal } from './helpdesk-parts';
import { useCompanyChoice } from './live-parts';
import { wholeNumber } from '../payroll/salary-model';
import { QueueMembers, StandardReplies } from './helpdesk-setup';
import Articles from './helpdesk-articles';

export default function HelpdeskQueueScreen() {
  const { t } = useText();
  const { can } = useShell();
  const [tab, setTab] = useState<string>('queue');
  const { company, setCompany, options } = useCompanyChoice();
  useDocumentTitle(t('hd.queue.title'));
  const agent = can('hrm.helpdesk.agent') || can('hrm.helpdesk.manage');
  if (!agent && !can('hrm.kb.manage')) return <div className="erp-page"><PageHeader title={t('hd.queue.title')} /><EmptyState title={t('hd.denied')} /></div>;
  const manage = can('hrm.helpdesk.manage');
  const tabs = [
    ...(agent ? [{ id: 'queue', title: t('hd.tab.queue'), content: <Queue /> }] : []),
    ...(manage ? [{ id: 'setup', title: t('hd.tab.setup'), content: <Setup company={company} /> }] : []),
    ...(can('hrm.kb.manage') ? [{ id: 'articles', title: t('hd.tab.articles'), content: <Articles company={company} /> }] : []),
    ...(can('hrm.helpdesk.reports') ? [{ id: 'report', title: t('hd.tab.report'), content: <ReportTab company={company} /> }] : []),
  ];
  return (
    <div className="erp-page">
      <PageHeader title={t('hd.queue.title')} description={t('hd.queue.description')} />
      <div className="erp-stack">
        {options.length > 1 && <SelectField label={t('hd.company')} options={options} value={company} onChange={setCompany} />}
        <Tabs label={t('hd.tabs')} selectedKey={tabs.some((x) => x.id === tab) ? tab : tabs[0]?.id ?? ''} onSelectionChange={(k) => setTab(String(k))} tabs={tabs} />
      </div>
    </div>
  );
}

function Queue() {
  const { t } = useText();
  const f = useHelpdeskFormat();
  const refusal = useHelpdeskRefusal();
  const [status, setStatus] = useState('live');
  const list = useQuery({ queryKey: [...HELPDESK_KEY, 'queue', status], queryFn: ({ signal }) => helpdeskApi.queue(status, signal) });
  const caption = t('hd.tab.queue');
  return (
    <section className="erp-stack" aria-label={caption}>
      <SelectField label={t('hd.col.status')} options={['live', 'open', 'pending_requester', 'resolved', 'closed'].map((s) => ({ id: s, label: s === 'live' ? t('hd.status.live') : t(`hd.status.${s}` as MessageKey) }))} value={status} onChange={setStatus} />
      {list.isPending && <Skeleton lines={4} />}
      {list.isError && <ErrorPanel title={t('hd.loadError')} message={refusal(list.error)} />}
      {list.data && (list.data.items.length === 0 ? <EmptyState title={t('hd.queue.empty')} /> : (
        <ScrollRegion label={caption}>
          <table className="erp-table">
            <caption className="erp-visually-hidden">{caption}</caption>
            <thead><tr>
              <th scope="col">{t('hd.col.no')}</th><th scope="col">{t('hd.col.subject')}</th><th scope="col">{t('hd.col.status')}</th>
              <th scope="col">{t('hd.col.priority')}</th><th scope="col">{t('hd.col.due')}</th>
            </tr></thead>
            <tbody>{list.data.items.map((r) => (
              <tr key={r.id}>
                <th scope="row"><Link href={`/helpdesk/${r.id}`}>{r.ticketNo}</Link></th>
                <td>{r.subject}</td><td><TicketChip status={r.status} /></td>
                <td>{t(`hd.priority.${r.priority}` as MessageKey)}</td>
                <td className={r.resolutionMissed ? 'erp-danger' : ''}>{f.when(r.resolutionDueAt)}{r.resolutionMissed ? ` · ${t('hd.missed')}` : ''}</td>
              </tr>))}</tbody>
          </table>
        </ScrollRegion>
      ))}
    </section>
  );
}

function Setup({ company }: { company: string }) {
  const { t } = useText();
  const f = useHelpdeskFormat();
  const refusal = useHelpdeskRefusal();
  const { writable } = useShell();
  const toast = useToast();
  const client = useQueryClient();
  const [making, setMaking] = useState<'queue' | 'category' | null>(null);
  const [editing, setEditing] = useState<CategoryRow | null>(null);
  const queues = useQuery({ queryKey: [...HELPDESK_KEY, 'queues', company], queryFn: ({ signal }) => helpdeskApi.queues(company, signal), enabled: !!company });
  const categories = useQuery({ queryKey: [...HELPDESK_KEY, 'categories', company], queryFn: ({ signal }) => helpdeskApi.categories(company, signal), enabled: !!company });
  const retire = useMutation({
    mutationFn: (id: string) => helpdeskApi.retireCategory(id),
    onSuccess: async () => { toast.success(t('hd.setup.retired')); await client.invalidateQueries({ queryKey: HELPDESK_KEY }); },
    onError: (e) => toast.error(refusal(e)),
  });
  return (
    <section className="erp-stack" aria-label={t('hd.tab.setup')}>
      <div className="erp-row">
        <Button variant="primary" isDisabled={!writable || !company} onPress={() => setMaking('queue')}>{t('hd.setup.newQueue')}</Button>
        <Button variant="primary" isDisabled={!writable || !company || !queues.data?.length} onPress={() => setMaking('category')}>{t('hd.setup.newCategory')}</Button>
      </div>
      {(queues.isError || categories.isError) && <ErrorPanel title={t('hd.loadError')} message={refusal(queues.error ?? categories.error)} />}
      <h2>{t('hd.setup.queues')}</h2>
      {queues.data && (queues.data.length === 0 ? <EmptyState title={t('hd.setup.noQueues')} /> : <ul className="erp-stack">{queues.data.map((q) => <li key={q.id}><strong><bdi>{f.name(q.name) || q.code}</bdi></strong><QueueMembers queue={q} /></li>)}</ul>)}
      <h2>{t('hd.setup.categories')}</h2>
      {categories.data && (categories.data.length === 0 ? <EmptyState title={t('hd.setup.noCategories')} /> : (
        <ScrollRegion label={t('hd.setup.categories')}>
          <table className="erp-table">
            <caption className="erp-visually-hidden">{t('hd.setup.categories')}</caption>
            <thead><tr><th scope="col">{t('hd.col.category')}</th><th scope="col">{t('hd.setup.response')}</th><th scope="col">{t('hd.setup.resolution')}</th><th scope="col">{t('hd.setup.basis')}</th><th scope="col" /></tr></thead>
            <tbody>{categories.data.filter((c) => c.status === 'active').map((c) => (
              <tr key={c.id}><th scope="row">{f.name(c.name) || c.code}</th><td className="erp-num">{c.responseHours}</td><td className="erp-num">{c.resolutionHours}</td>
                <td>{t(`hd.basis.${c.hoursBasis}` as MessageKey)}</td>
                <td>
                  <Button variant="quiet" isDisabled={!writable} aria-label={t('hd.setup.changeNamed', { name: f.name(c.name) || c.code })} onPress={() => setEditing(c)}>{t('hd.setup.change')}</Button>
                  <Button variant="quiet" isDisabled={!writable} onPress={() => retire.mutate(c.id)}>{t('hd.setup.retire')}</Button></td></tr>))}</tbody>
          </table>
        </ScrollRegion>
      ))}
      <StandardReplies company={company} categories={categories.data ?? []} />
      {making === 'queue' && <NewQueue company={company} onClose={() => setMaking(null)} />}
      {making === 'category' && <CategoryDialog company={company} queues={queues.data ?? []} onClose={() => setMaking(null)} />}
      {editing && <CategoryDialog company={company} queues={queues.data ?? []} category={editing} onClose={() => setEditing(null)} />}
    </section>
  );
}

function NewQueue({ company, onClose }: { company: string; onClose: () => void }) {
  const { t } = useText();
  const refusal = useHelpdeskRefusal();
  const client = useQueryClient();
  const [code, setCode] = useState('');
  const [en, setEn] = useState('');
  const [ur, setUr] = useState('');
  const save = useMutation({
    mutationFn: () => helpdeskApi.createQueue({ companyId: company, code: code.trim(), name: { en: en.trim(), ...(ur.trim() ? { ur: ur.trim() } : {}) } }),
    onSuccess: async () => { await client.invalidateQueries({ queryKey: HELPDESK_KEY }); onClose(); },
  });
  return (
    <Dialog title={t('hd.setup.newQueue')} isOpen onOpenChange={(o) => { if (!o) onClose(); }}
      actions={(close) => (<><Button variant="quiet" onPress={close}>{t('hd.cancel')}</Button>
        <Button variant="primary" isPending={save.isPending} isDisabled={code.trim() === '' || en.trim() === ''} onPress={() => save.mutate()}>{t('hd.save')}</Button></>)}>
      {save.isError && <Banner tone="danger" title={refusal(save.error)}>{null}</Banner>}
      <TextField label={t('hd.setup.code')} isRequired value={code} onChange={setCode} maxLength={60} />
      <TextField label={t('hd.setup.nameEn')} isRequired value={en} onChange={setEn} maxLength={200} />
      <TextField label={t('hd.setup.nameUr')} value={ur} onChange={setUr} maxLength={200} />
    </Dialog>
  );
}

function CategoryDialog({ company, queues, category, onClose }: { company: string; queues: Array<{ id: string; code: string; name: Record<string, string> }>; category?: CategoryRow; onClose: () => void }) {
  const { t } = useText();
  const f = useHelpdeskFormat();
  const refusal = useHelpdeskRefusal();
  const client = useQueryClient();
  const [code, setCode] = useState(category?.code ?? '');
  const [en, setEn] = useState(category?.name.en ?? '');
  const [ur, setUr] = useState(category?.name.ur ?? '');
  const [queueId, setQueueId] = useState(category?.queueId ?? '');
  const [response, setResponse] = useState(category ? String(category.responseHours) : '');
  const [resolution, setResolution] = useState(category ? String(category.resolutionHours) : '');
  const [basis, setBasis] = useState(category?.hoursBasis ?? 'calendar');
  const save = useMutation({
    mutationFn: () => {
      const values = { name: { en: en.trim(), ...(ur.trim() ? { ur: ur.trim() } : {}) }, queueId, responseHours: wholeNumber(response) ?? 0, resolutionHours: wholeNumber(resolution) ?? 0, hoursBasis: basis };
      return category ? helpdeskApi.updateCategory(category.id, values) : helpdeskApi.createCategory({ companyId: company, code: code.trim(), ...values });
    },
    onSuccess: async () => { await client.invalidateQueries({ queryKey: HELPDESK_KEY }); onClose(); },
  });
  const ready = code.trim() !== '' && en.trim() !== '' && queueId !== '' && wholeNumber(response) !== null && wholeNumber(resolution) !== null;
  const hoursError = (v: string) => (v !== '' && wholeNumber(v) === null ? t('hd.err.whole') : null);
  return (
    <Dialog title={t(category ? 'hd.setup.changeCategory' : 'hd.setup.newCategory')} isOpen onOpenChange={(o) => { if (!o) onClose(); }}
      actions={(close) => (<><Button variant="quiet" onPress={close}>{t('hd.cancel')}</Button>
        <Button variant="primary" isPending={save.isPending} isDisabled={!ready} onPress={() => save.mutate()}>{t('hd.save')}</Button></>)}>
      {save.isError && <Banner tone="danger" title={refusal(save.error)}>{null}</Banner>}
      {!category && <TextField label={t('hd.setup.code')} isRequired value={code} onChange={setCode} maxLength={60} />}
      <TextField label={t('hd.setup.nameEn')} isRequired value={en} onChange={setEn} maxLength={200} />
      <TextField label={t('hd.setup.nameUr')} value={ur} onChange={setUr} maxLength={200} />
      <SelectField label={t('hd.setup.queue')} isRequired options={queues.map((q) => ({ id: q.id, label: f.name(q.name) || q.code }))} value={queueId} onChange={setQueueId} />
      <TextField label={t('hd.setup.response')} isRequired inputMode="numeric" value={response} onChange={setResponse} error={hoursError(response)} />
      <TextField label={t('hd.setup.resolution')} isRequired inputMode="numeric" value={resolution} onChange={setResolution} error={hoursError(resolution)} />
      <SelectField label={t('hd.setup.basis')} options={[{ id: 'calendar', label: t('hd.basis.calendar') }, { id: 'working', label: t('hd.basis.working') }]} value={basis} onChange={setBasis} />
    </Dialog>
  );
}

function ReportTab({ company }: { company: string }) {
  const { t } = useText();
  const refusal = useHelpdeskRefusal();
  const report = useQuery({ queryKey: [...HELPDESK_KEY, 'report', company], queryFn: ({ signal }) => helpdeskApi.report(company, signal), enabled: !!company });
  return (
    <section className="erp-stack" aria-label={t('hd.tab.report')}>
      {report.isPending && <Skeleton lines={4} />}
      {report.isError && <ErrorPanel title={t('hd.loadError')} message={refusal(report.error)} />}
      {report.data && (<>
        <p>{t('hd.report.total', { count: report.data.total })}</p>
        <dl>
          <dt>{t('hd.report.responseRate')}</dt><dd>{report.data.responseHitRate === null ? t('hd.report.none') : `${report.data.responseHitRate}%`}</dd>
          <dt>{t('hd.report.resolutionRate')}</dt><dd>{report.data.resolutionHitRate === null ? t('hd.report.none') : `${report.data.resolutionHitRate}%`}</dd>
          <dt>{t('hd.report.satisfaction')}</dt><dd>{report.data.satisfaction.average === null ? t('hd.report.none') : `${report.data.satisfaction.average} (${report.data.satisfaction.count})`}</dd>
        </dl>
        <h2>{t('hd.report.byStatus')}</h2>
        <ul>{Object.entries(report.data.byStatus).map(([s, n]) => <li key={s}>{t(`hd.status.${s}` as MessageKey)}: {n}</li>)}</ul>
      </>)}
    </section>
  );
}
