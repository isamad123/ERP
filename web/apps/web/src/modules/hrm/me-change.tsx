// The dialog that asks to change one's own details (slice S1.26a Build item 2; FR-HRM-EMP-08, SSP-12). The server's rules say which kinds are open to the person and whether a change
// applies at once or waits for HR; the dialog tells which before the person sends it, and shows the server's own refusal if the values are not valid.
import { useState } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { Banner, Button, Dialog, SelectField, TextField, useToast } from '@erp/ui';
import { useLocaleSettings, useText } from '@erp/i18n';
import { useAnswerWords, useChange } from '../../app/answer';
import { ApiProblem } from '../../api/client';
import { meApi, type ChangeKind, type ChangeRules, type Contact, type Profile, type Relation } from '../../api/me';
import { teamApi } from '../../api/team';
import { useShell } from '../../shell/context';
import { PROOF_OWNER } from '../../api/attendance-requests';
import { codeOptions, ME_KEY } from './me-parts';
import { ProofPicker, useProofUploads } from './proof-files';
import { SentFiles } from './proof-files-record';
import './requests-messages';

/** The kinds that normally carry a proof (R-900). */
export const PROOF_KINDS: readonly string[] = ['address', 'dependent', 'marital_status'];

export interface ChangeTarget { kind: ChangeKind; contact?: Contact; relation?: Relation; resend?: { id: string; rowVersion: number; proposed: Record<string, unknown> } }

/** Values the dialog starts with: the row being changed, or empty for a new one. */
function initial(target: ChangeTarget, profile: Profile | undefined): Record<string, string> {
  if (target.resend) {
    const { address, ...rest } = target.resend.proposed as { address?: Record<string, unknown> } & Record<string, unknown>;
    return Object.fromEntries(Object.entries({ ...rest, ...(address ?? {}) }).filter(([, v]) => typeof v === 'string')) as Record<string, string>;
  }
  if (target.contact) return { kind: target.contact.kind, value: target.contact.value };
  if (target.relation) return { relation: target.relation.relation, fullName: target.relation.fullName, phone: target.relation.phone ?? '' };
  if (target.kind === 'marital_status') return { maritalStatus: profile?.person.maritalStatus ?? '' };
  return {};
}

/** `onBehalf` names a team member the signed-in manager asks for (slice S1.26b): the request is sent to the manager endpoint, always waits for a decision and records the manager as the acting user. */
export function ChangeDialog({ target, profile, rules, employmentId, onBehalf, onOpenChange }: {
  target: ChangeTarget; profile?: Profile; rules: ChangeRules; employmentId: string | undefined; onBehalf?: string; onOpenChange: (open: boolean) => void;
}) {
  const { t, server } = useText();
  const { writable } = useShell();
  const { locale } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const toast = useToast();
  const words = useAnswerWords(t('me.error.generic'));
  const queryClient = useQueryClient();
  const mode = rules.kinds.find((k) => k.kind === target.kind)?.mode ?? 'not_allowed';
  const [values, setValues] = useState<Record<string, string>>(() => initial(target, profile));
  const [problem, setProblem] = useState<ApiProblem | null>(null);
  const uploads = useProofUploads(PROOF_OWNER.change);
  const [sent, setSent] = useState(false);
  const withProof = PROOF_KINDS.includes(target.kind) && mode === 'approval' && !target.resend;
  const set = (name: string) => (value: string) => setValues((v) => ({ ...v, [name]: value }));
  const reread = async () => {
    await queryClient.invalidateQueries({ queryKey: ME_KEY });
    await queryClient.invalidateQueries({ queryKey: ['hrm', 'team'] });
  };
  const change = useChange(words, reread);
  const ask = () => {
    const proposed: Record<string, unknown> = target.kind === 'address'
      ? { kind: values.kind, address: Object.fromEntries(['line1', 'line2', 'city', 'postalCode'].filter((k) => (values[k] ?? '').trim()).map((k) => [k, values[k]?.trim()])) }
      : Object.fromEntries(Object.entries(values).filter(([, v]) => v.trim() !== '').map(([k, v]) => [k, v.trim()]));
    const entityId = target.contact?.id ?? target.relation?.id;
    if (target.resend) return meApi.resubmitChange(target.resend.id, { proposed, rowVersion: target.resend.rowVersion });
    if (onBehalf) return teamApi.requestChange(onBehalf, { kind: target.kind, proposed });
    return meApi.requestChange({ kind: target.kind, ...(entityId ? { entityId } : {}), proposed, ...(employmentId ? { employmentId } : {}) });
  };
  const send = () => {
    setProblem(null);
    void change.run(
      async () => { try { return await ask(); } catch (e) { setProblem(e instanceof ApiProblem ? e : null); throw e; } },
      async (answer) => {
        toast.success(answer.status === 'applied' ? t('me.change.applied') : t('me.change.sent'));
        await reread();
        if (withProof && uploads.files.length > 0) {
          setSent(true);
          if (!(await uploads.start(answer.id))) return;
        }
        onOpenChange(false);
      });
  };
  const field = (...names: string[]) => { const found = names.map((n) => problem?.fieldErrors[n]?.[0]).find(Boolean); return found ? server(found) ?? found : null; };
  const general = problem && Object.keys(problem.fieldErrors).length ? null : change.problem;
  const text = (name: string, required = false) => <TextField key={name} label={t(`me.field.${name}` as 'me.field.value')} value={values[name] ?? ''} onChange={set(name)} maxLength={200} isRequired={required} error={field(name)} />;
  return (
    <Dialog title={t(`me.kind.${target.kind}` as 'me.kind.contact')} isOpen onOpenChange={(open) => { if (open || !change.busy) onOpenChange(open); }}
      actions={(close) => sent ? null : (<>
        <Button variant="quiet" isDisabled={change.busy} onPress={close}>{t('me.dialog.cancel')}</Button>
        <Button variant="primary" isPending={change.busy} isDisabled={!writable || mode === 'not_allowed'} onPress={send}>{mode === 'direct' ? t('me.change.save') : t('me.change.ask')}</Button>
      </>)}>
      <Banner tone={mode === 'direct' ? 'info' : 'warning'} title={mode === 'direct' ? t('me.change.direct') : mode === 'approval' ? t('me.change.approval') : t('me.change.notAllowed')}>{null}</Banner>
      {general && <Banner tone="danger" title={general}>{null}</Banner>}
      {sent ? <SentFiles uploads={uploads} done={() => onOpenChange(false)} /> : <>
      {target.kind === 'contact' && <>
        <SelectField label={t('me.field.kind')} isRequired options={rules.contactKinds.map((k) => ({ id: k, label: t(`me.contact.${k}` as 'me.contact.mobile') }))} value={values.kind ?? ''} onChange={set('kind')} error={field('kind')} />
        {text('value', true)}
      </>}
      {(target.kind === 'emergency_contact' || target.kind === 'dependent') && <>
        <SelectField label={t('me.field.relation')} isRequired options={codeOptions(rules.relations, lang)} value={values.relation ?? ''} onChange={set('relation')} error={field('relation')} />
        {text('fullName', true)}
        {text('phone')}
      </>}
      {target.kind === 'address' && <>
        <SelectField label={t('me.field.kind')} isRequired options={rules.addressKinds.map((k) => ({ id: k, label: t(`me.address.${k}` as 'me.address.current') }))} value={values.kind ?? ''} onChange={set('kind')} error={field('kind')} />
        {text('line1', true)}{text('line2')}{text('city', true)}{text('postalCode')}
        {field('address') && <span className="erp-error" role="alert">{field('address')}</span>}
      </>}
      {target.kind === 'marital_status' && <SelectField label={t('me.field.maritalStatus')} isRequired options={codeOptions(rules.maritalStatuses, lang)} value={values.maritalStatus ?? ''} onChange={set('maritalStatus')} error={field('maritalStatus')} />}
      {withProof && <ProofPicker uploads={uploads} isDisabled={change.busy} />}
      </>}
    </Dialog>
  );
}
