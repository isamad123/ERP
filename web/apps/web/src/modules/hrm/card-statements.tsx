// Corporate card statements (slice S1.75d; FR-HRM-EXP-08, FR-XM-32, GHR-06): the list at `/card-statements`, the import at `/card-statements/new` (a CSV or Excel file: the person chooses the columns
// and how dates are written, checks what was read and states who pays the card issuer) and one statement at `/card-statements/:id` with its transactions: matched, waiting for a choice or ignored
// with a reason. On a statement the company pays, a matched expense is not reimbursed; one that already was is listed and nothing is taken back.
import { useState } from 'react';
import { Route, Routes, useNavigate, useParams } from 'react-router';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { EngineProvider, ListPage, useDocumentTitle, type EngineApi, type Row, type TableMetadata } from '@erp/engine';
import { Banner, Button, Dialog, EmptyState, ErrorPanel, Link, PageHeader, ScrollRegion, SelectField, Skeleton, StatusChip, TextField, useToast, type Status } from '@erp/ui';
import { formatInteger, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import metadataJson from '@erp/generated/metadata/hrm.card_statements.json';
import { ApiProblem, sendText } from '../../api/client';
import { cardsApi, DATE_FORMATS, type CardColumns, type CardFileRead, type CardLine, type PaidBy } from '../../api/travel';
import { useShell } from '../../shell/context';
import { FilePicker } from '../admin/imports-parts';
import { Money, useExpenseRefusal } from './expense-parts';
import { useCompanyOptions } from './expenses';
import { useDay } from './trips';
import './expenses.css';
import './trips-messages';

const api: EngineApi = { send: sendText };
const PATH = '/card-statements';
const CHIP: Record<CardLine['status'], Status> = { unmatched: 'pending', matched: 'approved', ignored: 'inactive' };
const COLUMNS = ['date', 'amount', 'currency', 'merchant', 'reference', 'employeeNo'] as const;

export default function CardStatementsScreen() {
  return (
    <EngineProvider api={api}>
      <Routes><Route index element={<Statements />} /><Route path="new" element={<ImportStatement />} /><Route path=":id" element={<Statement />} /></Routes>
    </EngineProvider>
  );
}

function Statements() {
  const navigate = useNavigate();
  const { can, writable, activeCompany } = useShell();
  const { t } = useText();
  return (
    <ListPage metadata={metadataJson as TableMetadata} columns={['statementRef', 'cardIssuer', 'periodStart', 'periodEnd', 'currencyCode', 'paidBy', 'lineCount']}
      companies={{ activeId: activeCompany?.id ?? null, options: useCompanyOptions() }} canCreate={writable && can('hrm.card_statements.manage')} canShare={can('cfg.saved_views.share')}
      canExport={can('itg.exports.run')} description={t('card.list.description')} onCreate={() => { void navigate(`${PATH}/new`); }}
      onOpen={(row: Row) => { void navigate(`${PATH}/${String(row.id)}`); }} rowLabel={(row) => String(row.statementRef ?? '')} />
  );
}

function ImportStatement() {
  const { t, server } = useText();
  const { can, writable, activeCompany, me } = useShell();
  const { numbers } = useLocaleSettings();
  const navigate = useNavigate();
  const toast = useToast();
  const refusal = useExpenseRefusal();
  const queryClient = useQueryClient();
  const f = useDay();
  const companies = useCompanyOptions();
  const [file, setFile] = useState<File | null>(null);
  const [headers, setHeaders] = useState<string[]>([]);
  const [columns, setColumns] = useState<CardColumns>({ date: null, amount: null, currency: null, merchant: null, reference: null, employeeNo: null });
  const [format, setFormat] = useState('');
  const [read, setRead] = useState<CardFileRead | null>(null);
  const [company, setCompany] = useState(activeCompany?.id ?? me.defaultCompanyId ?? companies[0]?.id ?? '');
  const [ref, setRef] = useState('');
  const [issuer, setIssuer] = useState('');
  const [currency, setCurrency] = useState('');
  const [paidBy, setPaidBy] = useState<PaidBy | ''>('');
  useDocumentTitle(t('card.new.title'));
  const open = useMutation({ mutationFn: (picked: File) => cardsApi.headers(picked), onSuccess: (a) => { setHeaders(a.headers); setColumns(a.columns); } });
  const check = useMutation({ mutationFn: () => cardsApi.read(file as File, columns, format), onSuccess: setRead });
  const save = useMutation({
    mutationFn: () => cardsApi.create({
      companyId: company, statementRef: ref.trim(), ...(issuer.trim() ? { cardIssuer: issuer.trim() } : {}), currencyCode: currency.trim().toUpperCase(), paidBy: paidBy as PaidBy,
      lines: (read as CardFileRead).lines.map((l) => ({ date: l.date, amount: l.amount, ...(l.currencyCode ? { currencyCode: l.currencyCode } : {}), ...(l.merchant ? { merchant: l.merchant } : {}), ...(l.reference ? { reference: l.reference } : {}), ...(l.employeeNo ? { employeeNo: l.employeeNo } : {}) })),
    }),
    onSuccess: async (done) => {
      toast.success(t('card.imported', { matched: formatInteger(done.matched, numbers), waiting: formatInteger(done.unmatched, numbers) }));
      await queryClient.invalidateQueries({ queryKey: ['engine', 'hrm.card_statements'] });
      void navigate(`${PATH}/${done.id}`, { replace: true });
    },
  });
  const failure = open.error ?? check.error ?? save.error;
  const fields = failure instanceof ApiProblem ? failure.fieldErrors : {};
  const error = (name: string) => (fields[name]?.[0] ? server(fields[name][0]) ?? t('trip.error') : null);
  // A line the server refused (an employee number nobody in the company has), by the row of the file.
  const refused = Object.entries(fields).flatMap(([name, keys]) => { const at = /^lines\[(\d+)\]$/.exec(name); const row = at && read?.lines[Number(at[1])]?.rowNo; return row ? [{ row, key: keys[0] ?? '' }] : []; }).slice(0, 50);
  const pick = (next: File | null) => { setFile(next); setHeaders([]); setRead(null); open.reset(); check.reset(); save.reset(); if (next) open.mutate(next); };
  const heading = <PageHeader title={t('card.new.title')} description={t('card.new.description')} actions={<Link href={PATH}>{t('card.back')}</Link>} />;
  if (!can('hrm.card_statements.manage')) return <div className="erp-page">{heading}<EmptyState title={t('trip.denied')}>{t('trip.denied.body')}</EmptyState></div>;
  const ready = !!read && read.lines.length > 0 && read.problemCount === 0 && !!company && !!ref.trim() && currency.trim().length === 3 && paidBy !== '';
  return (
    <div className="erp-page">{heading}
      <div className="erp-stack">
        {failure && <Banner tone="danger">{refused.length > 0 ? <ul>{refused.map((p) => <li key={p.row}>{t('card.problem.row', { row: formatInteger(p.row, numbers) })} {server(p.key)}</li>)}</ul> : refusal(failure)}</Banner>}
        <FilePicker label={t('card.file')} help={t('card.file.help')} accept=".csv,.xlsx" onChange={pick} error={error('file')} />
        {open.isPending && <Skeleton lines={3} />}
        {headers.length > 0 && (
          <section aria-label={t('card.columns')} className="erp-stack">
            <h2>{t('card.columns')}</h2>
            <div className="erp-exp-fields">
              {COLUMNS.map((c) => (
                <SelectField key={c} label={t(`card.column.${c}` as MessageKey)} isRequired={c === 'date' || c === 'amount'} value={columns[c] ?? '-'} error={error(`columns.${c}`)}
                  onChange={(v) => { setColumns({ ...columns, [c]: v === '-' ? null : v }); setRead(null); }} options={[{ id: '-', label: t('card.column.none') }, ...headers.filter(Boolean).map((h) => ({ id: h, label: h }))]} />))}
              <SelectField label={t('card.dateFormat')} isRequired value={format || null} onChange={(v) => { setFormat(v); setRead(null); }} options={DATE_FORMATS.map((d) => ({ id: d, label: d }))} error={error('dateFormat')} />
            </div>
            <div className="erp-row"><Button variant="secondary" isDisabled={!columns.date || !columns.amount || !format} isPending={check.isPending} onPress={() => check.mutate()}>{t('card.check')}</Button></div>
          </section>)}
        {read && (
          <section aria-label={t('card.preview')} className="erp-stack">
            <h2>{t('card.preview')}</h2>
            <p role="status">{t('card.preview.count', { count: formatInteger(read.lines.length, numbers) })}</p>
            {read.problemCount > 0 && (
              <Banner tone="danger" title={t('card.problems', { count: formatInteger(read.problemCount, numbers) })}>
                <ul>{read.problems.map((p) => <li key={`${p.rowNo}-${p.column}`}>{t('card.problem.row', { row: formatInteger(p.rowNo, numbers) })} {server(p.error)}</li>)}</ul>
              </Banner>)}
            {read.lines.length > 0 && (
              <ScrollRegion label={t('card.preview')}>
                <table className="erp-table erp-exp-table"><caption className="erp-visually-hidden">{t('card.preview')}</caption>
                  <thead><tr><th scope="col">{t('card.column.date')}</th><th scope="col">{t('card.column.amount')}</th><th scope="col">{t('card.column.merchant')}</th><th scope="col">{t('card.column.reference')}</th><th scope="col">{t('card.column.employeeNo')}</th></tr></thead>
                  <tbody>{read.lines.slice(0, 20).map((l) => <tr key={l.rowNo}><td>{f(l.date)}</td><td><Money value={l.amount} currency={l.currencyCode ?? (currency.trim().length === 3 ? currency.trim().toUpperCase() : 'XXX')} /></td><td><bdi>{l.merchant}</bdi></td><td><bdi>{l.reference}</bdi></td><td><bdi>{l.employeeNo}</bdi></td></tr>)}</tbody>
                </table>
              </ScrollRegion>)}
            <div className="erp-exp-fields">
              {companies.length > 1 && <SelectField label={t('card.company')} isRequired value={company} onChange={setCompany} options={companies} error={error('companyId')} />}
              <TextField label={t('card.ref')} isRequired maxLength={200} value={ref} onChange={setRef} error={error('statementRef')} />
              <TextField label={t('card.issuer')} maxLength={200} value={issuer} onChange={setIssuer} />
              <TextField label={t('card.currency')} help={t('card.currency.help')} isRequired maxLength={3} value={currency} onChange={setCurrency} error={error('currencyCode')} />
              <SelectField label={t('card.paidBy')} isRequired value={paidBy || null} onChange={(v) => setPaidBy(v as PaidBy)} error={error('paidBy')}
                options={[{ id: 'company', label: t('card.paidBy.company') }, { id: 'employee', label: t('card.paidBy.employee') }]} {...(paidBy ? { help: t(`card.paidBy.${paidBy}.help` as MessageKey) } : {})} />
            </div>
            <div className="erp-row"><Button variant="primary" isDisabled={!ready || !writable} isPending={save.isPending} onPress={() => save.mutate()}>{t('card.import')}</Button></div>
          </section>)}
      </div>
    </div>
  );
}

function Statement() {
  const { id = '' } = useParams();
  const { t } = useText();
  const { can, writable } = useShell();
  const { numbers } = useLocaleSettings();
  const toast = useToast();
  const refusal = useExpenseRefusal();
  const queryClient = useQueryClient();
  const f = useDay();
  const [show, setShow] = useState<'all' | CardLine['status'] | 'late'>('all');
  const [choose, setChoose] = useState<CardLine | null>(null);
  const key = ['hrm', 'cards', id];
  const view = useQuery({ queryKey: key, queryFn: ({ signal }) => cardsApi.lines(id, signal), enabled: !!id, retry: false });
  const refresh = async () => { await queryClient.invalidateQueries({ queryKey: key }); await queryClient.invalidateQueries({ queryKey: ['hrm', 'expenses'] }); };
  const rematch = useMutation({ mutationFn: () => cardsApi.rematch(id), onSuccess: async (d) => { toast.success(t('card.imported', { matched: formatInteger(d.matched, numbers), waiting: formatInteger(d.unmatched, numbers) })); await refresh(); }, onError: (e) => toast.error(refusal(e)) });
  const undo = useMutation({ mutationFn: (line: string) => cardsApi.unmatch(line), onSuccess: async () => { toast.success(t('card.undone')); await refresh(); }, onError: (e) => toast.error(refusal(e)) });
  const title = view.data ? t('card.title', { ref: view.data.statement.statementRef }) : t('card.titleLoading');
  useDocumentTitle(title);
  const heading = <PageHeader title={title} actions={<Link href={PATH}>{t('card.back')}</Link>} />;
  if (view.isPending) return <div className="erp-page">{heading}<Skeleton lines={8} /></div>;
  if (view.isError) {
    const status = view.error instanceof ApiProblem ? view.error.status : 0;
    return <div className="erp-page">{heading}{status === 404 ? <EmptyState title={t('card.gone')} /> : status === 403 ? <EmptyState title={t('trip.denied')}>{t('trip.denied.body')}</EmptyState>
      : <ErrorPanel title={t('card.loadError')} message={refusal(view.error)} action={<Button onPress={() => { void view.refetch(); }}>{t('trip.retry')}</Button>} />}</div>;
  }
  const { statement: s, items } = view.data;
  const late = items.filter((l) => l.alreadyReimbursed);
  const count = (status: CardLine['status']) => items.filter((l) => l.status === status).length;
  const rows = items.filter((l) => show === 'all' || (show === 'late' ? l.alreadyReimbursed : l.status === show));
  const manage = can('hrm.card_statements.manage') && writable;
  return (
    <div className="erp-page">{heading}
      <div className="erp-stack">
        <p><strong>{t(`card.paidBy.${s.paidBy}` as MessageKey)}</strong> {t(`card.paidBy.${s.paidBy}.help` as MessageKey)}</p>
        {late.length > 0 && <Banner tone="warning" title={t('card.late', { count: formatInteger(late.length, numbers) })}>{t('card.late.body')}</Banner>}
        <div className="erp-row erp-wrap">
          <SelectField label={t('card.show')} value={show} onChange={(v) => setShow(v as typeof show)} options={[
            { id: 'all', label: t('card.show.all', { count: formatInteger(items.length, numbers) }) }, ...(['unmatched', 'matched', 'ignored'] as const).map((x) => ({ id: x, label: t(`card.show.${x}` as MessageKey, { count: formatInteger(count(x), numbers) }) })),
            { id: 'late', label: t('card.show.late', { count: formatInteger(late.length, numbers) }) }]} />
          {manage && count('unmatched') > 0 && <Button variant="secondary" isPending={rematch.isPending} onPress={() => rematch.mutate()}>{t('card.rematch')}</Button>}
        </div>
        {rows.length === 0 ? <EmptyState title={t('card.empty')} /> : (
          <ScrollRegion label={t('card.lines')}>
            <table className="erp-table erp-exp-table"><caption className="erp-visually-hidden">{t('card.lines')}</caption>
              <thead><tr><th scope="col">{t('card.column.date')}</th><th scope="col">{t('card.column.employeeNo')}</th><th scope="col">{t('card.column.merchant')}</th><th scope="col">{t('card.column.reference')}</th><th scope="col">{t('card.column.amount')}</th><th scope="col">{t('trip.status')}</th><th scope="col">{t('card.actions')}</th></tr></thead>
              <tbody>{rows.map((l) => (
                <tr key={l.id}>
                  <td>{f(l.date)}</td><td><bdi>{l.employeeNo}</bdi></td><td><bdi>{l.merchant}</bdi></td><td><bdi>{l.reference}</bdi></td><td><Money value={l.amount} currency={l.currencyCode} /></td>
                  <td><StatusChip status={CHIP[l.status]} label={t(`card.status.${l.status}` as MessageKey)} />
                    {l.method && <p className="erp-small erp-muted">{t(`card.method.${l.method}` as MessageKey)}</p>}{l.alreadyReimbursed && <p className="erp-small">{t('card.late.line')}</p>}{l.ignoreReason && <p className="erp-small"><bdi>{l.ignoreReason}</bdi></p>}</td>
                  <td>{manage && (l.status === 'unmatched'
                    ? <Button variant="secondary" onPress={() => setChoose(l)} aria-label={t('card.choose.for', { merchant: l.merchant ?? '', day: f(l.date) })}>{t('card.choose')}</Button>
                    : <Button variant="quiet" isPending={undo.isPending && undo.variables === l.id} onPress={() => undo.mutate(l.id)} aria-label={t('card.undo.for', { merchant: l.merchant ?? '', day: f(l.date) })}>{t('card.undo')}</Button>)}</td>
                </tr>))}
              </tbody>
            </table>
          </ScrollRegion>)}
      </div>
      {choose && <ChooseDialog line={choose} onClose={() => setChoose(null)} onDone={async () => { setChoose(null); await refresh(); }} />}
    </div>
  );
}

function ChooseDialog({ line, onClose, onDone }: { line: CardLine; onClose: () => void; onDone: () => Promise<void> }) {
  const { t } = useText();
  const toast = useToast();
  const refusal = useExpenseRefusal();
  const f = useDay();
  const [reason, setReason] = useState('');
  const options = useQuery({ queryKey: ['hrm', 'cards', 'candidates', line.id], queryFn: ({ signal }) => cardsApi.candidates(line.id, signal), retry: false });
  const act = useMutation({ mutationFn: (claimLine: string | null) => (claimLine ? cardsApi.match(line.id, claimLine) : cardsApi.ignore(line.id, reason.trim())), onSuccess: async (_a, c) => { toast.success(t(c ? 'card.matched' : 'card.ignored')); await onDone(); } });
  return (
    <Dialog title={t('card.choose.title')} isOpen onOpenChange={(o) => { if (!o) onClose(); }} actions={(close) => <Button variant="quiet" onPress={close}>{t('card.close')}</Button>}>
      <div className="erp-stack">
        <p>{f(line.date)} · <bdi>{line.merchant}</bdi> · <Money value={line.amount} currency={line.currencyCode} /></p>
        {act.isError && <Banner tone="danger">{refusal(act.error)}</Banner>}
        {options.isPending && <Skeleton lines={2} />}
        {options.isError && <p role="alert">{refusal(options.error)}</p>}
        {options.data && (options.data.length === 0 ? <p>{t('card.choose.none')}</p> : (
          <ul className="erp-exp-lines" aria-label={t('card.choose.list')}>
            {options.data.map((c) => (
              <li key={c.claimLineId} className="erp-card erp-exp-line"><span><bdi>{c.claimNo}</bdi> · <bdi>{c.employeeNo}</bdi> · {f(c.date)} · <Money value={c.amount} currency={c.currencyCode} /></span>
                <Button variant="secondary" isPending={act.isPending && act.variables === c.claimLineId} onPress={() => act.mutate(c.claimLineId)}>{t('card.choose.this', { no: c.claimNo })}</Button></li>))}
          </ul>))}
        <TextField label={t('card.ignore.reason')} help={t('card.ignore.help')} maxLength={500} value={reason} onChange={setReason} />
        <div className="erp-row"><Button variant="secondary" isDisabled={!reason.trim()} isPending={act.isPending && act.variables === null} onPress={() => act.mutate(null)}>{t('card.ignore')}</Button></div>
      </div>
    </Dialog>
  );
}
