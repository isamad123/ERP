// One candidate as staff may see them, with the consents they gave (slice S1.100 item 2; FR-HRM-REC-09, REC-12, BR-12; R-3143): to what, which privacy notice, when and how, until when, and when it was
// withdrawn. A withdrawal is a record of its own on the server and ends every earlier consent of its kind. The page says what is recorded and draws no conclusion from it.
import { useQuery } from '@tanstack/react-query';
import { Button, Dialog, ErrorPanel, Skeleton } from '@erp/ui';
import { formatDate, formatDateTime, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { recruitmentApi, type Candidate } from '../../api/recruitment';
import { ProfileLines } from './recruitment-profile';
import './recruitment-messages';

type Recorded = NonNullable<Candidate['consents']>[number];
export interface ConsentLine { kind: string; version: string | null; channel: string | null; givenAt: string | null; expiresAt: string | null; withdrawnAt: string | null }

/** The records of the server, oldest first, as one line per consent given; a withdrawal nobody gave a consent for stands alone. Newest first. */
export function consentLines(records: readonly Recorded[]): ConsentLine[] {
  const lines: ConsentLine[] = [];
  for (const r of records) {
    if (r.action !== 'withdrawn') {
      // A recruiter's record made while no notice was published carries the word "recorded" in place of a version.
      const none = r.channel === 'recruiter' && r.noticeVersion === 'recorded';
      lines.push({ kind: r.kind, version: none ? null : r.noticeVersion, channel: r.channel, givenAt: r.givenAt, expiresAt: r.expiresAt, withdrawnAt: null });
      continue;
    }
    const open = lines.filter((l) => l.kind === r.kind && l.withdrawnAt === null);
    if (open.length === 0) lines.push({ kind: r.kind, version: null, channel: null, givenAt: null, expiresAt: null, withdrawnAt: r.givenAt });
    for (const l of open) l.withdrawnAt = r.givenAt;
  }
  return lines.reverse();
}

export default function CandidateDialog({ id, onClose }: { id: string; onClose: () => void }) {
  const { t, server } = useText();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  // Each reading is written to the access log: read once, and forgotten when the page is closed.
  const row = useQuery({ queryKey: ['hrm', 'recruitment', 'candidate', id], queryFn: ({ signal }) => recruitmentApi.candidate(id, signal), gcTime: 0, staleTime: Infinity, retry: false, refetchOnWindowFocus: false, refetchOnReconnect: false });
  const c = row.data;
  // A 4xx is a refusal also without a text of its own (R-3145), told in words that fit reading.
  const told = (e: unknown) => {
    if (!(e instanceof ApiProblem)) return t('rec.err.other');
    return server(e.key) ?? (e.status === 0 ? t('error.network') : e.status < 500 ? t('rec.cand.refused', { code: e.key }) : t('rec.err.other'));
  };
  const at = (value: string | null) => (value ? formatDateTime(value, lang, timeZone, numbers) : null);
  const lines = consentLines(c?.consents ?? []);
  return (
    <Dialog title={t('rec.cand.dialog')} isOpen onOpenChange={(open) => { if (!open) onClose(); }} drawer>
      {row.isPending && <Skeleton />}
      {row.isError && !c && <ErrorPanel message={told(row.error)}
        reference={row.error instanceof ApiProblem ? row.error.reference : null} action={<Button onPress={() => { void row.refetch(); }}>{t('common.retry')}</Button>} />}
      {c && (
        <>
          <h3><bdi>{[c.firstName, c.lastName].filter(Boolean).join(' ') || t('rec.app.hidden')}</bdi></h3>
          <dl className="erp-careers-grid">
            {c.email && <div><dt>{t('car.email')}</dt><dd><bdi>{c.email}</bdi></dd></div>}
            {c.phone && <div><dt>{t('car.phone')}</dt><dd><bdi dir="ltr">{c.phone}</bdi></dd></div>}
            {c.city && <div><dt>{t('car.city')}</dt><dd><bdi>{c.city}</bdi></dd></div>}
          </dl>
          <ProfileLines profile={c.profile} />
          <h4>{t('rec.cand.applications')}</h4>
          <ul>{(c.applicationsInView ?? []).map((a) => (
            <li key={a.id}><bdi>{a.postingTitle}</bdi> · {formatDate(a.submittedAt, lang, timeZone, numbers)} · {t(`rec.app.status.${a.status}` as MessageKey)}</li>
          ))}</ul>
          <h4>{t('rec.cons.title')}</h4>
          {lines.length === 0 ? <p className="erp-muted">{t('rec.cons.none')}</p> : (
            <ul className="erp-stack" aria-label={t('rec.cons.title')}>{lines.map((l, i) => (
              <li key={i}>
                <strong>{t(`rec.cons.kind.${l.kind}` as MessageKey)}</strong>
                <dl className="erp-careers-grid">
                  <div><dt>{t('rec.cons.given')}</dt><dd>{at(l.givenAt) ?? t('rec.cons.notGiven')}{l.channel ? <> · {t(`rec.cons.by.${l.channel}` as MessageKey)}</> : null}</dd></div>
                  {l.givenAt && <div><dt>{t('rec.cons.version')}</dt><dd>{l.version === null ? t('rec.cons.noVersion') : <bdi>{l.version}</bdi>}</dd></div>}
                  {l.expiresAt && <div><dt>{t('rec.cons.until')}</dt><dd>{at(l.expiresAt)}</dd></div>}
                  <div><dt>{t('rec.cons.withdrawn')}</dt><dd>{at(l.withdrawnAt) ?? t('rec.cons.not')}</dd></div>
                </dl>
              </li>
            ))}</ul>
          )}
        </>
      )}
    </Dialog>
  );
}
