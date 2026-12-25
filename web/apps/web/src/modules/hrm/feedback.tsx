// Feedback and recognition (slice S1.73e over S1.73c; FR-HRM-PRF-07): `/performance/feedback`. A person gives feedback to a colleague and chooses who else may read it; reads what they received and gave;
// a manager or HR reads, for one person, what the giver let them see. The server decides what is visible; nothing is filtered here. A piece of feedback is never changed or removed.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, Dialog, EmptyState, RadioGroupField, SelectField, StatusChip, Tabs, TextAreaField, useToast, type Option } from '@erp/ui';
import { formatDateTime, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { talentApi, type Feedback, type FeedbackKind, type Visibility } from '../../api/talent';
import { useShell } from '../../shell/context';
import { Frame, Loaded, PersonPicker, useFieldErrors, useRefusal, who } from './talent-parts';

export default function FeedbackScreen() {
  const { t } = useText();
  const { can, writable } = useShell();
  const give = can('hrm.feedback_entries.give');
  const team = can('hrm.feedback_entries.read_team');
  const [tab, setTab] = useState('received');
  const [open, setOpen] = useState(false);
  const tabs = [
    ...(give ? [{ id: 'received', title: t('tal.fb.tab.received'), content: <Mine direction="received" /> }, { id: 'given', title: t('tal.fb.tab.given'), content: <Mine direction="given" /> }] : []),
    ...(team ? [{ id: 'person', title: t('tal.fb.tab.person'), content: <OfPerson /> }] : []),
  ];
  return (
    <Frame name="nav.feedback" intro="tal.fb.description" allowed={give || team}
      actions={give && writable ? <Button variant="primary" onPress={() => setOpen(true)}>{t('tal.fb.give')}</Button> : null}>
      <Tabs label={t('tal.fb.tabs')} selectedKey={tabs.some((x) => x.id === tab) ? tab : (tabs[0]?.id ?? 'received')} onSelectionChange={setTab} tabs={tabs} />
      {open && <GiveDialog onClose={() => setOpen(false)} />}
    </Frame>
  );
}

function Mine({ direction }: { direction: 'received' | 'given' }) {
  const data = useQuery({ queryKey: ['hrm', 'talent', 'feedback', direction], queryFn: ({ signal }) => talentApi.myFeedback(direction, signal) });
  return <Loaded query={data}>{(items) => <List items={items} show={direction === 'received' ? 'from' : 'to'} empty={direction === 'received' ? 'tal.fb.empty.received' : 'tal.fb.empty.given'} />}</Loaded>;
}

function OfPerson() {
  const { t } = useText();
  const [person, setPerson] = useState<Option | null>(null);
  const data = useQuery({ queryKey: ['hrm', 'talent', 'feedback', 'of', person?.id], queryFn: ({ signal }) => talentApi.feedbackOf(person?.id ?? '', signal), enabled: !!person });
  return (
    <div className="erp-stack">
      <div className="erp-tal-fields"><PersonPicker label={t('tal.employee')} from="team" value={person} onChange={setPerson} /></div>
      {!person ? <EmptyState title={t('tal.fb.pick')}>{t('tal.fb.pick.body')}</EmptyState> : <Loaded query={data}>{(items) => <List items={items} show="from" empty="tal.fb.empty.person" />}</Loaded>}
    </div>
  );
}

function List({ items, show, empty }: { items: Feedback[]; show: 'from' | 'to'; empty: MessageKey }) {
  const { t } = useText();
  const { locale, numbers, timeZone } = useLocaleSettings();
  if (items.length === 0) return <EmptyState title={t(empty)}>{t('tal.fb.empty.body')}</EmptyState>;
  return (
    <ul className="erp-tal-cards">
      {items.map((f) => (
        <li key={f.id} className="erp-card erp-tal-card">
          <h2><bdi>{t(show === 'from' ? 'tal.fb.from' : 'tal.fb.to', { person: who(f[show]) })}</bdi></h2>
          <p className="erp-row erp-wrap">
            <StatusChip status={f.kind === 'recognition' ? 'approved' : 'info'} label={t(`tal.fb.kind.${f.kind}` as MessageKey)} />
            <span>{t(`tal.fb.visibility.${f.visibility}` as MessageKey)}</span>
            <span className="erp-muted">{formatDateTime(f.givenAt, locale === 'ur' ? 'ur' : 'en', timeZone, numbers)}</span>
          </p>
          <p className="erp-tal-text" dir="auto">{f.body}</p>
        </li>))}
    </ul>
  );
}

function GiveDialog({ onClose }: { onClose: () => void }) {
  const { t } = useText();
  const toast = useToast();
  const refusal = useRefusal();
  const fieldErrors = useFieldErrors();
  const client = useQueryClient();
  const [person, setPerson] = useState<Option | null>(null);
  const [kind, setKind] = useState<FeedbackKind>('feedback');
  const [visibility, setVisibility] = useState<Visibility>('private');
  const [body, setBody] = useState('');
  const save = useMutation({
    mutationFn: () => talentApi.give({ toEmploymentId: person?.id ?? '', kind, visibility, body: body.trim() }),
    onSuccess: async () => { toast.success(t('tal.fb.sent')); await client.invalidateQueries({ queryKey: ['hrm', 'talent', 'feedback'] }); onClose(); },
  });
  const errors = save.isError ? fieldErrors(save.error) : {};
  return (
    <Dialog title={t('tal.fb.give')} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => <>
        <Button variant="quiet" onPress={close}>{t('tal.cancel')}</Button>
        <Button variant="primary" isDisabled={!person || body.trim() === ''} isPending={save.isPending} onPress={() => save.mutate()}>{t('tal.fb.send')}</Button>
      </>}>
      <div className="erp-tal-form">
        {save.isError && Object.keys(errors).length === 0 && <Banner tone="danger" title={refusal(save.error)}>{null}</Banner>}
        <PersonPicker label={t('tal.fb.colleague')} from="colleagues" value={person} onChange={setPerson} isRequired {...(errors.toEmploymentId ? { error: errors.toEmploymentId } : {})} />
        <SelectField label={t('tal.fb.kind')} value={kind} onChange={(v) => setKind(v as FeedbackKind)} options={(['feedback', 'recognition'] as const).map((k) => ({ id: k, label: t(`tal.fb.kind.${k}` as MessageKey) }))} />
        <RadioGroupField label={t('tal.fb.visibility')} value={visibility} onChange={(v) => setVisibility(v as Visibility)} options={(['private', 'manager', 'shared'] as const).map((v) => ({ id: v, label: t(`tal.fb.visibility.${v}` as MessageKey) }))} />
        <TextAreaField label={t('tal.fb.body')} isRequired value={body} onChange={setBody} maxLength={4000} {...(errors.body ? { error: errors.body } : {})} />
      </div>
    </Dialog>
  );
}
