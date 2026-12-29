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
  if (row.kind === 'tenant_resume') return null; // nothing to add, but its refusal ("the deletion has begun") has its words in this catalogue
  if (row.kind === 'tenant_move') return <p>{t('pcl.move.to')}: <bdi className="erp-code">{text('to_cluster')}</bdi></p>;
  return (
    <>
      {row.kind === 'tenant_close' && <><p>{t('pcl.close.effect')}</p>{!text('repeats') && <Banner tone="warning">{t('pcl.close.first')}</Banner>}</>}
      {row.kind === 'tenant_delete' && <Banner tone="warning">{t('pcl.request.warning')}</Banner>}
      <ul>
        {text('contact_name') && <li>{t('pcl.request.contact', { name: text('contact_name'), email: text('contact_email') })}</li>}
        {text('agreed_until') && <li>{t('pcl.request.agreed', { day: day(text('agreed_until')) })}</li>}
        {text('repeats') && <li>{t('pcl.request.repeats', { number: text('repeats') })}</li>}
        {text('closed_at') && <li>{t('pcl.closedAt')}: {moment(text('closed_at'))}</li>}
        {text('copy_state') && <li>{t('pcl.request.copy', { state: t(`pcl.copy.${text('copy_state')}` as MessageKey), words: `${t(`pcl.copy.by.${text('copy_via')}` as MessageKey, { by: text('copy_by') })}. ${text('copy_statement')}` })}</li>}
        {row.kind === 'tenant_delete' && !text('repeats') && <li>{t('pcl.request.held', { n: String(p.files_held ?? 0) })}</li>}
        {row.kind === 'tenant_delete' && <li>{t('pcl.cert.outside')}: {text('outside_until') ? t('pcl.cert.outside.until', { day: day(text('outside_until')), note: text('outside_note') }) : t('pcl.cert.outside.none', { note: text('outside_note') })}</li>}
      </ul>
    </>
  );
}
