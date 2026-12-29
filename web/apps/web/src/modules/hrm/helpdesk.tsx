// The helpdesk for an employee (slice S1.72c instalment 4; FR-HRM-ERL-05, -08): one's own requests, a new request with the knowledge-base articles that may already answer it,
// and the knowledge base. Only the person's own tickets: the server answers for the signed-in user. Nothing is kept in browser storage.
import { useDeferredValue, useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useNavigate } from 'react-router';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, Dialog, EmptyState, ErrorPanel, Link, PageHeader, ScrollRegion, SelectField, Skeleton, Tabs, TextAreaField, TextField, useToast } from '@erp/ui';
import { useText } from '@erp/i18n';
import { helpdeskApi } from '../../api/helpdesk';
import { useShell } from '../../shell/context';
import { HELPDESK_KEY, TicketChip, useHelpdeskFormat, useHelpdeskRefusal } from './helpdesk-parts';
import { useCompanyChoice } from './live-parts';
import { RichTextView } from '../recruitment/rich-text';
import { PROOF_OWNER } from '../../api/attendance-requests';
import { ProofPicker, UploadProgress, useProofUploads } from './proof-files';
import './requests-messages';

export default function HelpdeskScreen() {
  const { t } = useText();
  const { can, writable } = useShell();
  const [tab, setTab] = useState<string>('mine');
  const [asking, setAsking] = useState(false);
  useDocumentTitle(t('hd.title'));
  if (!can('hrm.helpdesk.read_own')) return <div className="erp-page"><PageHeader title={t('hd.title')} /><EmptyState title={t('hd.denied')} /></div>;
  return (
    <div className="erp-page">
      <PageHeader title={t('hd.title')} description={t('hd.description')}
        actions={<Button variant="primary" isDisabled={!writable} onPress={() => setAsking(true)}>{t('hd.new')}</Button>} />
      <div className="erp-stack">
        <Tabs label={t('hd.tabs')} selectedKey={tab} onSelectionChange={(k) => setTab(String(k))} tabs={[
          { id: 'mine', title: t('hd.tab.mine'), content: <MyRequests /> },
          { id: 'kb', title: t('hd.tab.kb'), content: <KnowledgeBase /> },
        ]} />
      </div>
      {asking && <NewRequest onClose={() => setAsking(false)} />}
    </div>
  );
}

function MyRequests() {
  const { t } = useText();
  const f = useHelpdeskFormat();
  const refusal = useHelpdeskRefusal();
  const list = useQuery({ queryKey: [...HELPDESK_KEY, 'mine'], queryFn: ({ signal }) => helpdeskApi.mine(signal) });
  const caption = t('hd.tab.mine');
  return (
    <section className="erp-stack" aria-label={caption}>
      {list.isPending && <Skeleton lines={4} />}
      {list.isError && <ErrorPanel title={t('hd.loadError')} message={refusal(list.error)} />}
      {list.data && (list.data.length === 0 ? <EmptyState title={t('hd.mine.empty')} /> : (
        <ScrollRegion label={caption}>
          <table className="erp-table">
            <caption className="erp-visually-hidden">{caption}</caption>
            <thead><tr>
              <th scope="col">{t('hd.col.no')}</th><th scope="col">{t('hd.col.subject')}</th><th scope="col">{t('hd.col.status')}</th><th scope="col">{t('hd.col.opened')}</th>
            </tr></thead>
            <tbody>{list.data.map((r) => (
              <tr key={r.id}>
                <th scope="row"><Link href={`/helpdesk/${r.id}`}>{r.ticketNo}</Link></th>
                <td>{r.subject}</td><td><TicketChip status={r.status} /></td><td>{f.when(r.openedAt)}</td>
              </tr>))}</tbody>
          </table>
        </ScrollRegion>
      ))}
    </section>
  );
}

function NewRequest({ onClose }: { onClose: () => void }) {
  const { t } = useText();
  const toast = useToast();
  const f = useHelpdeskFormat();
  const refusal = useHelpdeskRefusal();
  const client = useQueryClient();
  const navigate = useNavigate();
  const { company } = useCompanyChoice();
  const [categoryId, setCategoryId] = useState('');
  const [subject, setSubject] = useState('');
  const [body, setBody] = useState('');
  const deferred = useDeferredValue(subject.trim());
  const uploads = useProofUploads(PROOF_OWNER.ticket);
  const [made, setMade] = useState<string | null>(null);
  const finish = (ticket: string) => { onClose(); navigate(`/helpdesk/${ticket}`); };
  const categories = useQuery({ queryKey: [...HELPDESK_KEY, 'categories', company], queryFn: ({ signal }) => helpdeskApi.categories(company, signal) });
  const suggestions = useQuery({ queryKey: [...HELPDESK_KEY, 'suggest', deferred], queryFn: ({ signal }) => helpdeskApi.suggestions(deferred, signal), enabled: deferred.length >= 4 });
  const send = useMutation({
    mutationFn: () => helpdeskApi.create({ categoryId, subject: subject.trim(), body: body.trim() }),
    onSuccess: async (answer) => {
      toast.success(t('hd.new.sent'));
      await client.invalidateQueries({ queryKey: HELPDESK_KEY });
      if (uploads.files.length > 0) {
        setMade(answer.id);
        if (!(await uploads.start(answer.id))) return;
      }
      finish(answer.id);
    },
  });
  const options = (categories.data ?? []).filter((c) => c.status === 'active').map((c) => ({ id: c.id, label: f.name(c.name) || c.code }));
  return (
    <Dialog title={t('hd.new')} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => made ? null : (<>
        <Button variant="quiet" onPress={close}>{t('hd.cancel')}</Button>
        <Button variant="primary" isPending={send.isPending} isDisabled={!categoryId || subject.trim() === '' || body.trim() === ''} onPress={() => send.mutate()}>{t('hd.new.send')}</Button>
      </>)}>
      {send.isError && <Banner tone="danger" title={refusal(send.error)}>{null}</Banner>}
      {made ? <UploadProgress uploads={uploads} onRetry={() => { void uploads.retry().then((ok) => { if (ok) finish(made); }); }} onClose={() => finish(made)} /> : <>
      <SelectField label={t('hd.new.category')} isRequired options={options} value={categoryId} onChange={setCategoryId} />
      <TextField label={t('hd.new.subject')} isRequired value={subject} onChange={setSubject} maxLength={200} />
      {suggestions.data && suggestions.data.length > 0 && (
        <div role="status"><p className="erp-small erp-muted">{t('hd.new.suggest')}</p>
          <ul>{suggestions.data.map((s) => <li key={s.code}><Link href={`/helpdesk?article=${encodeURIComponent(s.code)}`}>{s.title}</Link></li>)}</ul></div>)}
      <TextAreaField label={t('hd.new.body')} isRequired value={body} onChange={setBody} maxLength={20000} />
      <ProofPicker uploads={uploads} isDisabled={send.isPending} />
      </>}
    </Dialog>
  );
}

function KnowledgeBase() {
  const { t } = useText();
  const f = useHelpdeskFormat();
  const refusal = useHelpdeskRefusal();
  const { company } = useCompanyChoice();
  const [search, setSearch] = useState('');
  const [open, setOpen] = useState(() => new URLSearchParams(window.location.search).get('article') ?? '');
  const deferred = useDeferredValue(search.trim());
  const list = useQuery({ queryKey: [...HELPDESK_KEY, 'kb', company, deferred], queryFn: ({ signal }) => helpdeskApi.articles(company, deferred || undefined, signal) });
  return (
    <section className="erp-stack" aria-label={t('hd.tab.kb')}>
      <TextField label={t('hd.kb.search')} value={search} onChange={setSearch} />
      {list.isPending && <Skeleton lines={3} />}
      {list.isError && <ErrorPanel title={t('hd.loadError')} message={refusal(list.error)} />}
      {list.data && (list.data.length === 0 ? <EmptyState title={t('hd.kb.empty')} /> : (
        <ul>{list.data.map((a) => (
          <li key={a.code}><Button variant="quiet" onPress={() => setOpen(a.code)}>{f.name(a.titles) || a.code}</Button></li>))}</ul>
      ))}
      {open && <ArticleView code={open} onClose={() => setOpen('')} />}
    </section>
  );
}

function ArticleView({ code, onClose }: { code: string; onClose: () => void }) {
  const { t } = useText();
  const refusal = useHelpdeskRefusal();
  const toast = useToast();
  const article = useQuery({ queryKey: [...HELPDESK_KEY, 'article', code], queryFn: ({ signal }) => helpdeskApi.article(code, undefined, signal) });
  const vote = useMutation({ mutationFn: (helpful: boolean) => helpdeskApi.vote(code, helpful), onSuccess: () => toast.success(t('hd.kb.voted')), onError: (e) => toast.error(refusal(e)) });
  return (
    <Dialog title={article.data?.title ?? t('hd.tab.kb')} isOpen onOpenChange={(o) => { if (!o) onClose(); }} actions={(close) => <Button variant="quiet" onPress={close}>{t('hd.close')}</Button>}>
      {article.isPending && <Skeleton lines={4} />}
      {article.isError && <ErrorPanel title={t('hd.loadError')} message={refusal(article.error)} />}
      {article.data && (<>
        <RichTextView html={article.data.body} />
        <div className="erp-row"><span>{t('hd.kb.helpful')}</span>
          <Button variant="quiet" onPress={() => vote.mutate(true)}>{t('hd.yes')}</Button><Button variant="quiet" onPress={() => vote.mutate(false)}>{t('hd.no')}</Button></div>
      </>)}
    </Dialog>
  );
}
