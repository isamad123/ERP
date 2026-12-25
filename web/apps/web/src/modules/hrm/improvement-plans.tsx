// Performance improvement plans (slice S1.73e over S1.73c; FR-HRM-PRF-08): `/performance/plans`. A manager drafts a plan and records results; HR activates, closes or cancels it; the person it is about reads
// their plan once it is active and never works on it. The server enforces all of it.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, Dialog, EmptyState, SelectField, StatusChip, Tabs, TextAreaField, TextField, ScrollRegion, useToast, type Option } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { talentApi, type ItemKind, type Plan, type PlanItem } from '../../api/talent';
import { useShell } from '../../shell/context';
import { IsoDateField } from '../hr/employee-pickers';
import { Frame, Loaded, PersonPicker, useDay, useFieldErrors, useRefusal, who } from './talent-parts';

const PLANS = ['hrm', 'talent', 'plans'];

export default function ImprovementPlansScreen() {
  const { t } = useText();
  const { can, writable } = useShell();
  const own = can('hrm.improvement_plans.read_own');
  const manage = can('hrm.improvement_plans.manage');
  const oversee = can('hrm.improvement_plans.oversee');
  const [tab, setTab] = useState<string | null>(null);
  const [drafting, setDrafting] = useState(false);
  const tabs = [
    ...(manage || oversee ? [{ id: 'team', title: t('tal.pip.tab.team'), content: <Plans mine={false} /> }] : []),
    ...(own ? [{ id: 'mine', title: t('tal.pip.tab.mine'), content: <Plans mine /> }] : []),
  ];
  return (
    <Frame name="nav.improvementPlans" intro="tal.pip.description" allowed={own || manage || oversee}
      actions={manage && writable ? <Button variant="primary" onPress={() => setDrafting(true)}>{t('tal.pip.draft')}</Button> : null}>
      <Tabs label={t('tal.pip.tabs')} selectedKey={tabs.some((x) => x.id === tab) ? (tab ?? '') : (tabs[0]?.id ?? 'mine')} onSelectionChange={setTab} tabs={tabs} />
      {drafting && <DraftDialog onClose={() => setDrafting(false)} />}
    </Frame>
  );
}

function Plans({ mine }: { mine: boolean }) {
  const { t } = useText();
  const data = useQuery({ queryKey: [...PLANS, mine ? 'mine' : 'team'], queryFn: ({ signal }) => (mine ? talentApi.myPlans(signal) : talentApi.plans(signal)) });
  return <Loaded query={data}>{(items) => (items.length === 0 ? <EmptyState title={t('tal.pip.empty')}>{t('tal.pip.empty.body')}</EmptyState>
    : <ul className="erp-tal-cards">{items.map((p) => <PlanCard key={p.id} plan={p} mine={mine} />)}</ul>)}</Loaded>;
}

function PlanCard({ plan, mine }: { plan: Plan; mine: boolean }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const day = useDay();
  const toast = useToast();
  const refusal = useRefusal();
  const client = useQueryClient();
  const [dialog, setDialog] = useState<'item' | 'close' | null>(null);
  const [marking, setMarking] = useState<PlanItem | null>(null);
  const manage = !mine && writable && can('hrm.improvement_plans.manage');
  const oversee = !mine && writable && can('hrm.improvement_plans.oversee');
  const act = useMutation({
    mutationFn: (action: 'activate' | 'cancel') => (action === 'activate' ? talentApi.activatePlan(plan.id) : talentApi.cancelPlan(plan.id)),
    onSuccess: async () => { toast.success(t('tal.saved')); await client.invalidateQueries({ queryKey: PLANS }); },
  });
  const person = who(plan.employee);
  const live = plan.status === 'draft' || plan.status === 'active';
  return (
    <li className="erp-card erp-tal-card">
      <h2><bdi>{person}</bdi> <span className="erp-muted">{t('tal.pip.period', { from: day(plan.startDate), to: day(plan.endDate) })}</span></h2>
      <p className="erp-row erp-wrap">
        <StatusChip status={plan.status === 'draft' ? 'draft' : plan.status === 'active' ? 'active' : plan.status === 'completed' ? 'approved' : 'inactive'} label={t(`tal.pip.status.${plan.status}` as MessageKey)} />
        {plan.outcome && <span>{t(`tal.pip.outcome.${plan.outcome}` as MessageKey)}</span>}
        {plan.owner && <span className="erp-muted">{t('tal.pip.owner', { person: who(plan.owner) })}</span>}
      </p>
      <p className="erp-tal-text" dir="auto">{plan.reason}</p>
      {plan.outcomeNote && <p className="erp-tal-text" dir="auto">{plan.outcomeNote}</p>}
      {act.isError && <Banner tone="danger" title={refusal(act.error)}>{null}</Banner>}
      {plan.items.length === 0 ? <p className="erp-muted">{t('tal.pip.noItems')}</p> : (
        <ScrollRegion label={t('tal.pip.items', { person })}>
          <table className="erp-table erp-tal-table">
            <caption className="erp-visually-hidden">{t('tal.pip.items', { person })}</caption>
            <thead><tr><th scope="col">{t('tal.pip.item.title')}</th><th scope="col">{t('tal.pip.item.kind')}</th><th scope="col">{t('tal.pip.item.due')}</th><th scope="col">{t('tal.pip.item.status')}</th><th scope="col"><span className="erp-visually-hidden">{t('tal.actions')}</span></th></tr></thead>
            <tbody>
              {plan.items.map((i) => (
                <tr key={i.id}>
                  <th scope="row"><span dir="auto">{i.title}</span>{i.note && <div className="erp-muted erp-tal-text" dir="auto">{i.note}</div>}</th>
                  <td>{t(`tal.pip.kind.${i.kind}` as MessageKey)}</td>
                  <td>{day(i.dueDate)}</td>
                  <td>{t(`tal.pip.item.${i.status}` as MessageKey)}</td>
                  <td>{manage && plan.status === 'active' && <Button aria-label={t('tal.pip.markFor', { item: i.title })} onPress={() => setMarking(i)}>{t('tal.pip.mark')}</Button>}</td>
                </tr>))}
            </tbody>
          </table>
        </ScrollRegion>)}
      <div className="erp-row erp-wrap">
        {manage && live && <Button aria-label={t('tal.pip.addFor', { person })} onPress={() => setDialog('item')}>{t('tal.pip.add')}</Button>}
        {oversee && plan.status === 'draft' && <Button variant="primary" aria-label={t('tal.pip.activateFor', { person })} onPress={() => act.mutate('activate')}>{t('tal.pip.activate')}</Button>}
        {oversee && plan.status === 'active' && <Button variant="primary" aria-label={t('tal.pip.closeFor', { person })} onPress={() => setDialog('close')}>{t('tal.pip.close')}</Button>}
        {oversee && live && <Button variant="danger" aria-label={t('tal.pip.cancelFor', { person })} onPress={() => act.mutate('cancel')}>{t('tal.pip.cancelPlan')}</Button>}
      </div>
      {dialog === 'item' && <ItemDialog plan={plan} onClose={() => setDialog(null)} />}
      {dialog === 'close' && <CloseDialog plan={plan} onClose={() => setDialog(null)} />}
      {marking && <MarkDialog item={marking} onClose={() => setMarking(null)} />}
    </li>
  );
}

function useSave<T>(run: () => Promise<T>, onClose: () => void) {
  const { t } = useText();
  const toast = useToast();
  const client = useQueryClient();
  return useMutation({ mutationFn: run, onSuccess: async () => { toast.success(t('tal.saved')); await client.invalidateQueries({ queryKey: PLANS }); onClose(); } });
}

function Shell({ title, ready, save, onClose, children }: { title: string; ready: boolean; save: { mutate: () => void; isPending: boolean; isError: boolean; error: unknown }; onClose: () => void; children: React.ReactNode }) {
  const { t } = useText();
  const refusal = useRefusal();
  const fieldErrors = useFieldErrors();
  return (
    <Dialog title={title} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => <>
        <Button variant="quiet" onPress={close}>{t('tal.cancel')}</Button>
        <Button variant="primary" isDisabled={!ready} isPending={save.isPending} onPress={() => save.mutate()}>{t('tal.save')}</Button>
      </>}>
      <div className="erp-tal-form">
        {save.isError && <Banner tone="danger" title={Object.values(fieldErrors(save.error))[0] ?? refusal(save.error)}>{null}</Banner>}
        {children}
      </div>
    </Dialog>
  );
}

function DraftDialog({ onClose }: { onClose: () => void }) {
  const { t } = useText();
  const [person, setPerson] = useState<Option | null>(null);
  const [owner, setOwner] = useState<Option | null>(null);
  const [reason, setReason] = useState('');
  const [from, setFrom] = useState('');
  const [to, setTo] = useState('');
  const save = useSave(() => talentApi.draftPlan({ employmentId: person?.id ?? '', ownerEmploymentId: owner?.id ?? null, reason: reason.trim(), startDate: from, endDate: to }), onClose);
  return (
    <Shell title={t('tal.pip.draft')} ready={!!person && reason.trim() !== '' && !!from && !!to} save={save} onClose={onClose}>
      <PersonPicker label={t('tal.employee')} from="team" value={person} onChange={setPerson} isRequired />
      <PersonPicker label={t('tal.pip.ownerPick')} from="employees" value={owner} onChange={setOwner} />
      <IsoDateField label={t('tal.from')} value={from} onChange={setFrom} isRequired />
      <IsoDateField label={t('tal.to')} value={to} onChange={setTo} isRequired />
      <TextAreaField label={t('tal.reason')} isRequired value={reason} onChange={setReason} maxLength={4000} />
    </Shell>
  );
}

function ItemDialog({ plan, onClose }: { plan: Plan; onClose: () => void }) {
  const { t } = useText();
  const [kind, setKind] = useState<ItemKind>('objective');
  const [title, setTitle] = useState('');
  const [due, setDue] = useState('');
  const save = useSave(() => talentApi.addItem(plan.id, { kind, title: title.trim(), dueDate: due }), onClose);
  return (
    <Shell title={t('tal.pip.addFor', { person: who(plan.employee) })} ready={title.trim() !== '' && !!due} save={save} onClose={onClose}>
      <SelectField label={t('tal.pip.item.kind')} value={kind} onChange={(v) => setKind(v as ItemKind)} options={(['objective', 'milestone', 'review'] as const).map((k) => ({ id: k, label: t(`tal.pip.kind.${k}` as MessageKey) }))} />
      <TextField label={t('tal.pip.item.title')} isRequired value={title} onChange={setTitle} />
      <IsoDateField label={t('tal.pip.item.due')} value={due} onChange={setDue} isRequired />
    </Shell>
  );
}

function MarkDialog({ item, onClose }: { item: PlanItem; onClose: () => void }) {
  const { t } = useText();
  const [status, setStatus] = useState<'met' | 'missed'>('met');
  const [note, setNote] = useState('');
  const save = useSave(() => talentApi.itemResult(item.id, { status, note: note.trim() || null }), onClose);
  return (
    <Shell title={t('tal.pip.markFor', { item: item.title })} ready save={save} onClose={onClose}>
      <SelectField label={t('tal.pip.item.status')} value={status} onChange={(v) => setStatus(v as 'met' | 'missed')} options={(['met', 'missed'] as const).map((s) => ({ id: s, label: t(`tal.pip.item.${s}` as MessageKey) }))} />
      <TextAreaField label={t('tal.note')} value={note} onChange={setNote} maxLength={4000} />
    </Shell>
  );
}

function CloseDialog({ plan, onClose }: { plan: Plan; onClose: () => void }) {
  const { t } = useText();
  const [outcome, setOutcome] = useState<'successful' | 'unsuccessful' | 'extended'>('successful');
  const [note, setNote] = useState('');
  const [end, setEnd] = useState('');
  const save = useSave(() => talentApi.closePlan(plan.id, { outcome, note: note.trim() || null, newEndDate: outcome === 'extended' ? end : null }), onClose);
  return (
    <Shell title={t('tal.pip.closeFor', { person: who(plan.employee) })} ready={outcome !== 'extended' || !!end} save={save} onClose={onClose}>
      <SelectField label={t('tal.pip.outcome')} value={outcome} onChange={(v) => setOutcome(v as typeof outcome)} options={(['successful', 'unsuccessful', 'extended'] as const).map((s) => ({ id: s, label: t(`tal.pip.outcome.${s}` as MessageKey) }))} />
      {outcome === 'extended' && <IsoDateField label={t('tal.pip.newEnd')} value={end} onChange={setEnd} isRequired />}
      <TextAreaField label={t('tal.note')} value={note} onChange={setNote} maxLength={4000} />
    </Shell>
  );
}
