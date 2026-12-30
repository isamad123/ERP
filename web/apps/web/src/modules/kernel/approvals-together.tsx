// Approving several gifts of one kind in one step (G28, R-3455; line B111): roles given to people, roles given to groups, people joining a group. The dialog shows every single one with all it says (whom, which role, which company, from when until
// when, who asked and why); nothing is chosen beforehand. The server decides each by itself (own requests, segregation of duties, companies, what the approver holds) and answers for each; a refused one stops nobody else.
import { useState } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { Button, CheckboxField, Dialog, StatusChip, TextAreaField } from '@erp/ui';
import { formatDateTime, formatInteger, isolate, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { useAnswerWords, useChange } from '../../app/answer';
import { changes, nameOf, type ChangeRequest, type TogetherResult } from '../../api/workflow';
import { ChangeFacts, useChangeHeading } from './approvals-change-parts';

/** What can be approved together, and the words of the button that starts it. */
export const GIFTS = {
  'iam.role.assign': 'approvals.together.open.assign',
  'iam.group.assign': 'approvals.together.open.group',
  'iam.group.add_member': 'approvals.together.open.member',
} as const satisfies Record<string, MessageKey>;
export type GiftKind = keyof typeof GIFTS;

export function TogetherApproval({ items, onClose }: { items: readonly ChangeRequest[]; onClose: () => void }) {
  const { t, server } = useText();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const client = useQueryClient();
  const heading = useChangeHeading();
  const [chosen, setChosen] = useState<ReadonlySet<string>>(new Set());
  const [comment, setComment] = useState('');
  const [result, setResult] = useState<TogetherResult | null>(null);
  const change = useChange(useAnswerWords(t('approvals.actionError')), () => client.invalidateQueries({ queryKey: ['wf'] }));
  const ids = items.filter((i) => chosen.has(i.id)).map((i) => i.id);
  const choose = (id: string, on: boolean) => setChosen((old) => { const next = new Set(old); if (on) next.add(id); else next.delete(id); return next; });
  const send = () => { void change.run(() => changes.approveTogether(ids, comment.trim() || null), async (answer) => { setResult(answer); await client.invalidateQueries({ queryKey: ['wf'] }); }); };
  const kind = items[0]?.kind as GiftKind;
  return (
    <Dialog title={t(GIFTS[kind])} isOpen onOpenChange={(open) => { if (!open && !change.busy) onClose(); }}
      actions={() => result ? <Button variant="primary" onPress={onClose}>{t('common.close')}</Button> : (
        <>
          <Button variant="secondary" isDisabled={change.busy} onPress={onClose}>{t('common.cancel')}</Button>
          <Button variant="primary" isPending={change.busy} isDisabled={ids.length === 0} onPress={send}>{t('approvals.together.confirm', { count: ids.length, shown: formatInteger(ids.length, numbers) })}</Button>
        </>
      )}>
      {result ? (
        <div className="erp-stack" role="status">
          <p>{t('approvals.together.summary', { done: formatInteger(result.approved, numbers), refused: formatInteger(result.refused, numbers) })}</p>
          <ul className="erp-bulk-results">
            {result.results.map((r) => {
              const item = items.find((i) => i.id === r.requestId);
              return (
                <li key={r.requestId}>
                  <StatusChip status={r.outcome === 'approved' ? 'approved' : r.outcome === 'failed' ? 'pending' : 'rejected'}
                    label={t(r.outcome === 'approved' ? 'approvals.bulk.approved' : r.outcome === 'failed' ? 'approvals.together.unknown' : 'approvals.bulk.refused')} />{' '}
                  {item && heading(item)}
                  {item && <ChangeFacts change={item} />}
                  {r.error && <p className="erp-muted">{server(r.error) ?? r.error}</p>}
                  {r.sod.length > 0 && <p className="erp-muted">{t('approvals.together.rule', { rules: r.sod.map((s) => isolate(nameOf(s.name, locale) || s.code)).join(', ') })}</p>}
                </li>
              );
            })}
          </ul>
        </div>
      ) : (
        <div className="erp-stack">
          <p>{t('approvals.together.choose')}</p>
          <CheckboxField label={t('approvals.together.all', { count: formatInteger(items.length, numbers) })} isSelected={ids.length === items.length} isDisabled={change.busy} onChange={(on) => setChosen(new Set(on ? items.map((i) => i.id) : []))} />
          <ul className="erp-change-list">
            {items.map((i) => (
              <li key={i.id} className="erp-change-card erp-stack" aria-label={heading(i)}>
                <CheckboxField label={t('approvals.together.one', { change: heading(i) })} isSelected={chosen.has(i.id)} isDisabled={change.busy} onChange={(on) => choose(i.id, on)} />
                <ChangeFacts change={i} />
                <p className="erp-muted">{t('approvals.changes.asked', { who: i.requestedByName ? isolate(i.requestedByName) : t('approvals.unknownPerson'), when: formatDateTime(i.requestedAt, lang, timeZone, numbers) })}</p>
                {i.reason && <p>{t('approvals.changes.reason', { reason: i.reason })}</p>}
              </li>
            ))}
          </ul>
          <TextAreaField label={t('approvals.dialog.comment')} value={comment} onChange={setComment} maxLength={2000} error={change.problem} />
        </div>
      )}
    </Dialog>
  );
}
