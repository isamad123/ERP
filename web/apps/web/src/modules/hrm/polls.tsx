// Polls (slice S1.72f over S1.72c; FR-HRM-ERL-06): vote in the open polls that ask me, and for HR the drafts, opening, closing and results. An anonymous poll's result is read only
// after it has closed and only when enough people voted; both rules are the server's. The address /polls/<id> is the link of the notice. A vote is never kept or logged here.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useParams } from 'react-router';
import { Plus, X } from 'lucide-react';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, CheckboxField, Dialog, EmptyState, ErrorPanel, IconButton, Link, PageHeader, RadioGroupField, ScrollRegion, Skeleton, StatusChip, Tabs, TextField, useToast, type Status } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { useAnswerWords, useChange } from '../../app/answer';
import { engagementApi, type MyPoll, type Poll } from '../../api/engagement';
import { useShell } from '../../shell/context';
import { DateInput } from '../hr/policies-common';
import { audienceOf, choicesOf, filled } from './engagement-model';
import { AudienceField, Confirm, ENGAGEMENT_KEY, conditionsOf, draftsOf, useCompanyField, useFormat, useRefusal } from './engagement-parts';

const KEY = [...ENGAGEMENT_KEY, 'polls'] as const;
const TONE: Record<string, Status> = { draft: 'draft', open: 'active', closed: 'inactive' };

export default function PollsScreen() {
  const { t } = useText();
  const { can } = useShell();
  const { id } = useParams();
  const [tab, setTab] = useState('');
  useDocumentTitle(t('eng.poll.title'));
  const vote = can('hrm.polls.vote');
  const manage = can('hrm.polls.manage');
  if (!vote && !manage) return <div className="erp-page"><PageHeader title={t('eng.poll.title')} /><EmptyState title={t('eng.denied')} /></div>;
  if (id) return <div className="erp-page"><PageHeader title={t('eng.poll.title')} /><div className="erp-stack"><Link href="/polls">{t('eng.poll.all')}</Link>{vote ? <Mine only={id} /> : <EmptyState title={t('eng.denied')} />}</div></div>;
  const tabs = [
    ...(vote ? [{ id: 'mine', title: t('eng.tab.mine'), content: <Mine /> }] : []),
    ...(manage ? [{ id: 'manage', title: t('eng.tab.manage'), content: <Manage /> }] : []),
  ];
  return (
    <div className="erp-page">
      <PageHeader title={t('eng.poll.title')} description={t('eng.poll.description')} />
      {tabs.length > 1 ? <Tabs label={t('eng.tabs')} selectedKey={tab || (tabs[0]?.id ?? '')} onSelectionChange={(k) => setTab(String(k))} tabs={tabs} /> : tabs[0]?.content}
    </div>
  );
}

function Mine({ only }: { only?: string }) {
  const { t } = useText();
  const refusal = useRefusal();
  const list = useQuery({ queryKey: [...KEY, 'mine'], queryFn: ({ signal }) => engagementApi.myPolls(signal) });
  const shown = (list.data ?? []).filter((p) => !only || p.poll.id === only);
  return (
    <div className="erp-stack">
      {list.isPending && <Skeleton lines={5} />}
      {list.isError && <ErrorPanel title={t('eng.loadError')} message={refusal(list.error)} />}
      {list.data && shown.length === 0 && <EmptyState title={only ? t('eng.poll.gone') : t('eng.poll.empty')} />}
      {shown.map((p) => <VoteCard key={p.poll.id} item={p} />)}
    </div>
  );
}

function VoteCard({ item }: { item: MyPoll }) {
  const { t } = useText();
  const { writable } = useShell();
  const f = useFormat();
  const toast = useToast();
  const refusal = useRefusal();
  const client = useQueryClient();
  const [chosen, setChosen] = useState<string[]>([]);
  const poll = item.poll;
  const send = useMutation({
    mutationFn: () => engagementApi.vote(poll.id, chosen),
    gcTime: 0,
    onSuccess: async () => { setChosen([]); toast.success(t('eng.poll.voted.done')); await client.invalidateQueries({ queryKey: KEY }); },
    onError: async () => { await client.invalidateQueries({ queryKey: KEY }); },
  });
  return (
    <article className="erp-card erp-eng-card erp-stack" aria-label={poll.question}>
      <h2 dir="auto">{poll.question}</h2>
      <p className="erp-small erp-muted">{t('eng.poll.closes', { date: f.date(poll.closesOn) })} · {poll.anonymous ? t('eng.poll.anonymous.note') : t('eng.poll.named.note')}</p>
      {send.isError && <Banner tone="danger" title={refusal(send.error)}>{null}</Banner>}
      {item.voted ? <p>{t('eng.poll.voted')}</p> : (<>
        {poll.multiple ? (
          <fieldset className="erp-fieldset">
            <legend className="erp-label">{t('eng.poll.chooseMany')}</legend>
            {poll.options.map((o) => <CheckboxField key={o.code} label={o.text} isSelected={chosen.includes(o.code)} onChange={(on) => setChosen(on ? [...chosen, o.code] : chosen.filter((c) => c !== o.code))} />)}
          </fieldset>
        ) : (
          <RadioGroupField label={t('eng.poll.chooseOne')} options={poll.options.map((o) => ({ id: o.code, label: o.text }))} value={chosen[0] ?? ''} onChange={(code) => setChosen([code])} />
        )}
        <div><Button variant="primary" isDisabled={!writable || chosen.length === 0} isPending={send.isPending} onPress={() => send.mutate()}>{t('eng.poll.vote')}</Button></div>
      </>)}
    </article>
  );
}

function Manage() {
  const { t } = useText();
  const { writable } = useShell();
  const f = useFormat();
  const refusal = useRefusal();
  const { company, field } = useCompanyField();
  const [making, setMaking] = useState<Poll | 'new' | null>(null);
  const [removing, setRemoving] = useState<Poll | null>(null);
  const [opening, setOpening] = useState<Poll | null>(null);
  const [closing, setClosing] = useState<Poll | null>(null);
  const [results, setResults] = useState<Poll | null>(null);
  const list = useQuery({ queryKey: [...KEY, 'manage', company], queryFn: ({ signal }) => engagementApi.polls(company, signal), enabled: !!company });
  return (
    <div className="erp-stack">
      {field}
      <div><Button variant="primary" isDisabled={!writable || !company} onPress={() => setMaking('new')}>{t('eng.poll.new')}</Button></div>
      {list.isPending && <Skeleton lines={4} />}
      {list.isError && <ErrorPanel title={t('eng.loadError')} message={refusal(list.error)} />}
      {list.data && (list.data.length === 0 ? <EmptyState title={t('eng.poll.manage.empty')} /> : (
        <ScrollRegion label={t('eng.poll.title')}>
          <table className="erp-table erp-eng-table">
            <caption className="erp-visually-hidden">{t('eng.poll.title')}</caption>
            <thead><tr>
              <th scope="col">{t('eng.poll.col.question')}</th><th scope="col">{t('eng.col.status')}</th><th scope="col">{t('eng.col.closes')}</th><th scope="col">{t('eng.col.actions')}</th>
            </tr></thead>
            <tbody>{list.data.map((p) => (
              <tr key={p.id}>
                <th scope="row"><bdi>{p.question}</bdi></th>
                <td><StatusChip status={TONE[p.status] ?? 'info'} label={t(`eng.status.${p.status}` as MessageKey)} /></td>
                <td>{f.date(p.closesOn)}</td>
                <td><div className="erp-row erp-wrap">
                  {p.status === 'draft' && <><Button variant="quiet" isDisabled={!writable} onPress={() => setOpening(p)}>{t('eng.open')}</Button>
                    <Button variant="quiet" isDisabled={!writable} onPress={() => setMaking(p)}>{t('eng.edit')}</Button>
                    <Button variant="quiet" isDisabled={!writable} onPress={() => setRemoving(p)}>{t('eng.delete')}</Button></>}
                  {p.status === 'open' && <Button variant="quiet" isDisabled={!writable} onPress={() => setClosing(p)}>{t('eng.closeIt')}</Button>}
                  {(p.status === 'closed' || (p.status === 'open' && !p.anonymous)) && <Button variant="quiet" onPress={() => setResults(p)}>{t('eng.results')}</Button>}
                </div></td>
              </tr>))}</tbody>
          </table>
        </ScrollRegion>
      ))}
      {making && <PollForm company={company} draft={making === 'new' ? null : making} onClose={() => setMaking(null)} />}
      {removing && <Confirm title={t('eng.delete')} text={t('eng.delete.text', { title: removing.question })} confirm={t('eng.delete')} send={() => engagementApi.deletePoll(removing.id, removing.rowVersion)} done={t('eng.deleted')} invalidate={KEY} onClose={() => setRemoving(null)} />}
      {opening && <Confirm title={t('eng.open')} text={t('eng.poll.open.text', { title: opening.question })} confirm={t('eng.open')} send={() => engagementApi.openPoll(opening.id, opening.rowVersion)} done={t('eng.poll.opened.done')} invalidate={KEY} onClose={() => setOpening(null)} />}
      {closing && <Confirm title={t('eng.closeIt')} text={t('eng.poll.close.text', { title: closing.question })} confirm={t('eng.closeIt')} send={() => engagementApi.closePoll(closing.id)} done={t('eng.poll.closed.done')} invalidate={KEY} onClose={() => setClosing(null)} />}
      {results && <Results poll={results} onClose={() => setResults(null)} />}
    </div>
  );
}

function PollForm({ company, draft, onClose }: { company: string; draft: Poll | null; onClose: () => void }) {
  const { t } = useText();
  const { writable } = useShell();
  const toast = useToast();
  const words = useAnswerWords(t('eng.error.generic'));
  const client = useQueryClient();
  const [question, setQuestion] = useState(draft?.question ?? '');
  const [options, setOptions] = useState(draft ? draft.options.map((o) => o.text) : ['', '']);
  const [multiple, setMultiple] = useState(draft?.multiple ?? false);
  const [anonymous, setAnonymous] = useState(draft?.anonymous ?? true);
  const [closesOn, setClosesOn] = useState<string | null>(draft?.closesOn ?? null);
  const [conditions, setConditions] = useState(() => draftsOf(draft?.audienceRule ?? null));
  const reread = () => client.invalidateQueries({ queryKey: KEY });
  const change = useChange(words, reread);
  const send = () => {
    const body = { companyId: company, question: question.trim(), options: choicesOf(options), multiple, anonymous, audienceRule: audienceOf(conditionsOf(conditions)), closesOn: closesOn ?? '' };
    return draft ? engagementApi.updatePoll(draft.id, { ...body, rowVersion: draft.rowVersion }) : engagementApi.createPoll(body);
  };
  const save = () => void change.run(send, async () => { toast.success(t('eng.saved')); await reread(); onClose(); });
  return (
    <Dialog title={draft ? t('eng.edit') : t('eng.poll.new')} isOpen onOpenChange={(open) => { if (!open && !change.busy) onClose(); }}
      actions={(close) => (<>
        <Button variant="quiet" isDisabled={change.busy} onPress={close}>{t('eng.cancel')}</Button>
        <Button variant="primary" isPending={change.busy} isDisabled={!writable || question.trim() === '' || filled(options).length < 2 || !closesOn} onPress={save}>{t('eng.save')}</Button>
      </>)}>
      {change.problem && <Banner tone="danger" title={change.problem}>{null}</Banner>}
      <TextField label={t('eng.poll.field.question')} isRequired value={question} onChange={setQuestion} maxLength={500} />
      <fieldset className="erp-fieldset">
        <legend className="erp-label">{t('eng.poll.field.options')}</legend>
        {options.map((value, i) => (
          <div key={i} className="erp-row">
            <TextField label={t('eng.option', { number: i + 1 })} value={value} maxLength={200} onChange={(v) => setOptions(options.map((o, j) => (j === i ? v : o)))} />
            {options.length > 2 && <IconButton label={t('eng.option.remove', { number: i + 1 })} icon={<X size={16} aria-hidden="true" />} onPress={() => setOptions(options.filter((_, j) => j !== i))} />}
          </div>))}
        {options.length < 20 && <Button variant="secondary" icon={<Plus size={16} aria-hidden="true" />} onPress={() => setOptions([...options, ''])}>{t('eng.option.add')}</Button>}
      </fieldset>
      <CheckboxField label={t('eng.poll.field.multiple')} isSelected={multiple} onChange={setMultiple} />
      <CheckboxField label={t('eng.poll.field.anonymous')} help={t('eng.poll.field.anonymous.help')} isSelected={anonymous} onChange={setAnonymous} />
      <DateInput label={t('eng.col.closes')} isRequired value={closesOn} onChange={setClosesOn} />
      {anonymous && <Banner tone="info" title={t('eng.audience.compare')}>{null}</Banner>}
      <AudienceField legend={t('eng.audience')} companyId={company} conditions={conditions} onChange={setConditions} />
    </Dialog>
  );
}

function Results({ poll, onClose }: { poll: Poll; onClose: () => void }) {
  const { t } = useText();
  const f = useFormat();
  const refusal = useRefusal();
  const data = useQuery({ queryKey: [...KEY, 'results', poll.id], queryFn: ({ signal }) => engagementApi.pollResults(poll.id, signal), gcTime: 0, refetchOnMount: 'always' });
  const r = data.data;
  return (
    <Dialog title={`${t('eng.results')}: ${poll.question}`} isOpen onOpenChange={(open) => { if (!open) onClose(); }} actions={(close) => <Button variant="quiet" onPress={close}>{t('eng.close')}</Button>}>
      {data.isPending && <Skeleton lines={4} />}
      {data.isError && <ErrorPanel title={t('eng.loadError')} message={refusal(data.error)} />}
      {r && (r.shown ? (
        <div className="erp-stack">
          <p>{t('eng.responses', { done: f.count(r.responses ?? 0), all: f.count(r.asked) })} ({t('eng.percent', { percent: f.exact(r.responseRate ?? '0') })})</p>
          <ScrollRegion label={t('eng.results')}>
            <table className="erp-table erp-eng-table">
              <caption className="erp-visually-hidden">{t('eng.results')}</caption>
              <thead><tr><th scope="col">{t('eng.poll.field.options')}</th><th scope="col">{t('eng.col.count')}</th><th scope="col">{t('eng.col.share')}</th></tr></thead>
              <tbody>{r.options.map((o) => <tr key={o.code}><th scope="row"><bdi>{o.text}</bdi></th><td>{f.count(o.count)}</td><td>{t('eng.percent', { percent: f.exact(o.percent) })}</td></tr>)}</tbody>
            </table>
          </ScrollRegion>
        </div>
      ) : <Banner tone="info" title={t('eng.hidden.group')}>{null}</Banner>)}
    </Dialog>
  );
}
