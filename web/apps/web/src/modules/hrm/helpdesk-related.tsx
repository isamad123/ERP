// Merging a ticket into another and linking tickets (slice S1.96, FR-HRM-ERL-05): the other ticket is chosen from the queue, never typed as an id. The server decides.
import { useState } from 'react';
import { useMutation, useQueries, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, Link, SelectField, useToast } from '@erp/ui';
import { useText } from '@erp/i18n';
import { helpdeskApi } from '../../api/helpdesk';
import { useShell } from '../../shell/context';
import { HELPDESK_KEY, useHelpdeskRefusal } from './helpdesk-parts';

export default function RelatedTickets({ id, links, live }: { id: string; links: string[]; live: boolean }) {
  const { t } = useText();
  const { writable } = useShell();
  const toast = useToast();
  const refusal = useHelpdeskRefusal();
  const client = useQueryClient();
  const [other, setOther] = useState('');
  const open = useQuery({ queryKey: [...HELPDESK_KEY, 'queue', 'live'], queryFn: ({ signal }) => helpdeskApi.queue('live', signal) });
  const linked = useQueries({ queries: links.map((l) => ({ queryKey: [...HELPDESK_KEY, 'ticket', l], queryFn: ({ signal }: { signal: AbortSignal }) => helpdeskApi.ticket(l, signal) })) });
  const act = useMutation({
    mutationFn: (what: 'merge' | 'link') => (what === 'merge' ? helpdeskApi.merge(id, other) : helpdeskApi.link(id, other)),
    onSuccess: async (_, what) => { setOther(''); toast.success(t(what === 'merge' ? 'hd.rel.merged' : 'hd.rel.linked')); await client.invalidateQueries({ queryKey: HELPDESK_KEY }); },
  });
  const options = (open.data?.items ?? []).filter((r) => r.id !== id && !links.includes(r.id)).map((r) => ({ id: r.id, label: `${r.ticketNo}: ${r.subject}` }));
  return (
    <section className="erp-stack" aria-label={t('hd.rel.title')}>
      <h2>{t('hd.rel.title')}</h2>
      {links.length === 0 ? <p className="erp-muted">{t('hd.rel.none')}</p> : (
        <ul>{links.map((l, i) => <li key={l}><Link href={`/helpdesk/${l}`}>{linked[i]?.data ? `${linked[i].data.ticket.ticketNo}: ${linked[i].data.ticket.subject}` : t('hd.rel.other')}</Link></li>)}</ul>)}
      {open.isError && <Banner tone="danger" title={refusal(open.error)}>{null}</Banner>}
      {act.isError && <Banner tone="danger" title={refusal(act.error)}>{null}</Banner>}
      <SelectField label={t('hd.rel.ticket')} options={options} value={other} onChange={setOther} />
      <div className="erp-row">
        <Button variant="secondary" isDisabled={!writable || !other} onPress={() => act.mutate('link')}>{t('hd.rel.link')}</Button>
        {live && <Button variant="secondary" isDisabled={!writable || !other} onPress={() => act.mutate('merge')}>{t('hd.rel.merge')}</Button>}
      </div>
    </section>
  );
}
