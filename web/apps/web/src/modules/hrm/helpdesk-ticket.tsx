// One helpdesk ticket (slice S1.72c instalment 4; FR-HRM-ERL-05): its thread, the service-level dates, a reply (an agent may also write an internal note, use a canned
// response, take the ticket and move it) and, once resolved, the requester's satisfaction answer. The server decides who may read it; anybody else is told it does not exist.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useParams } from 'react-router';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, CheckboxField, EmptyState, ErrorPanel, Link, PageHeader, SelectField, Skeleton, TextAreaField, TextField, useToast } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { helpdeskApi } from '../../api/helpdesk';
import { useShell } from '../../shell/context';
import { HELPDESK_KEY, TicketChip, useHelpdeskFormat, useHelpdeskRefusal } from './helpdesk-parts';
import RelatedTickets from './helpdesk-related';
import { PROOF_OWNER } from '../../api/attendance-requests';
import { RecordFiles } from './proof-files-record';

export default function HelpdeskTicketScreen() {
  const { id = '' } = useParams();
  const { t } = useText();
  const { can, writable } = useShell();
  const f = useHelpdeskFormat();
  const refusal = useHelpdeskRefusal();
  const toast = useToast();
  const client = useQueryClient();
  const agent = can('hrm.helpdesk.agent') || can('hrm.helpdesk.manage');
  const [text, setText] = useState('');
  const [internal, setInternal] = useState(false);
  const [canned, setCanned] = useState('');
  const detail = useQuery({ queryKey: [...HELPDESK_KEY, 'ticket', id], queryFn: ({ signal }) => helpdeskApi.ticket(id, signal) });
  const cannedList = useQuery({ queryKey: [...HELPDESK_KEY, 'canned'], queryFn: ({ signal }) => helpdeskApi.canned(undefined, signal), enabled: agent });
  const notes = agent && detail.data?.internalNotes === true; // never on one's own request: there the server neither shows nor takes one
  useDocumentTitle(detail.data?.ticket.ticketNo ?? t('hd.title'));
  const refresh = () => client.invalidateQueries({ queryKey: HELPDESK_KEY });
  const reply = useMutation({
    mutationFn: () => helpdeskApi.reply(id, { body: text.trim(), internal: notes && internal, ...(canned ? { cannedCode: canned } : {}) }),
    onSuccess: async () => { setText(''); setInternal(false); setCanned(''); toast.success(t('hd.ticket.sent')); await refresh(); },
    onError: (e) => toast.error(refusal(e)),
  });
  const move = useMutation({ mutationFn: (status: string) => helpdeskApi.setStatus(id, status), onSuccess: refresh, onError: (e) => toast.error(refusal(e)) });
  const take = useMutation({ mutationFn: () => helpdeskApi.assign(id), onSuccess: refresh, onError: (e) => toast.error(refusal(e)) });
  if (detail.isError && detail.error instanceof ApiProblem && detail.error.status === 404) {
    return <div className="erp-page"><PageHeader title={t('hd.title')} /><EmptyState title={t('hd.ticket.missing')} /></div>;
  }
  const data = detail.data;
  const live = data && (data.ticket.status === 'open' || data.ticket.status === 'pending_requester');
  const pickCanned = (code: string) => {
    setCanned(code);
    const row = cannedList.data?.find((c) => c.code === code);
    if (row) setText(f.name(row.body));
  };
  return (
    <div className="erp-page">
      <PageHeader title={data ? `${data.ticket.ticketNo}: ${data.ticket.subject}` : t('hd.title')} description={data ? undefined : t('hd.description')} />
      <div className="erp-stack">
        <Link href={agent ? '/helpdesk/queue' : '/helpdesk'}>{t('hd.back')}</Link>
        {detail.isPending && <Skeleton lines={5} />}
        {detail.isError && <ErrorPanel title={t('hd.loadError')} message={refusal(detail.error)} />}
        {data && (<>
          <div className="erp-row"><TicketChip status={data.ticket.status} />
            <span>{t(`hd.priority.${data.ticket.priority}` as MessageKey)}</span>
            <span>{t('hd.ticket.opened', { at: f.when(data.ticket.openedAt) })}</span></div>
          {agent && (<div className="erp-row">
            <span className={data.ticket.responseMissed ? 'erp-danger' : ''}>{t('hd.ticket.responseDue', { at: f.when(data.ticket.responseDueAt) })}</span>
            <span className={data.ticket.resolutionMissed ? 'erp-danger' : ''}>{t('hd.ticket.resolutionDue', { at: f.when(data.ticket.resolutionDueAt) })}</span></div>)}
          <section aria-label={t('hd.ticket.thread')} className="erp-stack">
            {data.messages.map((m) => (
              <article key={m.id} className="erp-card">
                <p className="erp-small erp-muted">{t(`hd.msg.${m.kind}` as MessageKey)} · {f.when(m.capturedAt)}</p>
                <p style={{ whiteSpace: 'pre-wrap' }}>{m.body}</p>
              </article>))}
          </section>
          <RecordFiles owner={PROOF_OWNER.ticket} ownerId={id} canAdd={data.ticket.status !== 'closed' && data.ticket.status !== 'merged'} name={data.ticket.ticketNo} note={agent ? t('hd.ticket.filesSeen') : undefined} />
          {live && (
            <section className="erp-stack" aria-label={t('hd.ticket.reply')}>
              {agent && cannedList.data && cannedList.data.length > 0 && (
                <SelectField label={t('hd.ticket.canned')} options={[{ id: '', label: t('hd.none') }, ...cannedList.data.map((c) => ({ id: c.code, label: f.name(c.title) || c.code }))]} value={canned} onChange={pickCanned} />)}
              <TextAreaField label={t('hd.ticket.reply')} value={text} onChange={setText} maxLength={20000} />
              {notes && <CheckboxField label={t('hd.ticket.internal')} isSelected={internal} onChange={setInternal} />}
              <div className="erp-row">
                <Button variant="primary" isDisabled={!writable || text.trim() === ''} isPending={reply.isPending} onPress={() => reply.mutate()}>{t('hd.ticket.send')}</Button>
                {agent && <Button variant="quiet" isDisabled={!writable} onPress={() => take.mutate()}>{t('hd.ticket.take')}</Button>}
                {agent && data.ticket.status === 'open' && <Button variant="quiet" isDisabled={!writable} onPress={() => move.mutate('pending_requester')}>{t('hd.ticket.wait')}</Button>}
                {agent && data.ticket.status === 'pending_requester' && <Button variant="quiet" isDisabled={!writable} onPress={() => move.mutate('open')}>{t('hd.ticket.reopen')}</Button>}
                {agent && <Button variant="quiet" isDisabled={!writable} onPress={() => move.mutate('resolved')}>{t('hd.ticket.resolve')}</Button>}
              </div>
            </section>)}
          {agent && <RelatedTickets id={id} links={data.links} live={!!live} />}
          {data.ticket.status === 'resolved' && !data.rating && !agent && <Rating id={id} />}
          {data.rating && <p role="status">{t('hd.rating.thanks', { score: data.rating.score })}</p>}
        </>)}
      </div>
    </div>
  );
}

function Rating({ id }: { id: string }) {
  const { t } = useText();
  const toast = useToast();
  const refusal = useHelpdeskRefusal();
  const client = useQueryClient();
  const [score, setScore] = useState('');
  const [comment, setComment] = useState('');
  const rate = useMutation({
    mutationFn: () => helpdeskApi.rate(id, { score: Number(score), ...(comment.trim() ? { comment: comment.trim() } : {}) }),
    onSuccess: async () => { toast.success(t('hd.rating.sent')); await client.invalidateQueries({ queryKey: HELPDESK_KEY }); },
  });
  return (
    <section className="erp-stack" aria-label={t('hd.rating.title')}>
      <h2>{t('hd.rating.title')}</h2>
      {rate.isError && <Banner tone="danger" title={refusal(rate.error)}>{null}</Banner>}
      <SelectField label={t('hd.rating.score')} options={[1, 2, 3, 4, 5].map((n) => ({ id: String(n), label: String(n) }))} value={score} onChange={setScore} />
      <TextField label={t('hd.rating.comment')} value={comment} onChange={setComment} maxLength={2000} />
      <Button variant="primary" isDisabled={score === ''} isPending={rate.isPending} onPress={() => rate.mutate()}>{t('hd.rating.send')}</Button>
    </section>
  );
}
