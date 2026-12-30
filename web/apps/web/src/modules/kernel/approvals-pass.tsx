// Passing a waiting request on to somebody else (G26, B110; FR-KRN-WFL-09, FR-XM-32, R-3925): the person whose turn it is, or an administrator, chooses who decides instead, with a reason. The people offered are the
// server's own answer (never who sent the request or whom it is about, nobody for a confidential kind); it asks again when the request is passed on and when they decide.
import { useCallback, useState } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { Banner, Button, Dialog, SelectField, TextAreaField, useToast, type Option } from '@erp/ui';
import { isolate, useLocaleSettings, useText } from '@erp/i18n';
import { useAnswerWords, useChange } from '../../app/answer';
import { nameOf, workflow, type Waiting } from '../../api/workflow';
import { PersonPicker } from '../admin/users-parts';
import './inbox-messages';

/** `waiting`: the turns that can be passed on; one that waits for nobody says so. */
export function PassOnDialog({ title, waiting, onClose }: { title: string; waiting: readonly Waiting[]; onClose: (done: boolean) => void }) {
  const { t } = useText();
  const { locale } = useLocaleSettings();
  const toast = useToast();
  const client = useQueryClient();
  const change = useChange(useAnswerWords(t('passOn.error')), () => client.invalidateQueries({ queryKey: ['wf'] }));
  const [task, setTask] = useState(waiting[0]?.taskId ?? '');
  const [person, setPerson] = useState<Option | null>(null);
  const [reason, setReason] = useState('');
  const find = useCallback(async (text: string, signal: AbortSignal): Promise<Option[]> => (await workflow.people(task, text, signal)).map((p) => ({ id: p.id, label: p.displayName, detail: p.username })), [task]);
  const who = (w: Waiting) => w.person ?? (w.role ? t('passOn.queue', { role: nameOf(w.role, locale) }) : null);
  const turn = waiting.find((w) => w.taskId === task);
  const now = turn ? who(turn) : null;
  const send = () => change.run(() => workflow.passOn(task, person?.id ?? '', reason.trim()), async () => {
    toast.success(t('passOn.done', { title: isolate(title), person: isolate(person?.label ?? '') }));
    await client.invalidateQueries({ queryKey: ['wf'] });
    onClose(true);
  });
  return (
    <Dialog title={t('passOn.title', { title: isolate(title) })} isOpen onOpenChange={(open) => { if (!open && !change.busy) onClose(false); }}
      actions={() => (<>
        <Button variant="secondary" isDisabled={change.busy} onPress={() => onClose(false)}>{t('common.cancel')}</Button>
        <Button variant="primary" isPending={change.busy} isDisabled={!person || reason.trim() === ''} onPress={() => { void send(); }}>{t('passOn.action')}</Button>
      </>)}>
      <div className="erp-stack">
        {waiting.length > 1 && <SelectField label={t('passOn.task')} value={task} onChange={(v) => { setTask(v); setPerson(null); }} options={waiting.map((w) => ({ id: w.taskId, label: who(w) ?? t('passOn.nobody') }))} />}
        <p>{now ? t('passOn.effect', { who: isolate(now) }) : t('passOn.effect.nobody')}</p>
        <PersonPicker key={task} label={t('passOn.person')} help={t('passOn.person.help')} value={person} onChange={setPerson} find={find} isRequired />
        <TextAreaField label={t('passOn.reason')} isRequired value={reason} onChange={setReason} maxLength={500} />
        {change.problem && <Banner tone="danger">{change.problem}</Banner>}
      </div>
    </Dialog>
  );
}
