// Announcements (slice S1.72f over S1.72c; FR-HRM-ERL-06, NTF-13): what is addressed to me with the acknowledgement, and for HR the drafts, scheduling, audience, publishing,
// withdrawing and who has acknowledged. A published announcement never changes (FR-XM-05). The address /announcements/<id> is the link of the notice.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useParams } from 'react-router';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, CheckboxField, Dialog, EmptyState, ErrorPanel, Link, PageHeader, ScrollRegion, Skeleton, StatusChip, Tabs, TextAreaField, TextField, useToast, type Status } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { engagementApi, type Announcement, type MyAnnouncement } from '../../api/engagement';
import { useShell } from '../../shell/context';
import { RichTextView } from '../recruitment/rich-text';
import { DateInput } from '../hr/policies-common';
import { audienceOf, dayMoment, fromBody, momentDay, toBody } from './engagement-model';
import { AudienceField, Confirm, ENGAGEMENT_KEY, conditionsOf, draftsOf, useCompanyField, useFormat, useRefusal } from './engagement-parts';

const KEY = [...ENGAGEMENT_KEY, 'announcements'] as const;
const TONE: Record<string, Status> = { draft: 'draft', published: 'approved', withdrawn: 'rejected' };

export default function AnnouncementsScreen() {
  const { t } = useText();
  const { can } = useShell();
  const { id } = useParams();
  const [tab, setTab] = useState('');
  useDocumentTitle(t('eng.ann.title'));
  const read = can('hrm.announcements.read');
  const manage = can('hrm.announcements.manage');
  if (!read && !manage) return <div className="erp-page"><PageHeader title={t('eng.ann.title')} /><EmptyState title={t('eng.denied')} /></div>;
  if (id) return <div className="erp-page"><PageHeader title={t('eng.ann.title')} /><div className="erp-stack"><Link href="/announcements">{t('eng.ann.all')}</Link>{read ? <Mine only={id} /> : <EmptyState title={t('eng.denied')} />}</div></div>;
  const tabs = [
    ...(read ? [{ id: 'mine', title: t('eng.tab.mine'), content: <Mine /> }] : []),
    ...(manage ? [{ id: 'manage', title: t('eng.tab.manage'), content: <Manage /> }] : []),
  ];
  return (
    <div className="erp-page">
      <PageHeader title={t('eng.ann.title')} description={t('eng.ann.description')} />
      {tabs.length > 1 ? <Tabs label={t('eng.tabs')} selectedKey={tab || (tabs[0]?.id ?? '')} onSelectionChange={(k) => setTab(String(k))} tabs={tabs} /> : tabs[0]?.content}
    </div>
  );
}

function Mine({ only }: { only?: string }) {
  const { t } = useText();
  const refusal = useRefusal();
  const list = useQuery({ queryKey: [...KEY, 'mine'], queryFn: ({ signal }) => engagementApi.myAnnouncements(signal) });
  const shown = (list.data ?? []).filter((a) => !only || a.id === only);
  return (
    <div className="erp-stack">
      {list.isPending && <Skeleton lines={5} />}
      {list.isError && <ErrorPanel title={t('eng.loadError')} message={refusal(list.error)} />}
      {list.data && shown.length === 0 && <EmptyState title={only ? t('eng.ann.gone') : t('eng.ann.empty')} />}
      {shown.map((a) => <MineCard key={a.id} item={a} />)}
    </div>
  );
}

function MineCard({ item }: { item: MyAnnouncement }) {
  const { t } = useText();
  const { writable } = useShell();
  const f = useFormat();
  const toast = useToast();
  const refusal = useRefusal();
  const client = useQueryClient();
  const acknowledge = useMutation({
    mutationFn: () => engagementApi.acknowledge(item.id),
    onSuccess: async () => { toast.success(t('eng.ann.acknowledged.done')); await client.invalidateQueries({ queryKey: KEY }); },
    onError: (e) => toast.error(refusal(e)),
  });
  return (
    <article className="erp-card erp-eng-card erp-stack" aria-label={item.title}>
      <h2 dir="auto">{item.title}</h2>
      <p className="erp-row erp-wrap erp-small erp-muted">
        {item.critical && <StatusChip status="blocked" label={t('eng.ann.critical')} />}
        <span>{t('eng.ann.publishedOn', { date: f.day(item.publishedAt) })}</span>
      </p>
      <div dir="auto"><RichTextView html={item.body} /></div>
      {item.requiresAck && (item.acknowledgedAt
        ? <p className="erp-small">{t('eng.ann.acknowledged', { date: f.day(item.acknowledgedAt) })}</p>
        : <div><Button variant="primary" isDisabled={!writable} isPending={acknowledge.isPending} onPress={() => acknowledge.mutate()}>{t('eng.ann.acknowledge')}</Button></div>)}
    </article>
  );
}

function Manage() {
  const { t } = useText();
  const { writable } = useShell();
  const f = useFormat();
  const refusal = useRefusal();
  const { company, field } = useCompanyField();
  const [editing, setEditing] = useState<Announcement | 'new' | null>(null);
  const [publishing, setPublishing] = useState<Announcement | null>(null);
  const [withdrawing, setWithdrawing] = useState<Announcement | null>(null);
  const [tracking, setTracking] = useState<Announcement | null>(null);
  const list = useQuery({ queryKey: [...KEY, 'manage', company], queryFn: ({ signal }) => engagementApi.announcements(company, signal), enabled: !!company });
  return (
    <div className="erp-stack">
      {field}
      <div><Button variant="primary" isDisabled={!writable || !company} onPress={() => setEditing('new')}>{t('eng.ann.new')}</Button></div>
      {list.isPending && <Skeleton lines={4} />}
      {list.isError && <ErrorPanel title={t('eng.loadError')} message={refusal(list.error)} />}
      {list.data && (list.data.length === 0 ? <EmptyState title={t('eng.ann.manage.empty')} /> : (
        <ScrollRegion label={t('eng.ann.title')}>
          <table className="erp-table erp-eng-table">
            <caption className="erp-visually-hidden">{t('eng.ann.title')}</caption>
            <thead><tr>
              <th scope="col">{t('eng.col.title')}</th><th scope="col">{t('eng.col.status')}</th><th scope="col">{t('eng.ann.col.acknowledged')}</th><th scope="col">{t('eng.col.actions')}</th>
            </tr></thead>
            <tbody>{list.data.map((a) => (
              <tr key={a.id}>
                <th scope="row"><bdi>{a.title}</bdi></th>
                <td><StatusChip status={TONE[a.status] ?? 'info'} label={t(`eng.ann.status.${a.status}` as MessageKey)} />
                  {a.status === 'draft' && a.publishAt && <div className="erp-small erp-muted">{t('eng.ann.scheduled', { date: f.day(a.publishAt) })}</div>}
                  {a.status === 'published' && <div className="erp-small erp-muted">{f.day(a.publishedAt)}</div>}</td>
                <td>{a.status !== 'draft' && a.requiresAck ? t('eng.of', { done: f.count(a.acknowledged ?? 0), all: f.count(a.reached ?? 0) }) : ''}</td>
                <td><div className="erp-row erp-wrap">
                  {a.status === 'draft' && <Button variant="quiet" isDisabled={!writable} onPress={() => setEditing(a)}>{t('eng.edit')}</Button>}
                  {a.status === 'draft' && <Button variant="quiet" isDisabled={!writable} onPress={() => setPublishing(a)}>{t('eng.ann.publish')}</Button>}
                  {a.status !== 'withdrawn' && <Button variant="quiet" isDisabled={!writable} onPress={() => setWithdrawing(a)}>{t('eng.ann.withdraw')}</Button>}
                  {a.status !== 'draft' && <Button variant="quiet" onPress={() => setTracking(a)}>{t('eng.ann.tracking')}</Button>}
                </div></td>
              </tr>))}</tbody>
          </table>
        </ScrollRegion>
      ))}
      {editing && <AnnouncementForm company={company} item={editing === 'new' ? null : editing} onClose={() => setEditing(null)} />}
      {publishing && <Confirm title={t('eng.ann.publish')} text={t('eng.ann.publish.text', { title: publishing.title })} confirm={t('eng.ann.publish')}
        send={() => engagementApi.publish(publishing.id)} done={t('eng.ann.published.done')} invalidate={KEY} onClose={() => setPublishing(null)} />}
      {withdrawing && <Confirm title={t('eng.ann.withdraw')} text={t('eng.ann.withdraw.text', { title: withdrawing.title })} confirm={t('eng.ann.withdraw')}
        send={() => engagementApi.withdraw(withdrawing.id)} done={t('eng.ann.withdrawn.done')} invalidate={KEY} onClose={() => setWithdrawing(null)} />}
      {tracking && <TrackingDialog item={tracking} onClose={() => setTracking(null)} />}
    </div>
  );
}

function AnnouncementForm({ company, item, onClose }: { company: string; item: Announcement | null; onClose: () => void }) {
  const { t } = useText();
  const { writable } = useShell();
  const f = useFormat();
  const toast = useToast();
  const refusal = useRefusal();
  const client = useQueryClient();
  const [initial] = useState(() => fromBody(item?.body ?? ''));
  const [title, setTitle] = useState(item?.title ?? '');
  const [text, setText] = useState(initial.text);
  const [conditions, setConditions] = useState(() => draftsOf(item?.audienceRule));
  const [requiresAck, setRequiresAck] = useState(item?.requiresAck ?? false);
  const [critical, setCritical] = useState(item?.critical ?? false);
  const [publishOn, setPublishOn] = useState(() => momentDay(item?.publishAt ?? null, f.timeZone));
  const [expiresOn, setExpiresOn] = useState(() => momentDay(item?.expiresAt ?? null, f.timeZone, true));
  const save = useMutation({
    mutationFn: () => {
      const body = {
        companyId: item?.companyId ?? company, title: title.trim(), body: toBody(text), audienceRule: audienceOf(conditionsOf(conditions)), requiresAck: critical || requiresAck, critical,
        publishAt: dayMoment(publishOn, f.timeZone), expiresAt: dayMoment(expiresOn, f.timeZone, true),
      };
      return item ? engagementApi.updateAnnouncement(item.id, body) : engagementApi.createAnnouncement(body);
    },
    onSuccess: async () => { toast.success(t('eng.saved')); await client.invalidateQueries({ queryKey: KEY }); onClose(); },
  });
  return (
    <Dialog title={item ? t('eng.ann.edit') : t('eng.ann.new')} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => (<>
        <Button variant="quiet" onPress={close}>{t('eng.cancel')}</Button>
        <Button variant="primary" isPending={save.isPending} isDisabled={!writable || title.trim() === '' || text.trim() === ''} onPress={() => save.mutate()}>{t('eng.save')}</Button>
      </>)}>
      {save.isError && <Banner tone="danger" title={refusal(save.error)}>{null}</Banner>}
      {initial.formatted && <Banner tone="warning" title={t('eng.ann.formatting')}>{null}</Banner>}
      <TextField label={t('eng.ann.field.title')} isRequired value={title} onChange={setTitle} maxLength={200} />
      <TextAreaField label={t('eng.ann.field.body')} isRequired value={text} onChange={setText} maxLength={15000} help={t('eng.ann.field.body.help')} />
      <CheckboxField label={t('eng.ann.field.ack')} isSelected={critical || requiresAck} isDisabled={critical} onChange={setRequiresAck} />
      <CheckboxField label={t('eng.ann.field.critical')} help={t('eng.ann.field.critical.help')} isSelected={critical} onChange={setCritical} />
      <DateInput label={t('eng.ann.field.publishOn')} help={t('eng.ann.field.publishOn.help')} value={publishOn} onChange={setPublishOn} />
      <DateInput label={t('eng.ann.field.expiresOn')} help={t('eng.ann.field.expiresOn.help')} value={expiresOn} onChange={setExpiresOn} />
      <AudienceField legend={t('eng.audience')} companyId={item?.companyId ?? company} conditions={conditions} onChange={setConditions} />
    </Dialog>
  );
}

function TrackingDialog({ item, onClose }: { item: Announcement; onClose: () => void }) {
  const { t } = useText();
  const f = useFormat();
  const refusal = useRefusal();
  const data = useQuery({ queryKey: [...KEY, 'tracking', item.id], queryFn: ({ signal }) => engagementApi.tracking(item.id, signal), refetchOnMount: 'always' });
  return (
    <Dialog title={`${t('eng.ann.tracking')}: ${item.title}`} isOpen onOpenChange={(open) => { if (!open) onClose(); }} actions={(close) => <Button variant="quiet" onPress={close}>{t('eng.close')}</Button>}>
      {data.isPending && <Skeleton lines={4} />}
      {data.isError && <ErrorPanel title={t('eng.loadError')} message={refusal(data.error)} />}
      {data.data && (
        <div className="erp-stack">
          <p><strong>{t('eng.of', { done: f.count(data.data.acknowledged), all: f.count(data.data.reached) })}</strong> ({t('eng.percent', { percent: f.exact(data.data.percent) })})</p>
          {data.data.notAcknowledged.length === 0 ? <p>{t('eng.ann.tracking.none')}</p> : (
            <ScrollRegion label={t('eng.ann.tracking.waiting')}>
              <table className="erp-table erp-eng-table">
                <caption>{t('eng.ann.tracking.waiting')}</caption>
                <thead><tr><th scope="col">{t('eng.ann.col.employee')}</th><th scope="col">{t('eng.ann.col.reminders')}</th><th scope="col">{t('eng.ann.col.lastReminded')}</th></tr></thead>
                <tbody>{data.data.notAcknowledged.map((p) => (
                  <tr key={p.employmentId}><th scope="row"><bdi>{p.employeeNo}</bdi></th><td>{f.count(p.reminders)}</td><td>{f.date(p.lastRemindedOn)}</td></tr>))}</tbody>
              </table>
            </ScrollRegion>)}
        </div>)}
    </Dialog>
  );
}
