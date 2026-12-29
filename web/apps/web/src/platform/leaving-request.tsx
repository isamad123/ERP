// What the second person reads before they decide about a customer who leaves or moves (slice G19, R-3374): the contact, what was said about the copy and by whom, the files on hold, the copies elsewhere.
import { Banner } from '@erp/ui';
import type { MessageKey } from '@erp/i18n';
import type { RequestRow } from './api';
import { useWords } from './leaving-parts';
import './leaving-messages';

export default function LeavingRequest({ row }: { row: RequestRow }) {
  const { t, day, moment } = useWords();
  const p = row.payload;
  const text = (key: string) => typeof p[key] === 'string' ? p[key] : '';
  if (row.kind === 'tenant_move') return <p>{t('leave.move.to')}: <bdi className="erp-code">{text('to_cluster')}</bdi></p>;
  return (
    <>
      {row.kind === 'tenant_close' && <p>{t('leave.close.effect')}</p>}
      {row.kind === 'tenant_delete' && <Banner tone="warning">{t('leave.request.warning')}</Banner>}
      <ul>
        {text('contact_name') && <li>{t('leave.request.contact', { name: text('contact_name'), email: text('contact_email') })}</li>}
        {text('agreed_until') && <li>{t('leave.request.agreed', { day: day(text('agreed_until')) })}</li>}
        {text('repeats') && <li>{t('leave.request.repeats', { number: text('repeats') })}</li>}
        {text('closed_at') && <li>{t('leave.closedAt')}: {moment(text('closed_at'))}</li>}
        {text('copy_state') && <li>{t('leave.request.copy', { state: t(`leave.copy.${text('copy_state')}` as MessageKey), words: `${t(`leave.copy.by.${text('copy_via')}` as MessageKey, { by: text('copy_by') })}. ${text('copy_statement')}` })}</li>}
        {row.kind === 'tenant_delete' && !text('repeats') && <li>{t('leave.request.held', { n: String(p.files_held ?? 0) })}</li>}
        {row.kind === 'tenant_delete' && <li>{t('leave.cert.outside')}: {text('outside_until') ? t('leave.cert.outside.until', { day: day(text('outside_until')), note: text('outside_note') }) : t('leave.cert.outside.none', { note: text('outside_note') })}</li>}
      </ul>
    </>
  );
}
