// One line of a request's history: what happened, who did it (and for whom), when, and the comment, reason, question or answer. Shared by the approver's inbox (S1.12d) and the
// requester's own page (S1.95).
import { formatDateTime, isolate, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import type { HistoryEntry } from '../../api/workflow';

const EVENTS = ['started', 'task_assigned', 'approved', 'rejected', 'returned', 'info_requested', 'info_answered', 'reassigned', 'claimed', 'released', 'reminded', 'escalated',
  'escalation_not_possible', 'step_skipped', 'cannot_assign', 'task_closed', 'resubmitted', 'withdrawn', 'cancelled', 'completed'] as const;

export function HistoryRow({ entry }: { entry: HistoryEntry }) {
  const { t } = useText();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const event = (EVENTS as readonly string[]).includes(entry.event) ? (`approvals.event.${entry.event}` as MessageKey) : 'approvals.event.other';
  const note = ['comment', 'reason', 'question', 'answer'].map((k) => entry.details[k]).find((v): v is string => typeof v === 'string' && v.length > 0);
  const who = entry.actorName ? isolate(entry.actorName) : t('approvals.history.system');
  return (
    <li className="erp-stack">
      <strong>{t(event)}</strong>
      <span>{entry.actingForName ? t('approvals.history.byFor', { who, for: isolate(entry.actingForName) }) : entry.actorName ? <bdi>{entry.actorName}</bdi> : who}</span>
      <time className="erp-muted" dateTime={entry.at}>{formatDateTime(entry.at, locale === 'ur' ? 'ur' : 'en', timeZone, numbers)}</time>
      {note && <q><bdi>{note}</bdi></q>}
    </li>
  );
}
