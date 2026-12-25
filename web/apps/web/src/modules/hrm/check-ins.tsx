// One-on-ones (slice S1.73e over S1.73c; FR-HRM-PRF-07): `/performance/check-ins`. A manager plans a meeting with a direct report; both add agenda items; the manager keeps the notes and says whether it
// was held. The server decides who sees a meeting and who may change what.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, Dialog, EmptyState, StatusChip, TextAreaField, TextField, useToast, type Option } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { talentApi, type CheckIn } from '../../api/talent';
import { useShell } from '../../shell/context';
import { IsoDateField } from '../hr/employee-pickers';
import { Frame, Loaded, PersonPicker, useDay, useFieldErrors, useRefusal, who } from './talent-parts';

const lines = (text: string) => text.split('\n').map((x) => x.trim()).filter(Boolean);

export default function CheckInsScreen() {
  const { t } = useText();
  const { can, writable } = useShell();
  const allowed = can('hrm.check_ins.use');
  const [planning, setPlanning] = useState(false);
  const data = useQuery({ queryKey: ['hrm', 'talent', 'check-ins'], queryFn: ({ signal }) => talentApi.checkIns(signal), enabled: allowed });
  return (
    <Frame name="nav.checkIns" intro="tal.ci.description" allowed={allowed} actions={writable ? <Button variant="primary" onPress={() => setPlanning(true)}>{t('tal.ci.plan')}</Button> : null}>
      <Loaded query={data}>{(items) => (items.length === 0 ? <EmptyState title={t('tal.ci.empty')}>{t('tal.ci.empty.body')}</EmptyState> : (
        <ul className="erp-tal-cards">{items.map((c) => <Meeting key={c.id} meeting={c} writable={writable} />)}</ul>))}</Loaded>
      {planning && <PlanDialog onClose={() => setPlanning(false)} />}
    </Frame>
  );
}

function Meeting({ meeting, writable }: { meeting: CheckIn; writable: boolean }) {
  const { t } = useText();
  const dayOf = useDay();
  const toast = useToast();
  const refusal = useRefusal();
  const client = useQueryClient();
  const [item, setItem] = useState('');
  const [notes, setNotes] = useState(meeting.notes ?? '');
  const change = useMutation({
    mutationFn: (body: Parameters<typeof talentApi.changeCheckIn>[1]) => talentApi.changeCheckIn(meeting.id, body),
    onSuccess: async () => { setItem(''); toast.success(t('tal.saved')); await client.invalidateQueries({ queryKey: ['hrm', 'talent', 'check-ins'] }); },
  });
  const day = dayOf(meeting.meetingDate);
  const other = meeting.iAmManager ? who(meeting.employee) : (meeting.manager.name ?? '');
  const title = t('tal.ci.with', { person: other, date: day });
  const open = meeting.status === 'planned' && writable;
  return (
    <li className="erp-card erp-tal-card">
      <h2><bdi>{title}</bdi></h2>
      <p><StatusChip status={meeting.status === 'planned' ? 'pending' : meeting.status === 'held' ? 'approved' : 'inactive'} label={t(`tal.ci.status.${meeting.status}` as MessageKey)} /></p>
      {change.isError && <Banner tone="danger" title={refusal(change.error)}>{null}</Banner>}
      <h3>{t('tal.ci.agenda')}</h3>
      {meeting.agenda.length === 0 ? <p className="erp-muted">{t('tal.ci.agenda.empty')}</p> : (
        <ul>{meeting.agenda.map((a, i) => <li key={i}><span dir="auto">{a.text}</span> <span className="erp-muted">{t(`tal.ci.by.${a.addedBy}` as MessageKey)}</span></li>)}</ul>)}
      {open && (
        <div className="erp-tal-fields">
          <TextField label={t('tal.ci.agenda.add')} value={item} onChange={setItem} maxLength={500} />
          <div><Button isDisabled={item.trim() === ''} onPress={() => change.mutate({ addAgenda: [item.trim()] })}>{t('tal.ci.agenda.button')}</Button></div>
        </div>)}
      {meeting.iAmManager && open ? (
        <>
          <TextAreaField label={t('tal.ci.notes')} value={notes} onChange={setNotes} maxLength={4000} />
          <div className="erp-row erp-wrap">
            <Button isDisabled={notes.trim() === ''} onPress={() => change.mutate({ notes: notes.trim() })}>{t('tal.ci.notes.save')}</Button>
            <Button variant="primary" aria-label={t('tal.ci.held.for', { meeting: title })} onPress={() => change.mutate({ status: 'held', ...(notes.trim() ? { notes: notes.trim() } : {}) })}>{t('tal.ci.held')}</Button>
            <Button variant="danger" aria-label={t('tal.ci.cancelled.for', { meeting: title })} onPress={() => change.mutate({ status: 'cancelled' })}>{t('tal.ci.cancelled')}</Button>
          </div>
        </>
      ) : meeting.notes ? <><h3>{t('tal.ci.notes')}</h3><p className="erp-tal-text" dir="auto">{meeting.notes}</p></> : null}
    </li>
  );
}

function PlanDialog({ onClose }: { onClose: () => void }) {
  const { t } = useText();
  const toast = useToast();
  const refusal = useRefusal();
  const fieldErrors = useFieldErrors();
  const client = useQueryClient();
  const [person, setPerson] = useState<Option | null>(null);
  const [date, setDate] = useState('');
  const [agenda, setAgenda] = useState('');
  const save = useMutation({
    mutationFn: () => talentApi.planCheckIn({ employeeEmploymentId: person?.id ?? '', meetingDate: date, agenda: lines(agenda) }),
    onSuccess: async () => { toast.success(t('tal.saved')); await client.invalidateQueries({ queryKey: ['hrm', 'talent', 'check-ins'] }); onClose(); },
  });
  const errors = save.isError ? fieldErrors(save.error) : {};
  return (
    <Dialog title={t('tal.ci.plan')} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => <>
        <Button variant="quiet" onPress={close}>{t('tal.cancel')}</Button>
        <Button variant="primary" isDisabled={!person || !date} isPending={save.isPending} onPress={() => save.mutate()}>{t('tal.save')}</Button>
      </>}>
      <div className="erp-tal-form">
        {save.isError && Object.keys(errors).length === 0 && <Banner tone="danger" title={refusal(save.error)}>{null}</Banner>}
        <PersonPicker label={t('tal.ci.report')} from="team" value={person} onChange={setPerson} isRequired />
        <IsoDateField label={t('tal.date')} value={date} onChange={setDate} isRequired />
        <TextAreaField label={t('tal.ci.agenda')} help={t('tal.ci.agenda.help')} value={agenda} onChange={setAgenda} {...(errors.agenda ? { error: errors.agenda } : {})} />
      </div>
    </Dialog>
  );
}
