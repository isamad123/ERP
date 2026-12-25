// The "Bonds" tab (slice S1.50b item 7; FR-HRM-LND-06, FR-XM-29, FR-XM-32): training bonds in the caller's scope, HR enters a bond for an employee number (amount, obligation period, recovery
// rule: the customer's own values), sees what leaving on a day would recover, and asks for a waiver with a reason that another person approves. Recovery itself happens only in the final settlement.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { parseDate } from '@internationalized/date';
import { Banner, Button, DateField, Dialog, EmptyState, ErrorPanel, ScrollRegion, SelectField, Skeleton, StatusChip, TextAreaField, TextField, useToast } from '@erp/ui';
import { formatInteger, formatMoney, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { bondsApi, type Bond, type BondBody, type RecoveryRule } from '../../api/bonds';
import { useShell } from '../../shell/context';
import { isForbidden, useLearningRefusal, useWhen } from './learning-parts';
import { BOND_CHIP, BOND_FILTERS, checkBond, emptyBond, type BondDraft } from './training-bond-model';
import './learning.css';
import './training-messages';

const useMoney = () => {
  const { locale, numbers } = useLocaleSettings();
  return (value: number | null | undefined, currency: string): string => (value === null || value === undefined ? '' : formatMoney(String(value), currency, locale === 'ur' ? 'ur' : 'en', numbers));
};

export function BondsTab() {
  const { t } = useText();
  const { can, writable } = useShell();
  const { numbers } = useLocaleSettings();
  const when = useWhen();
  const money = useMoney();
  const refusal = useLearningRefusal();
  const [status, setStatus] = useState('');
  const [adding, setAdding] = useState(false);
  const [waiving, setWaiving] = useState<Bond | null>(null);
  const [looking, setLooking] = useState<Bond | null>(null);
  const list = useQuery({ queryKey: ['hrm', 'training', 'bonds', status], queryFn: ({ signal }) => bondsApi.list(status ? { status } : {}, signal), placeholderData: (p) => p });
  const canManage = can('hrm.training_bonds.manage');
  const canWaive = can('hrm.training_bonds.waive');
  return (
    <div className="erp-stack">
      <p className="erp-muted">{t('trn.bond.help')}</p>
      <div className="erp-lrn-fields">
        <SelectField label={t('trn.filter.status')} value={status} onChange={setStatus}
          options={BOND_FILTERS.map((s) => ({ id: s, label: s ? t(`trn.bond.status.${s}` as MessageKey) : t('trn.filter.all') }))} />
        {canManage && <Button variant="primary" isDisabled={!writable} onPress={() => setAdding(true)}>{t('trn.bond.add')}</Button>}
      </div>
      {list.isPending && <Skeleton lines={6} />}
      {list.isError && <ErrorPanel title={t('trn.bond.error')} message={isForbidden(list.error) ? t('trn.denied.body') : refusal(list.error)} action={<Button onPress={() => { void list.refetch(); }}>{t('trn.retry')}</Button>} />}
      {list.data && list.data.bonds.length === 0 && <EmptyState title={t('trn.bond.empty')}>{t('trn.bond.empty.body')}</EmptyState>}
      {list.data && list.data.bonds.length > 0 && (
        <>
          <p className="erp-small erp-muted">{t('trn.bond.total', { count: formatInteger(list.data.total, numbers) })}</p>
          <ScrollRegion label={t('trn.bond.title')}>
            <table className="erp-table erp-lrn-table">
              <caption className="erp-visually-hidden">{t('trn.bond.title')}</caption>
              <thead><tr>
                <th scope="col">{t('trn.col.employee')}</th><th scope="col">{t('trn.bond.col.amount')}</th><th scope="col">{t('trn.bond.col.rule')}</th><th scope="col">{t('trn.bond.col.period')}</th>
                <th scope="col">{t('trn.col.status')}</th><th scope="col"><span className="erp-visually-hidden">{t('trn.col.actions')}</span></th>
              </tr></thead>
              <tbody>
                {list.data.bonds.map((b) => (
                  <tr key={b.id}>
                    <th scope="row"><bdi>{[b.employeeNo, b.name].filter(Boolean).join(' ')}</bdi></th>
                    <td>{b.amount === null ? <span className="erp-muted">{t('trn.bond.hidden')}</span> : <bdi>{money(b.amount, b.currencyCode)}</bdi>}</td>
                    <td>{t(`trn.bond.rule.${b.recoveryRule}` as MessageKey)}</td>
                    <td>{b.obligationFrom ? when.day(b.obligationFrom) : t('trn.none')} – {when.day(b.obligationUntil)}</td>
                    <td>
                      <StatusChip status={BOND_CHIP[b.status]} label={t(`trn.bond.status.${b.status}` as MessageKey)} />
                      {b.waiverPending && <p className="erp-small erp-muted">{t('trn.bond.waiverPending')}</p>}
                      {b.status === 'recovered' && b.recoveredAmount !== null && <p className="erp-small erp-muted">{t('trn.bond.recoveredShown', { amount: money(b.recoveredAmount, b.currencyCode) })}</p>}
                    </td>
                    <td>
                      {b.status === 'active' && b.amount !== null && (
                        <Button variant="quiet" aria-label={t('trn.bond.preview.for', { person: b.name ?? b.employeeNo ?? '' })} onPress={() => setLooking(b)}>{t('trn.bond.preview')}</Button>)}
                      {canWaive && b.status === 'active' && !b.waiverPending && (
                        <Button variant="quiet" isDisabled={!writable} aria-label={t('trn.bond.waive.for', { person: b.name ?? b.employeeNo ?? '' })} onPress={() => setWaiving(b)}>{t('trn.bond.waive')}</Button>)}
                    </td>
                  </tr>))}
              </tbody>
            </table>
          </ScrollRegion>
        </>)}
      {adding && <AddBondDialog onClose={() => setAdding(false)} />}
      {waiving && <WaiverDialog bond={waiving} onClose={() => setWaiving(null)} />}
      {looking && <PreviewDialog bond={looking} onClose={() => setLooking(null)} />}
    </div>
  );
}

function AddBondDialog({ onClose }: { onClose: () => void }) {
  const { t } = useText();
  const toast = useToast();
  const refusal = useLearningRefusal();
  const queryClient = useQueryClient();
  const [draft, setDraft] = useState<BondDraft>(emptyBond());
  const [tried, setTried] = useState(false);
  const [message, setMessage] = useState<string | null>(null);
  const patch = (p: Partial<BondDraft>) => setDraft((d) => ({ ...d, ...p }));
  const errors = checkBond(draft);
  const save = useMutation({
    mutationFn: async () => {
      const employmentId = await bondsApi.employmentOf(draft.employeeNo);
      if (!employmentId) throw new Error('unknown');
      const body: BondBody = {
        employmentId, amount: draft.amount.trim(), currencyCode: draft.currency.trim().toUpperCase(), obligationFrom: draft.from, obligationUntil: draft.until, recoveryRule: draft.rule as RecoveryRule,
        ...(draft.note.trim() ? { note: draft.note.trim() } : {}),
      };
      return bondsApi.create(body);
    },
    onSuccess: async () => { toast.success(t('trn.bond.added')); await queryClient.invalidateQueries({ queryKey: ['hrm', 'training', 'bonds'] }); onClose(); },
    onError: (e) => setMessage(e instanceof Error && e.message === 'unknown' ? t('trn.bond.err.employee') : refusal(e)),
  });
  const submit = () => {
    setTried(true);
    if (Object.keys(errors).length > 0) return;
    setMessage(null);
    save.mutate();
  };
  const say = (key: MessageKey | undefined) => (tried && key ? t(key) : null);
  return (
    <Dialog title={t('trn.bond.add.title')} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => <>
        <Button variant="quiet" onPress={close}>{t('trn.cancel')}</Button>
        <Button variant="primary" isPending={save.isPending} onPress={submit}>{t('trn.bond.add.save')}</Button>
      </>}>
      {message && <Banner tone="danger" title={message}>{null}</Banner>}
      <div className="erp-lrn-fields">
        <TextField label={t('trn.bond.f.employeeNo')} isRequired isCode value={draft.employeeNo} onChange={(v) => patch({ employeeNo: v })} error={say(errors.employeeNo)} />
        <TextField label={t('trn.bond.f.amount')} isRequired isCode value={draft.amount} onChange={(v) => patch({ amount: v })} error={say(errors.amount)} />
        <TextField label={t('trn.bond.f.currency')} isRequired isCode maxLength={3} value={draft.currency} onChange={(v) => patch({ currency: v })} error={say(errors.currency)} />
        <SelectField label={t('trn.bond.f.rule')} isRequired placeholder={t('trn.bond.f.rule.pick')} value={draft.rule || null} onChange={(v) => patch({ rule: v })} error={say(errors.rule)}
          options={[{ id: 'full', label: t('trn.bond.rule.full') }, { id: 'pro_rata', label: t('trn.bond.rule.pro_rata') }]} />
        <DateField label={t('trn.bond.f.from')} isRequired value={draft.from ? parseDate(draft.from) : null} onChange={(v) => patch({ from: v ? v.toString() : '' })} error={say(errors.from)} />
        <DateField label={t('trn.bond.f.until')} isRequired value={draft.until ? parseDate(draft.until) : null} onChange={(v) => patch({ until: v ? v.toString() : '' })} error={say(errors.until)} />
      </div>
      <TextAreaField label={t('trn.bond.f.note')} maxLength={500} value={draft.note} onChange={(v) => patch({ note: v })} />
    </Dialog>
  );
}

function WaiverDialog({ bond, onClose }: { bond: Bond; onClose: () => void }) {
  const { t } = useText();
  const toast = useToast();
  const refusal = useLearningRefusal();
  const queryClient = useQueryClient();
  const [reason, setReason] = useState('');
  const [tried, setTried] = useState(false);
  const [message, setMessage] = useState<string | null>(null);
  const save = useMutation({
    mutationFn: () => bondsApi.requestWaiver(bond.id, reason.trim(), bond.rowVersion),
    onSuccess: async () => { toast.success(t('trn.bond.waiver.sent')); await queryClient.invalidateQueries({ queryKey: ['hrm', 'training', 'bonds'] }); onClose(); },
    onError: (e) => setMessage(refusal(e)),
  });
  const submit = () => {
    setTried(true);
    if (!reason.trim()) return;
    setMessage(null);
    save.mutate();
  };
  return (
    <Dialog title={t('trn.bond.waive.title')} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => <>
        <Button variant="quiet" onPress={close}>{t('trn.cancel')}</Button>
        <Button variant="primary" isPending={save.isPending} onPress={submit}>{t('trn.bond.waive.save')}</Button>
      </>}>
      <p className="erp-muted">{t('trn.bond.waive.help')}</p>
      <p><bdi>{[bond.employeeNo, bond.name].filter(Boolean).join(' ')}</bdi></p>
      {message && <Banner tone="danger" title={message}>{null}</Banner>}
      <TextAreaField label={t('trn.waive.reason')} isRequired maxLength={500} value={reason} onChange={setReason} error={tried && !reason.trim() ? t('trn.waive.reason.required') : null} />
    </Dialog>
  );
}

function PreviewDialog({ bond, onClose }: { bond: Bond; onClose: () => void }) {
  const { t } = useText();
  const refusal = useLearningRefusal();
  const money = useMoney();
  const when = useWhen();
  const [day, setDay] = useState('');
  const answer = useQuery({ queryKey: ['hrm', 'training', 'bond-recovery', bond.id, day], queryFn: ({ signal }) => bondsApi.recovery(bond.id, day, signal), enabled: day !== '', retry: false });
  return (
    <Dialog title={t('trn.bond.preview.title')} isOpen onOpenChange={(open) => { if (!open) onClose(); }} actions={(close) => <Button variant="primary" onPress={close}>{t('trn.close')}</Button>}>
      <p className="erp-muted">{t('trn.bond.preview.help')}</p>
      <DateField label={t('trn.bond.preview.day')} value={day ? parseDate(day) : null} onChange={(v) => setDay(v ? v.toString() : '')} />
      {answer.isError && <Banner tone="danger" title={refusal(answer.error)}>{null}</Banner>}
      {answer.data && (
        <div className="erp-stack" aria-live="polite">
          <p><strong>{t('trn.bond.preview.amount', { amount: money(answer.data.amount, answer.data.currencyCode) })}</strong></p>
          <p className="erp-small erp-muted">{t('trn.bond.preview.months', { served: answer.data.servedMonths, total: answer.data.totalMonths, day: when.day(answer.data.asOf) })}</p>
        </div>)}
    </Dialog>
  );
}
