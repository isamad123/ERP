// Shared pieces of the attendance capture screens (slice S1.27a): the answer of a punch as one line of words, and refusals as the server's own texts.
import { useText, type MessageKey } from '@erp/i18n';
import { Banner } from '@erp/ui';
import { ApiProblem } from '../../api/client';
import { useShell } from '../../shell/context';
import type { PunchResult } from '../../api/attendance';

export function useRefusal(): (error: unknown) => string {
  const { t, server } = useText();
  return (error) => {
    if (error instanceof ApiProblem) {
      if (error.status === 0) return t('att.error.network');
      return server(error.key) ?? t('att.error.generic');
    }
    return t('att.error.generic');
  };
}

const SCREEN_RIGHTS = ['hrm.attendance.kiosk', 'hrm.attendance.qr_display'];

/** Which account a shared tablet is signed in with (G1, R-3269): said to whoever opens the screen with an account that does more, never on the tablet itself. */
export function ScreenAccountNote() {
  const { t } = useText();
  const { me } = useShell();
  if (me.permissions.every((p) => SCREEN_RIGHTS.includes(p.code))) return null;
  return <Banner tone="info" title={t('att.screen.title')}>{t('att.screen.body')}</Banner>;
}

export const directionKey = (d: string): MessageKey => `att.direction.${d}` as MessageKey;
export const sourceKey = (s: string): MessageKey => `att.source.${s}` as MessageKey;

export function doneKey(result: PunchResult): MessageKey {
  if (result.status === 'already_received') return 'att.done.again';
  return result.direction === 'out' ? 'att.done.out' : 'att.done.in';
}
