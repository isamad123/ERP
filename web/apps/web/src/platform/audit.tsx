// The platform audit (slice S1.17a Build item 4; FR-ADM-PLT-10): every sign-in, failure and action of vendor staff, newest
// first, with filters (dates, action, outcome, customer) and "show more". Times are UTC. The details are the server's record as
// written (codes and ids, never a secret); the screen only shows them.
import { useEffect, useState } from 'react';
import { useInfiniteQuery } from '@tanstack/react-query';
import type { CalendarDate } from '@internationalized/date';
import { Button, DateField, EmptyState, ErrorPanel, PageHeader, ScrollRegion, SelectField, Skeleton, StatusChip, TextField, type Status } from '@erp/ui';
import { formatDateTime, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { consoleApi, ConsoleProblem, type AuditPage as Page } from './api';
import '../modules/admin/users.css';

interface Filters { from: CalendarDate | null; to: CalendarDate | null; action: string; outcome: string; tenant: string }

const EMPTY: Filters = { from: null, to: null, action: '', outcome: 'any', tenant: '' };
const CHIP: Record<string, Status> = { success: 'approved', refused: 'blocked', failed: 'rejected' };

function query(f: Filters): Record<string, string> {
  const q: Record<string, string> = { limit: '50' };
  if (f.from) q.from = `${f.from.toString()}T00:00:00Z`;
  if (f.to) q.to = `${f.to.add({ days: 1 }).toString()}T00:00:00Z`;
  if (f.action.trim()) q.action = f.action.trim();
  if (f.outcome !== 'any') q.outcome = f.outcome;
  if (f.tenant.trim()) q.tenant = f.tenant.trim();
  return q;
}

export default function AuditPage() {
  const { t } = useText();
  const { locale, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  useEffect(() => { document.title = `${t('pc.audit.title')} – ${t('pc.product')}`; }, [t]);
  const [draft, setDraft] = useState<Filters>(EMPTY);
  const [applied, setApplied] = useState<Filters>(EMPTY);
  const pages = useInfiniteQuery({
    queryKey: ['platform', 'audit', query(applied)],
    initialPageParam: null as { before: string; beforeId: string } | null,
    queryFn: ({ pageParam, signal }) => consoleApi.audit({ ...query(applied), ...(pageParam ?? {}) }, signal),
    getNextPageParam: (last: Page) => {
      const end = last.rows.at(-1);
      return last.more && end ? { before: end.occurredAt, beforeId: end.id } : null;
    },
  });
  const rows = pages.data?.pages.flatMap((p) => p.rows) ?? [];
  const failure = pages.error instanceof ConsoleProblem ? pages.error : null;
  const outcomes = [
    { id: 'any', label: t('pc.audit.any') },
    { id: 'success', label: t('pc.audit.outcome.success') },
    { id: 'refused', label: t('pc.audit.outcome.refused') },
    { id: 'failed', label: t('pc.audit.outcome.failed') },
  ];
  return (
    <div className="erp-page erp-stack">
      <PageHeader title={t('pc.audit.title')} description={t('pc.audit.description')} />
      <form className="erp-console-filters" onSubmit={(e) => { e.preventDefault(); setApplied(draft); }}>
        <DateField label={t('pc.audit.from')} value={draft.from} onChange={(v) => setDraft({ ...draft, from: v as CalendarDate | null })} />
        <DateField label={t('pc.audit.to')} value={draft.to} onChange={(v) => setDraft({ ...draft, to: v as CalendarDate | null })} />
        <TextField label={t('pc.audit.action')} value={draft.action} onChange={(v) => setDraft({ ...draft, action: v })} maxLength={80} />
        <SelectField label={t('pc.audit.outcome')} value={draft.outcome} onChange={(v) => setDraft({ ...draft, outcome: v })} options={outcomes} />
        <TextField label={t('pc.audit.tenant')} value={draft.tenant} onChange={(v) => setDraft({ ...draft, tenant: v })} maxLength={40} />
        <div className="erp-console-filter-actions">
          <Button type="submit" variant="primary">{t('pc.audit.search')}</Button>
          <Button variant="quiet" onPress={() => { setDraft(EMPTY); setApplied(EMPTY); }}>{t('pc.audit.clear')}</Button>
        </div>
      </form>
      {pages.isPending ? <Skeleton lines={6} /> : pages.isError && rows.length === 0 ? (
        <ErrorPanel message={failure?.status === 403 ? t('pc.audit.denied') : t('pc.audit.loadError')}
          action={<Button variant="primary" onPress={() => { void pages.refetch(); }}>{t('pc.audit.search')}</Button>} />
      ) : rows.length === 0 ? <EmptyState title={t('pc.audit.empty')} /> : (
        <>
          <ScrollRegion label={t('pc.audit.region')}>
            <table className="erp-table erp-table-stack">
              <caption className="erp-visually-hidden">{t('pc.audit.title')}</caption>
              <thead><tr>
                <th scope="col">{t('pc.audit.col.when')}</th><th scope="col">{t('pc.audit.col.person')}</th><th scope="col">{t('pc.audit.col.action')}</th>
                <th scope="col">{t('pc.audit.col.outcome')}</th><th scope="col">{t('pc.audit.col.tenant')}</th><th scope="col">{t('pc.audit.col.address')}</th>
                <th scope="col">{t('pc.audit.col.details')}</th>
              </tr></thead>
              <tbody>
                {rows.map((r) => (
                  <tr key={r.id}>
                    <th scope="row">{formatDateTime(r.occurredAt, lang, 'UTC', numbers)}</th>
                    <td><bdi>{r.email ?? t('pc.audit.unknownPerson')}</bdi></td>
                    <td><bdi className="erp-code">{r.action}</bdi></td>
                    <td>{r.outcome ? <StatusChip status={CHIP[r.outcome] ?? 'info'} label={t(`pc.audit.outcome.${r.outcome}` as MessageKey)} /> : null}</td>
                    <td><bdi className="erp-code">{r.tenantCode ?? ''}</bdi></td>
                    <td><bdi className="erp-code">{r.ipAddress ?? ''}</bdi></td>
                    <td><bdi className="erp-code erp-console-details">{r.details}</bdi></td>
                  </tr>
                ))}
              </tbody>
            </table>
          </ScrollRegion>
          {pages.hasNextPage && <Button variant="secondary" isPending={pages.isFetchingNextPage} onPress={() => { void pages.fetchNextPage(); }}>{t('pc.audit.more')}</Button>}
        </>
      )}
    </div>
  );
}
