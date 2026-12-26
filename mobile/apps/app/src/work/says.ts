// What the screens of slice S1.71a say about a result: the offline sentence, a busy tap, or the refusal in plain words (never the server's key).
import { hasMessage } from '@erp/mobile-i18n';
import type { MessageKey } from '@erp/mobile-i18n';
import { reasonOf } from '@erp/mobile-api-client';
import type { Translate } from '../shell/ui';
import type { Acted } from './base';

const KNOWN = ['not_found', 'forbidden', 'not_pending', 'closed', 'not_open', 'already_answered', 'online_only', 'note_too_long', 'too_long', 'subject_invalid', 'body_invalid', 'category_invalid', 'answers_invalid', 'choice_invalid', 'employment_required', 'query_invalid', 'wrong_status', 'rating_invalid',
  'already_open', 'contact_hr', 'no_notice_policy', 'last_day_before_today', 'employment_closed', 'concurrency', 'no_intake', 'type_invalid', 'party_invalid', 'summary_invalid', 'not_issued', 'already_acknowledged', 'return_already_asked', 'withdraw_waiting', 'withdraw_failed', 'not_current'];

export function refusalText(t: Translate, prefix: string, code: string): string {
  const key = `${prefix}.reason.${reasonOf(code, KNOWN)}`;
  return t(hasMessage(key) ? key : (`${prefix}.reason.generic` as MessageKey));
}

/** The sentence to show after an action; null when it went through. */
export function actedText<T>(t: Translate, prefix: string, out: Acted<T>, offline: MessageKey): string | null {
  if (out.kind === 'offline') return t(offline);
  return out.kind === 'refused' ? refusalText(t, prefix, out.code) : null;
}

/** A word from a list of known words, else `other`. */
export function word(t: Translate, prefix: string, code: string): string {
  const key = `${prefix}.${code}`;
  return t(hasMessage(key) ? key : (`${prefix}.other` as MessageKey));
}
