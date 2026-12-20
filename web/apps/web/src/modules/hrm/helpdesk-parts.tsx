// What the helpdesk screens share: the refusal text, the status chip, date formatting and the localized name of a setup row.
import { StatusChip, type Status } from '@erp/ui';
import { formatDateTime, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import './helpdesk-messages';

export const HELPDESK_KEY = ['hrm', 'helpdesk'] as const;
const TONE: Record<string, Status> = { open: 'pending', pending_requester: 'on_hold', resolved: 'approved', closed: 'inactive', merged: 'inactive' };

export function useHelpdeskRefusal(): (error: unknown) => string {
  const { t, server } = useText();
  return (error) => {
    if (error instanceof ApiProblem) {
      if (error.status === 0) return t('hd.error.network');
      const key = Object.values(error.fieldErrors)[0]?.[0] ?? error.key;
      return server(key) ?? t('hd.error.generic');
    }
    return t('hd.error.generic');
  };
}

export function TicketChip({ status }: { status: string }) {
  const { t } = useText();
  return <StatusChip status={TONE[status] ?? 'inactive'} label={t(`hd.status.${status}` as MessageKey)} />;
}

export function useHelpdeskFormat() {
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  return { when: (at: string | null) => (at ? formatDateTime(at, lang, timeZone, numbers) : ''), name: (n: Record<string, string> | null | undefined) => (n ? (n[lang] ?? n.en ?? '') : '') };
}
