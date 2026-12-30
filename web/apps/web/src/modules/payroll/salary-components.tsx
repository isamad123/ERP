// Pay components (slice S1.86 item 1; FR-HRM-PAY-02, -03, -05): the list and the name, order and switches of a component by the engine, its versions, what is missing for payroll to use it, and a new
// version from a date. A formula is checked by the server before saving and answered in its words. No rate or statutory value is offered here: flags, labels and table codes are the customer's own.
import { useState } from 'react';
import { Route, Routes, useNavigate, useParams } from 'react-router';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Plus } from 'lucide-react';
import { EngineProvider, FormPage, ListPage, nameIn, type EngineApi, type FormValues, type Row, type TableMetadata, type ValidationSchema } from '@erp/engine';
import { useLocaleSettings, useText } from '@erp/i18n';
import { Banner, Button, CheckboxField, EmptyState, ScrollRegion, SelectField, StatusChip, TextAreaField, TextField, useToast } from '@erp/ui';
import metadataJson from '@erp/generated/metadata/hrm.pay_components.json';
import schemaJson from '@erp/generated/validation/hrm.pay_components.json';
import { sendText, unclear } from '../../api/client';
import { METHODS, PRO_RATA, salaryApi, type ComponentDetail, type FormulaCheck, type Method, type ProRata, type VersionBody, type VersionRow } from '../../api/salary';
import { useAnswerWords } from '../../app/answer';
import { useShell } from '../../shell/context';
import { codesOf } from './salary-model';
import { ChangeDialog, COMPONENTS_PATH, DayField, LoadProblem, Loading, SALARY_KEY, useCode, useCompanies, useShown } from './salary-parts';

const metadata = metadataJson as TableMetadata;
const schema = schemaJson as ValidationSchema;
const api: EngineApi = { send: sendText };
/** The flags payroll itself reads; every other flag is a code of the customer's own rules or pack. */
const ENGINE_FLAGS = ['statutory', 'income_tax', 'contribution'];

export default function ComponentsScreen() {
  return (
    <EngineProvider api={api}>
      <Routes>
        <Route index element={<ComponentList />} />
        <Route path="new" element={<ComponentForm />} />
        <Route path=":id" element={<ComponentForm />} />
      </Routes>
    </EngineProvider>
  );
}

function useTitle() {
  const { locale } = useLocaleSettings();
  return (row: FormValues) => `${String(row.code ?? '')} ${nameIn(row.nameI18n, locale)}`.trim();
}

function ComponentList() {
  const navigate = useNavigate();
  const { can, writable, activeCompany } = useShell();
  const { t } = useText();
  const title = useTitle();
  const { options } = useCompanies('hrm.pay_components.read');
  return (
    <ListPage metadata={metadata} columns={['code', 'nameI18n', 'kind', 'payslipOrder', 'isOneTimeAllowed', 'companyId', 'isActive']}
      companies={{ activeId: activeCompany?.id ?? null, options }}
      canCreate={writable && can('hrm.pay_components.create', activeCompany?.id)} canShare={can('cfg.saved_views.share')} canExport={can('itg.exports.run')} description={t('sal.comp.description')}
      onCreate={() => { void navigate(`${COMPONENTS_PATH}/new`); }} onOpen={(row: Row) => { void navigate(`${COMPONENTS_PATH}/${row.id}`); }} rowLabel={title} />
  );
}

function ComponentForm() {
  const { id } = useParams();
  const navigate = useNavigate();
  const toast = useToast();
  const { t } = useText();
  const { can, writable } = useShell();
  const title = useTitle();
  const creatable = useCompanies('hrm.pay_components.create');
  const readable = useCompanies('hrm.pay_components.read');
  return (
    <>
      <FormPage metadata={metadata} schema={schema} id={id ?? null}
        fields={id ? ['companyId', 'nameI18n', 'payslipOrder', 'isRecurring', 'isOneTimeAllowed', 'allowance', 'isActive'] : ['companyId', 'code', 'nameI18n', 'kind', 'payslipOrder', 'isRecurring', 'isOneTimeAllowed', 'allowance', 'isActive']}
        defaults={{ companyId: creatable.inHand, isActive: true, isRecurring: true, isOneTimeAllowed: false, nameI18n: {} }} companies={id ? readable.options : creatable.options}
        canCreate={writable && creatable.options.length > 0} canUpdate={writable && can('hrm.pay_components.update')} canDelete={false} canHistory={can('aud.history.view')} recordTitle={title}
        help={{ code: t('sal.comp.help.code'), payslipOrder: t('sal.comp.help.order'), isRecurring: t('sal.comp.help.recurring'), isOneTimeAllowed: t('sal.comp.help.oneTime'), allowance: t('sal.comp.help.allowance') }}
        onSaved={(row, created) => { toast.success(t(created ? 'sal.comp.created' : 'sal.saved')); if (created) void navigate(`${COMPONENTS_PATH}/${row.id}`, { replace: true }); }}
        onDeleted={() => { void navigate(COMPONENTS_PATH); }} onCancel={() => { void navigate(COMPONENTS_PATH); }} />
      {id && <Versions id={id} />}
    </>
  );
}

function Versions({ id }: { id: string }) {
  const { t, server } = useText();
  const { can, writable } = useShell();
  const shown = useShown();
  const code = useCode();
  const [adding, setAdding] = useState(false);
  const detail = useQuery({ queryKey: [...SALARY_KEY, 'component', id], queryFn: ({ signal }) => salaryApi.component(id, signal), retry: false });
  const others = useQuery({ queryKey: [...SALARY_KEY, 'components', detail.data?.companyId], queryFn: ({ signal }) => salaryApi.components(detail.data?.companyId ?? '', signal), enabled: detail.isSuccess });
  if (detail.isPending) return <div className="erp-page"><Loading /></div>;
  if (detail.isError) return <div className="erp-page"><LoadProblem error={detail.error} retry={() => { void detail.refetch(); }} /></div>;
  const c = detail.data;
  const codeOf = (x: string) => others.data?.find((o) => o.id === x)?.code ?? '…';
  const needs = (v: VersionRow) => v.formula ?? v.statutoryTableCode ?? v.baseComponentIds.map(codeOf).join(', ');
  return (
    <section className="erp-page erp-stack" aria-labelledby="erp-sal-versions">
      <h2 id="erp-sal-versions">{t('sal.ver.title')}</h2>
      <p className="erp-muted">{t('sal.ver.facts', { code: c.code, kind: code('kind', c.kind) })}</p>
      {c.incomplete.map((x) => (
        <Banner key={x} tone="warning" title={t('sal.ver.incomplete')}>{x === 'no_version' ? t('sal.ver.incomplete.version') : t('sal.ver.incomplete.table', { table: x.replace('statutory_table_missing:', '') })}</Banner>
      ))}
      {writable && can('hrm.pay_components.update', c.companyId) && <div><Button variant="secondary" icon={<Plus size={16} aria-hidden="true" />} onPress={() => setAdding(true)}>{t('sal.ver.new')}</Button></div>}
      {c.versions.length === 0 ? <EmptyState title={t('sal.ver.none')} /> : (
        <ScrollRegion label={t('sal.ver.title')}>
          <table className="erp-table erp-run-table" aria-label={t('sal.ver.title')}>
            <thead><tr>
              <th scope="col">{t('sal.col.from')}</th><th scope="col">{t('sal.col.until')}</th><th scope="col">{t('sal.ver.method')}</th><th scope="col">{t('sal.ver.uses')}</th><th scope="col">{t('sal.ver.proRata')}</th>
              <th scope="col">{t('sal.ver.flags')}</th><th scope="col">{t('sal.ver.tax')}</th>
            </tr></thead>
            <tbody>{[...c.versions].reverse().map((v) => (
              <tr key={v.id}>
                <th scope="row">{shown.day(v.validFrom)}{v.id === c.currentVersionId && <> <StatusChip status="active" label={t('sal.now')} /></>}</th>
                <td>{v.validTo ? shown.day(v.validTo) : t('sal.open')}</td>
                <td>{code('method', v.method)}</td>
                <td><bdi className="erp-code">{needs(v)}</bdi></td>
                <td>{code('proRata', v.proRataRule)}{v.proRataParams && ` (${shown.decimal(String(v.proRataParams.divisor))}, ${code('proRata', v.proRataParams.count)})`}</td>
                <td><bdi>{Object.entries(v.statutoryFlags).map(([word, on]) => (on ? word : t('sal.word.no', { word }))).join(', ')}</bdi></td>
                <td><bdi>{v.taxTreatment}</bdi></td>
              </tr>
            ))}</tbody>
          </table>
        </ScrollRegion>
      )}
      {adding && <NewVersion component={c} others={(others.data ?? []).filter((o) => o.id !== c.id)} serverText={server} onClose={() => setAdding(false)} />}
    </section>
  );
}

function NewVersion({ component, others, serverText, onClose }: { component: ComponentDetail; others: { id: string; code: string }[]; serverText: (key: string) => string | null; onClose: () => void }) {
  const { t } = useText();
  const toast = useToast();
  const queryClient = useQueryClient();
  const code = useCode();
  const last = component.versions.at(-1);
  const lastFlags = Object.keys(last?.statutoryFlags ?? {}).filter((f) => last?.statutoryFlags[f]);
  const [from, setFrom] = useState('');
  const [method, setMethod] = useState<Method>(last?.method ?? 'fixed');
  const [formula, setFormula] = useState(last?.formula ?? '');
  const [bases, setBases] = useState<string[]>(last?.baseComponentIds ?? []);
  const [table, setTable] = useState(last?.statutoryTableCode ?? '');
  const [rule, setRule] = useState<ProRata>(last?.proRataRule ?? 'none');
  const [divisor, setDivisor] = useState(String(last?.proRataParams?.divisor ?? ''));
  const [count, setCount] = useState(last?.proRataParams?.count ?? 'calendar_days');
  const [engineFlags, setEngineFlags] = useState(lastFlags.filter((f) => ENGINE_FLAGS.includes(f)));
  // G6 (R-3282): the words the company's own rules look for are offered, so none is misspelt; "not taxed, on purpose" writes a plain no to every word that would add the part to the taxable income.
  const words = component.words ?? { tax: [], other: [], kinds: [] };
  const offered = [...words.tax.map((w) => w.word), ...words.other];
  const adds = words.tax.filter((w) => w.effect === 'added').map((w) => w.word);
  const [marks, setMarks] = useState(lastFlags.filter((f) => offered.includes(f)));
  const [notTaxed, setNotTaxed] = useState(adds.length > 0 && adds.every((w) => last?.statutoryFlags[w] === false));
  const [flags, setFlags] = useState(lastFlags.filter((f) => !ENGINE_FLAGS.includes(f) && !offered.includes(f)).join(', '));
  const unknown = offered.length > 0 ? codesOf(flags).filter((f) => !offered.includes(f)) : [];
  const [tax, setTax] = useState(last?.taxTreatment ?? '');
  const [tried, setTried] = useState(false);
  const badDivisor = rule === 'custom' && !/^\d{1,3}$/.test(divisor.trim());
  const toggle = (list: string[], x: string, on: boolean) => (on ? [...list, x] : list.filter((y) => y !== x));
  const body = (): VersionBody => ({
    validFrom: from, method, proRataRule: rule,
    ...(method === 'formula' ? { formula: formula.trim() } : {}), ...(method === 'percent_of' ? { baseComponentIds: bases } : {}), ...(method === 'table_lookup' ? { statutoryTableCode: table.trim() } : {}),
    ...(rule === 'custom' ? { proRataParams: { divisor: Number(divisor.trim()), count } } : {}),
    statutoryFlags: Object.fromEntries([
      ...Object.entries(last?.statutoryFlags ?? {}).filter(([f, on]) => !on && !adds.includes(f)), ...(notTaxed ? adds.map((f): [string, boolean] => [f, false]) : []),
      ...[...engineFlags, ...marks, ...codesOf(flags)].map((f): [string, boolean] => [f, true]),
    ]), ...(tax.trim() ? { taxTreatment: tax.trim() } : {}),
  });
  return (
    <ChangeDialog title={t('sal.ver.new')} action={t('sal.ver.save')} help={t(last ? 'sal.ver.help.next' : 'sal.ver.help.first')} onClose={onClose}
      ready={() => { setTried(true); return from !== '' && !badDivisor; }} send={() => salaryApi.addVersion(component.id, body())}
      onDone={async () => { toast.success(t('sal.ver.added')); await queryClient.invalidateQueries({ queryKey: SALARY_KEY }); onClose(); }}>
      <DayField label={t('sal.col.from')} value={from} onChange={setFrom} error={tried && from === '' ? t('sal.need.date') : null} />
      <SelectField label={t('sal.ver.method')} isRequired options={METHODS.map((m) => ({ id: m, label: code('method', m) }))} value={method} onChange={(m) => setMethod(m as Method)} help={t(`sal.method.help.${method}`)} />
      {method === 'formula' && <FormulaField companyId={component.companyId} value={formula} onChange={setFormula} codes={others.map((o) => o.code)} serverText={serverText} />}
      {method === 'percent_of' && (
        <fieldset className="erp-stack"><legend>{t('sal.ver.bases')}</legend>
          {others.map((o) => <CheckboxField key={o.id} label={o.code} isSelected={bases.includes(o.id)} onChange={(on) => setBases(toggle(bases, o.id, on))} />)}
        </fieldset>
      )}
      {method === 'table_lookup' && <TextField label={t('sal.ver.table')} isRequired isCode maxLength={40} value={table} onChange={setTable} help={t('sal.ver.table.help')} />}
      <SelectField label={t('sal.ver.proRata')} isRequired options={PRO_RATA.map((r) => ({ id: r, label: code('proRata', r) }))} value={rule} onChange={(r) => setRule(r as ProRata)} help={t('sal.ver.proRata.help')} />
      {rule === 'custom' && (
        <>
          <TextField label={t('sal.ver.divisor')} isRequired inputMode="numeric" maxLength={3} value={divisor} onChange={setDivisor} error={tried && badDivisor ? t('sal.need.number') : null} />
          <SelectField label={t('sal.ver.count')} options={['calendar_days', 'working_days'].map((r) => ({ id: r, label: code('proRata', r) }))} value={count} onChange={setCount} />
        </>
      )}
      <fieldset className="erp-stack"><legend>{t('sal.ver.flags')}</legend>
        {ENGINE_FLAGS.map((f) => <CheckboxField key={f} label={t(`sal.flag.${f as 'statutory'}`)} isSelected={engineFlags.includes(f)} onChange={(on) => setEngineFlags(toggle(engineFlags, f, on))} />)}
        {words.tax.map((w) => (
          <CheckboxField key={w.word} label={t(`sal.word.${w.effect}`, { word: w.word })} isSelected={marks.includes(w.word)} onChange={(on) => { setMarks(toggle(marks, w.word, on)); if (on && w.effect === 'added') setNotTaxed(false); }} />
        ))}
        {adds.length > 0 && <CheckboxField label={t('sal.word.notTaxed')} help={t('sal.word.notTaxed.help')} isSelected={notTaxed} onChange={(on) => { setNotTaxed(on); if (on) setMarks(marks.filter((w) => !adds.includes(w))); }} />}
        {words.other.map((w) => <CheckboxField key={w} label={t('sal.word.other', { word: w })} isSelected={marks.includes(w)} onChange={(on) => setMarks(toggle(marks, w, on))} />)}
        <TextField label={t('sal.ver.flags.other')} isCode maxLength={400} value={flags} onChange={setFlags} help={t('sal.ver.flags.help')} />
        <div role="status">{unknown.length > 0 && <Banner tone="info">{t('sal.word.unknown', { words: unknown.join(', ') })}</Banner>}</div>
      </fieldset>
      <TextField label={t('sal.ver.tax')} isCode maxLength={40} value={tax} onChange={setTax} help={words.kinds.length > 0 ? `${t('sal.ver.tax.help')} ${t('sal.ver.tax.kinds', { kinds: words.kinds.join(', ') })}` : t('sal.ver.tax.help')} />
    </ChangeDialog>
  );
}

function FormulaField({ companyId, value, onChange, codes, serverText }: { companyId: string; value: string; onChange: (text: string) => void; codes: string[]; serverText: (key: string) => string | null }) {
  const { t } = useText();
  const words = useAnswerWords(t('sal.error'));
  const [answer, setAnswer] = useState<{ tone: 'info' | 'danger'; text: string } | null>(null);
  const names = useQuery({ queryKey: [...SALARY_KEY, 'input-names'], queryFn: ({ signal }) => salaryApi.inputNames(signal), staleTime: 300_000 });
  const said = (c: FormulaCheck) => (c.valid ? { tone: 'info' as const, text: t('sal.formula.good') }
    : { tone: 'danger' as const, text: c.problems.map((p) => `${serverText(p.error) ?? p.error}${p.name ? ` (${p.name})` : ''}`).join(' ') });
  const check = useMutation({ mutationFn: () => salaryApi.checkFormula(companyId, value), onSuccess: (c) => setAnswer(said(c)), onError: (e) => setAnswer({ tone: 'danger', text: unclear(e) ? t('sal.error') : words(e) }) });
  return (
    <div className="erp-stack">
      <TextAreaField label={t('sal.formula')} isRequired value={value} onChange={(x) => { onChange(x); setAnswer(null); }} help={t('sal.formula.help')} />
      <div><Button variant="secondary" isPending={check.isPending} onPress={() => check.mutate()}>{t('sal.formula.check')}</Button></div>
      <div role="status">{answer && <Banner tone={answer.tone}>{answer.text}</Banner>}</div>
      <details>
        <summary>{t('sal.formula.names')}</summary>
        <p><bdi className="erp-code">{codes.join(', ')}</bdi></p>
        <ul>{(names.data?.items ?? []).map((n) => <li key={n.name}><bdi className="erp-code">{n.formula}</bdi> {serverText(n.labelKey)}</li>)}</ul>
      </details>
    </div>
  );
}
