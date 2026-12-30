// Shared pieces of the payroll journal screens (slice S1.45; FR-XM-27, D-43): the preview of journal lines with its worklist of unmapped items and the export bar, the result of an
// export, and the money, date and refusal helpers. No amount is worked out here: every figure is the server's, shown through the exact-decimal formatter.
import { useState } from 'react';
import { Link } from 'react-router';
import { Banner, Button, EmptyState, ScrollRegion, SelectField, useToast } from '@erp/ui';
import { formatDate, formatInteger, formatMoney, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { journalApi, SOURCE_TYPES, type JournalExport, type JournalPreview } from '../../api/journals';
import './journals-messages';
import './runs.css';

export const JOURNALS_PATH = '/payroll/journals';
export const MAPPINGS_TAB_PATH = `${JOURNALS_PATH}?tab=mappings`;

/** Money from the server's number with the event's currency (display only). */
export function useJournalMoney() {
  const { locale, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  return (value: number | null | undefined, currency: string): string => (value === null || value === undefined ? '' : formatMoney(String(value), currency, lang, numbers));
}

export function useJournalDate() {
  const { locale, timeZone, numbers } = useLocaleSettings();
  return (day: string): string => formatDate(`${day.slice(0, 10)}T12:00:00Z`, locale === 'ur' ? 'ur' : 'en', timeZone, numbers);
}

export function useCount() {
  const { numbers } = useLocaleSettings();
  return (n: number) => formatInteger(n, numbers);
}

/** Text of a source type or a mapping kind; a code this screen does not know is shown as it is (never hidden). */
export function useJournalCodes() {
  const { t } = useText();
  return {
    source: (code: string) => ((SOURCE_TYPES as readonly string[]).includes(code) ? t(`jrn.source.${code}` as MessageKey) : code),
    kind: (code: string) => (['pay_component', 'liability', 'payment', 'loan', 'expense', 'expense_reimbursement', 'held_salary_release', 'early_salary_payment', 'benefit_claim'].includes(code) ? t(`jrn.kind.${code}` as MessageKey) : code),
  };
}

/** The plain-words text of a refused request (the server's text for its key, never the raw key). */
export function useJournalRefusal() {
  const { t, server } = useText();
  return (error: unknown): string => {
    if (error instanceof ApiProblem) {
      if (error.status === 0) return t('jrn.error.network');
      if (error.status === 403) return t('jrn.error.denied');
      return server(error.errors[0] ?? error.key) ?? t('jrn.error.generic');
    }
    return t('jrn.error.generic');
  };
}

export const isDenied = (e: unknown) => e instanceof ApiProblem && e.status === 403;

/** The list of payroll items that have no account yet, each with the way to the mapping editor. */
export function UnmappedList({ unmapped }: { unmapped: JournalPreview['unmapped'] }) {
  const { t } = useText();
  const codes = useJournalCodes();
  return (
    <Banner tone="warning" title={t('jrn.unmapped.title')}>
      <p>{t('jrn.unmapped.help')}</p>
      <ScrollRegion label={t('jrn.unmapped.table')}>
        <table className="erp-table erp-run-table">
          <caption className="erp-visually-hidden">{t('jrn.unmapped.table')}</caption>
          <thead><tr><th scope="col">{t('jrn.unmapped.kind')}</th><th scope="col">{t('jrn.unmapped.key')}</th><th scope="col">{t('jrn.unmapped.allocation')}</th><th scope="col"><span className="erp-visually-hidden">{t('jrn.unmapped.fix')}</span></th></tr></thead>
          <tbody>
            {unmapped.map((u) => (
              <tr key={`${u.kind}|${u.key}|${u.allocation ?? ''}`}>
                <td>{codes.kind(u.kind)}</td>
                <td><bdi>{u.key}</bdi></td>
                <td>{u.allocation ? <bdi>{u.allocation}</bdi> : '—'}</td>
                <td><Link className="erp-link" to={MAPPINGS_TAB_PATH} aria-label={t('jrn.unmapped.fix.aria', { key: u.key })}>{t('jrn.unmapped.fix')}</Link></td>
              </tr>
            ))}
          </tbody>
        </table>
      </ScrollRegion>
    </Banner>
  );
}

interface PreviewProps {
  preview: JournalPreview;
  currency: string;
  formats: string[];
  /** The person may export (permission, and the company is not read-only); without it the button is not shown. */
  canExport: boolean;
  busy: boolean;
  exportLabel: string;
  onExport: (format: string) => void;
}

/** The journal lines an export would write, the totals, the unmapped worklist and the export bar (format and button). */
export function PreviewPanel({ preview, currency, formats, canExport, busy, exportLabel, onExport }: PreviewProps) {
  const { t } = useText();
  const money = useJournalMoney();
  const day = useJournalDate();
  const count = useCount();
  const [format, setFormat] = useState<string | null>(null);
  const chosen = format ?? formats[0] ?? '';
  const incomplete = preview.unmapped.length > 0 || !preview.exportable;
  const reason = preview.unmapped.length > 0 ? t('jrn.export.blocked.unmapped') : !preview.balanced ? t('jrn.export.blocked.unbalanced') : !preview.exportable ? t('jrn.export.blocked.other') : null;
  return (
    <section aria-label={t('jrn.preview.title')} className="erp-stack">
      <h2 className="erp-h3">{t('jrn.preview.title')}</h2>
      {preview.unmapped.length > 0 && <UnmappedList unmapped={preview.unmapped} />}
      {preview.lines.length === 0 ? <EmptyState title={t('jrn.preview.empty')} /> : (
        <ScrollRegion label={t('jrn.preview.table')}>
          <table className="erp-table erp-run-table">
            <caption className="erp-visually-hidden">{t('jrn.preview.table')}</caption>
            <thead>
              <tr>
                <th scope="col">{t('jrn.col.line')}</th><th scope="col">{t('jrn.col.reference')}</th><th scope="col">{t('jrn.col.date')}</th><th scope="col">{t('jrn.col.account')}</th>
                <th scope="col">{t('jrn.col.debit')}</th><th scope="col">{t('jrn.col.credit')}</th><th scope="col">{t('jrn.col.allocation')}</th><th scope="col">{t('jrn.col.project')}</th>
                <th scope="col">{t('jrn.col.memo')}</th><th scope="col">{t('jrn.col.reverses')}</th>
              </tr>
            </thead>
            <tbody>
              {preview.lines.map((l) => (
                <tr key={`${l.lineNo}|${l.reference}`}>
                  <td>{count(l.lineNo)}</td>
                  <td><bdi>{l.reference}</bdi></td>
                  <td>{day(l.date)}</td>
                  <td><bdi>{l.account}</bdi></td>
                  <td>{money(l.debit, l.currency)}</td>
                  <td>{money(l.credit, l.currency)}</td>
                  <td>{l.allocation ? <bdi>{l.allocation}</bdi> : '—'}</td>
                  <td>{l.project ? <bdi>{l.project}</bdi> : '—'}</td>
                  <td>{l.memo ?? '—'}</td>
                  <td>{l.reverses ? <bdi>{l.reverses}</bdi> : '—'}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </ScrollRegion>
      )}
      <dl className="erp-run-facts">
        <dt>{t('jrn.preview.totalDebit')}</dt><dd>{money(preview.totalDebit, currency)}</dd>
        <dt>{t('jrn.preview.totalCredit')}</dt><dd>{money(preview.totalCredit, currency)}</dd>
      </dl>
      {!preview.balanced && <Banner tone="danger">{t('jrn.preview.unbalanced')}</Banner>}
      {canExport && (
        <div className="erp-row erp-wrap">
          {formats.length > 0 && <SelectField label={t('jrn.export.format')} options={formats.map((f) => ({ id: f, label: f }))} value={chosen} onChange={setFormat} />}
          <Button variant="primary" isPending={busy} isDisabled={incomplete || busy || chosen === ''} onPress={() => onExport(chosen)}>{exportLabel}</Button>
        </div>
      )}
      {canExport && reason && <p className="erp-muted" role="status">{reason}</p>}
    </section>
  );
}

/** What an export made: lines, total, checksum, whether it is the file made before, and the download. */
export function ExportResult({ item, canDownload }: { item: JournalExport; canDownload: boolean }) {
  const { t } = useText();
  const toast = useToast();
  const money = useJournalMoney();
  const count = useCount();
  const [busy, setBusy] = useState(false);
  const refusal = useJournalRefusal();
  const download = async () => {
    setBusy(true);
    try { await journalApi.download(item); } catch (e) { toast.error(refusal(e)); } finally { setBusy(false); }
  };
  return (
    <Banner tone="success" title={t('jrn.result.title')}>
      <dl className="erp-run-facts">
        <dt>{t('jrn.result.lines')}</dt><dd>{count(item.lineCount)}</dd>
        <dt>{t('jrn.result.total')}</dt><dd>{money(item.totalDebit, item.currency)}</dd>
        <dt>{t('jrn.result.checksum')}</dt><dd><bdi>{item.checksum}</bdi></dd>
      </dl>
      {item.reused && <p role="status">{t('jrn.result.reused')}</p>}
      {canDownload && <Button variant="secondary" isPending={busy} onPress={() => { void download(); }}>{t('jrn.download')}</Button>}
    </Banner>
  );
}
