// HR's policy publications screen (slice S1.24c; FR-HRM-DOC-06): the publications in the caller's scope with status, audience and acceptance, a draft with its PDF, titles in two languages and an audience
// rule (the same conditions as policy assignments), publishing, a new version (which replaces the old one and asks everybody again), withdrawing, and the acceptance report with its export.
// What a person sees is decided by the server (data scope); a publication that is hidden from them is simply not in the list.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { EngineProvider, ExportButton, useDocumentTitle, type EngineApi } from '@erp/engine';
import { Banner, Button, CheckboxField, Dialog, EmptyState, ErrorPanel, PageHeader, ScrollRegion, SelectField, Skeleton, StatusChip, TextAreaField, TextField, useToast, type Status } from '@erp/ui';
import { formatDate, formatInteger, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem, sendText } from '../../api/client';
import type { PolicyType } from '../../api/policies';
import { publicationsApi, type AudienceCondition, type PublicationEntry, type PublicationPerson, type PublicationReport } from '../../api/publications';
import { useShell } from '../../shell/context';
import { RuleEditor } from '../hr/policy-assignments';
import { useTypes } from '../hr/policies-common';
import { toInputs, type DraftCondition } from '../hr/policies-model';
import './publications-messages';

export const PUBLICATIONS_KEY = ['hrm', 'policy-publications'] as const;
const STATUSES = ['draft', 'published', 'withdrawn', 'superseded'] as const;
const TONE: Record<string, Status> = { draft: 'draft', published: 'approved', withdrawn: 'rejected', superseded: 'inactive' };
const ATTRIBUTES: PolicyType['attributes'] = ['unit', 'location', 'branch', 'grade', 'employee_type'];
const exportApi: EngineApi = { send: sendText };

export const titleOf = (title: Record<string, string>, lang: string, fallback = '') => title[lang] ?? title.en ?? Object.values(title)[0] ?? fallback;

export function useRefusal(): (error: unknown) => string {
  const { t, server } = useText();
  return (error) => {
    if (error instanceof ApiProblem) return error.status === 0 ? t('pub.error.network') : server(error.key) ?? t('pub.error.generic');
    return t('pub.error.generic');
  };
}

/** Opens a PDF in a new tab through the signed-in client (no token in an address). */
export async function openPdf(blob: Promise<Blob>): Promise<void> {
  const url = URL.createObjectURL(await blob);
  window.open(url, '_blank', 'noopener');
  window.setTimeout(() => URL.revokeObjectURL(url), 60_000);
}

export default function PublicationsScreen() {
  const { t } = useText();
  const { can } = useShell();
  useDocumentTitle(t('pub.title'));
  if (!can('hrm.policy_publications.read') || !can('hrm.policy_publications.create')) return <div className="erp-page"><PageHeader title={t('pub.title')} /><EmptyState title={t('pub.denied')} /></div>;
  return (
    <div className="erp-page">
      <PageHeader title={t('pub.title')} description={t('pub.description')} />
      <PublicationList />
    </div>
  );
}

function PublicationList() {
  const { t } = useText();
  const { can, writable } = useShell();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const toast = useToast();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const [status, setStatus] = useState('all');
  const [editing, setEditing] = useState<PublicationEntry | 'new' | null>(null);
  const [withdrawing, setWithdrawing] = useState<PublicationEntry | null>(null);
  const [reporting, setReporting] = useState<PublicationEntry | null>(null);
  const list = useQuery({ queryKey: [...PUBLICATIONS_KEY, status], queryFn: ({ signal }) => publicationsApi.list(status, signal) });
  const refresh = () => queryClient.invalidateQueries({ queryKey: PUBLICATIONS_KEY });
  const publish = useMutation({
    mutationFn: (e: PublicationEntry) => publicationsApi.publish(e.id, e.rowVersion),
    onSuccess: async () => { toast.success(t('pub.published')); await refresh(); },
    onError: (e) => toast.error(refusal(e)),
  });
  const version = useMutation({
    mutationFn: (e: PublicationEntry) => publicationsApi.newVersion(e.id),
    onSuccess: async (draft) => { toast.success(t('pub.versionStarted')); await refresh(); setEditing(draft); },
    onError: (e) => toast.error(refusal(e)),
  });
  const items = list.data?.items ?? [];
  const date = (d: string | null) => (d ? <bdi>{formatDate(d, lang, timeZone, numbers)}</bdi> : '');
  return (
    <div className="erp-stack">
      <div className="erp-row erp-wrap">
        {can('hrm.policy_publications.create') && <Button variant="primary" isDisabled={!writable} onPress={() => setEditing('new')}>{t('pub.act.new')}</Button>}
      </div>
      <SelectField label={t('pub.filter.status')} options={[{ id: 'all', label: t('pub.filter.status.all') }, ...STATUSES.map((s) => ({ id: s, label: t(`pub.status.${s}` as MessageKey) }))]} value={status} onChange={setStatus} />
      {list.isPending && <Skeleton />}
      {list.isError && <ErrorPanel title={t('pub.loadError')} message={refusal(list.error)} />}
      {list.data && (items.length === 0 ? <EmptyState title={t('pub.empty')}>{t('pub.empty.body')}</EmptyState> : (
        <ScrollRegion label={t('pub.title')}>
          <table className="erp-table erp-pos-table">
            <thead><tr>
              <th scope="col">{t('pub.col.title')}</th><th scope="col">{t('pub.col.version')}</th><th scope="col">{t('pub.col.status')}</th><th scope="col">{t('pub.col.audience')}</th>
              <th scope="col">{t('pub.col.accepted')}</th><th scope="col">{t('pub.col.published')}</th><th scope="col">{t('pub.col.actions')}</th>
            </tr></thead>
            <tbody>{items.map((e) => (
              <tr key={e.id}>
                <td>{titleOf(e.title, lang, e.policyCode ?? '')}{e.policyCode ? <> · <bdi className="erp-code">{e.policyCode}</bdi></> : null}</td>
                <td><bdi>{formatInteger(e.version, numbers)}</bdi></td>
                <td><StatusChip status={TONE[e.status] ?? 'inactive'} label={t(`pub.status.${e.status}` as MessageKey)} />
                  {e.withdrawReason ? <div className="erp-muted">{e.withdrawReason}</div> : null}</td>
                <td><bdi>{e.status === 'draft' ? '' : formatInteger(e.audience, numbers)}</bdi></td>
                <td><bdi>{e.status === 'draft' || !e.requiresAck ? '' : formatInteger(e.acknowledged, numbers)}</bdi></td>
                <td>{date(e.publishedAt)}</td>
                <td className="erp-row erp-wrap">
                  <Button variant="quiet" onPress={() => { void openPdf(publicationsApi.file(e.id)).catch((x: unknown) => toast.error(refusal(x))); }}>{t('pub.act.open')}</Button>
                  {e.status === 'draft' && can('hrm.policy_publications.update') && <Button variant="quiet" isDisabled={!writable} onPress={() => setEditing(e)}>{t('pub.act.edit')}</Button>}
                  {e.status === 'draft' && can('hrm.policy_publications.publish') && <Button variant="quiet" isDisabled={!writable || publish.isPending} onPress={() => publish.mutate(e)}>{t('pub.act.publish')}</Button>}
                  {e.status === 'published' && can('hrm.policy_publications.create') && <Button variant="quiet" isDisabled={!writable || version.isPending} onPress={() => version.mutate(e)}>{t('pub.act.newVersion')}</Button>}
                  {e.status === 'published' && can('hrm.policy_publications.withdraw') && <Button variant="quiet" isDisabled={!writable} onPress={() => setWithdrawing(e)}>{t('pub.act.withdraw')}</Button>}
                  {e.status !== 'draft' && <Button variant="quiet" onPress={() => setReporting(e)}>{t('pub.act.report')}</Button>}
                </td>
              </tr>))}</tbody>
          </table>
        </ScrollRegion>
      ))}
      {editing && <PublicationDialog entry={editing === 'new' ? null : editing} onOpenChange={(open) => { if (!open) setEditing(null); }} />}
      {withdrawing && <WithdrawDialog entry={withdrawing} onOpenChange={(open) => { if (!open) setWithdrawing(null); }} />}
      {reporting && <ReportDialog entry={reporting} onOpenChange={(open) => { if (!open) setReporting(null); }} />}
    </div>
  );
}

const draftsOf = (rule: PublicationEntry['audienceRule'] | null): DraftCondition[] =>
  (rule?.conditions ?? []).map((c: AudienceCondition) => ({ attribute: c.attribute as DraftCondition['attribute'], field: c.field ?? '', operator: c.operator as DraftCondition['operator'], values: c.values as DraftCondition['values'], subUnits: !!c.subUnits }));

/** A draft: the company, the code, the titles, the audience rule, the PDF and whether acceptance is asked. */
function PublicationDialog({ entry, onOpenChange }: { entry: PublicationEntry | null; onOpenChange: (open: boolean) => void }) {
  const { t, server } = useText();
  const { writable, me, activeCompany } = useShell();
  const toast = useToast();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const types = useTypes();
  const [company, setCompany] = useState<string>(entry?.companyId ?? activeCompany?.id ?? me.companies[0]?.id ?? '');
  const [code, setCode] = useState(entry?.policyCode ?? '');
  const [titleEn, setTitleEn] = useState(entry?.title.en ?? '');
  const [titleUr, setTitleUr] = useState(entry?.title.ur ?? '');
  const [conditions, setConditions] = useState<DraftCondition[]>(draftsOf(entry?.audienceRule ?? null));
  const [requiresAck, setRequiresAck] = useState(entry?.requiresAck ?? true);
  const [file, setFile] = useState<File | null>(null);
  const [problem, setProblem] = useState<ApiProblem | null>(null);
  const names = { records: {}, customFields: [], employeeTypes: types.data?.employeeTypes ?? [] };
  const save = useMutation({
    mutationFn: () => {
      const audienceRule = { conditions: (toInputs([{ key: 'rule', policyId: '', precedence: 1, conditions }])[0]?.rule.conditions ?? []) as AudienceCondition[] };
      const values = { titleEn: titleEn.trim(), titleUr: titleUr.trim(), audienceRule, requiresAck, file };
      return entry ? publicationsApi.update(entry.id, { ...values, rowVersion: entry.rowVersion }) : publicationsApi.create({ ...values, companyId: company, policyCode: code.trim() });
    },
    onSuccess: async () => { toast.success(t('pub.saved')); await queryClient.invalidateQueries({ queryKey: PUBLICATIONS_KEY }); onOpenChange(false); },
    onError: (e) => setProblem(e instanceof ApiProblem ? e : null),
  });
  const field = (name: string) => { const e = problem?.fieldErrors[name]?.[0]; return e ? server(e) ?? e : null; };
  const general = problem && !Object.keys(problem.fieldErrors).length ? refusal(problem) : null;
  const options = me.companies.map((c) => ({ id: c.id, label: c.name.en ?? c.code }));
  const ready = (entry !== null || (code.trim() !== '' && file !== null)) && (titleEn.trim() !== '' || titleUr.trim() !== '');
  return (
    <Dialog title={entry ? t('pub.form.titleChange') : t('pub.form.titleNew')} isOpen onOpenChange={onOpenChange}
      actions={(close) => (<>
        <Button variant="quiet" onPress={close}>{t('pub.form.cancel')}</Button>
        <Button variant="primary" isPending={save.isPending} isDisabled={!writable || !ready} onPress={() => { setProblem(null); save.mutate(); }}>{t('pub.form.save')}</Button>
      </>)}>
      {general && <Banner tone="danger" title={general}>{null}</Banner>}
      {!entry && options.length > 1 && <SelectField label={t('pub.form.company')} options={options} value={company} onChange={(id) => { setCompany(id); setConditions([]); }} />}
      {!entry && <TextField label={t('pub.form.code')} isRequired help={t('pub.form.code.help')} value={code} onChange={setCode} error={field('policyCode')} />}
      <TextField label={t('pub.form.titleEn')} value={titleEn} onChange={setTitleEn} error={field('title')} />
      <TextField label={t('pub.form.titleUr')} value={titleUr} onChange={setTitleUr} />
      <div className="erp-field">
        <label className="erp-label" htmlFor="pub-file">{t('pub.form.file')}</label>
        <input id="pub-file" type="file" accept="application/pdf,.pdf" onChange={(e) => setFile(e.target.files?.[0] ?? null)} />
        {entry && <p className="erp-small erp-muted">{t('pub.form.file.keep')}</p>}
        {field('file') && <p className="erp-error" role="alert">{field('file')}</p>}
      </div>
      <CheckboxField label={t('pub.form.requiresAck')} isSelected={requiresAck} onChange={setRequiresAck} />
      <fieldset className="erp-fieldset">
        <legend className="erp-label">{t('pub.form.audience')}</legend>
        <RuleEditor type={{ attributes: ATTRIBUTES } as PolicyType} companyId={company} names={names} conditions={conditions} error={field('audienceRule')} onChange={setConditions} />
      </fieldset>
    </Dialog>
  );
}

function WithdrawDialog({ entry, onOpenChange }: { entry: PublicationEntry; onOpenChange: (open: boolean) => void }) {
  const { t, server } = useText();
  const { writable } = useShell();
  const toast = useToast();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const [reason, setReason] = useState('');
  const [problem, setProblem] = useState<ApiProblem | null>(null);
  const send = useMutation({
    mutationFn: () => publicationsApi.withdraw(entry.id, { reason: reason.trim(), rowVersion: entry.rowVersion }),
    onSuccess: async () => { toast.success(t('pub.withdrawn')); await queryClient.invalidateQueries({ queryKey: PUBLICATIONS_KEY }); onOpenChange(false); },
    onError: (e) => setProblem(e instanceof ApiProblem ? e : null),
  });
  const reasonError = problem?.fieldErrors.reason?.[0];
  const general = problem && !Object.keys(problem.fieldErrors).length ? refusal(problem) : null;
  return (
    <Dialog title={t('pub.withdraw.title')} isOpen onOpenChange={onOpenChange}
      actions={(close) => (<>
        <Button variant="quiet" onPress={close}>{t('pub.form.cancel')}</Button>
        <Button variant="primary" isPending={send.isPending} isDisabled={!writable || reason.trim() === ''} onPress={() => send.mutate()}>{t('pub.withdraw.confirm')}</Button>
      </>)}>
      {general && <Banner tone="danger" title={general}>{null}</Banner>}
      <p>{t('pub.withdraw.help')}</p>
      <TextAreaField label={t('pub.withdraw.reason')} isRequired value={reason} onChange={setReason} maxLength={1000} error={reasonError ? server(reasonError) ?? reasonError : null} />
    </Dialog>
  );
}

const EXPORT_COLUMNS = ['employeeNo', 'name', 'unit', 'status', 'acknowledgedAt'].map((field) => ({ field, label: field }));

/** The acceptance report: counts and percent, and the people who have not accepted (number, name, unit) before those who have. */
function ReportDialog({ entry, onOpenChange }: { entry: PublicationEntry; onOpenChange: (open: boolean) => void }) {
  const { t } = useText();
  const { can, activeCompany } = useShell();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const refusal = useRefusal();
  const report = useQuery({ queryKey: [...PUBLICATIONS_KEY, 'report', entry.id], queryFn: ({ signal }) => publicationsApi.report(entry.id, signal), refetchOnMount: 'always' });
  const data: PublicationReport | undefined = report.data;
  const rows = (people: PublicationPerson[], label: MessageKey) => (
    <ScrollRegion label={t(label)}>
      <table className="erp-table erp-pos-table">
        <thead><tr><th scope="col">{t('pub.report.col.number')}</th><th scope="col">{t('pub.report.col.name')}</th><th scope="col">{t('pub.report.col.unit')}</th><th scope="col">{t('pub.report.col.when')}</th></tr></thead>
        <tbody>{people.map((p) => (
          <tr key={p.employmentId}>
            <td><bdi>{p.employeeNo}</bdi></td><td><bdi>{p.name ?? ''}</bdi></td><td>{titleOf(p.unit, lang)}</td>
            <td>{p.acknowledgedAt ? <bdi>{formatDate(p.acknowledgedAt, lang, timeZone, numbers)}</bdi> : ''}</td>
          </tr>))}</tbody>
      </table>
    </ScrollRegion>);
  return (
    <Dialog title={`${t('pub.report.title')}: ${titleOf(entry.title, lang, entry.policyCode ?? '')}`} isOpen onOpenChange={onOpenChange}
      actions={(close) => <Button variant="quiet" onPress={close}>{t('pub.report.close')}</Button>}>
      {report.isPending && <Skeleton />}
      {report.isError && <ErrorPanel title={t('pub.loadError')} message={refusal(report.error)} />}
      {data && (
        <div className="erp-stack">
          <p><strong>{t('pub.report.percent', { percent: formatInteger(Math.round(data.percent), numbers) })}</strong> · {t('pub.report.audience')}: <bdi>{formatInteger(data.audience, numbers)}</bdi> · {t('pub.report.accepted')}: <bdi>{formatInteger(data.acknowledged, numbers)}</bdi> · {t('pub.report.pending')}: <bdi>{formatInteger(data.pending, numbers)}</bdi></p>
          {can('itg.exports.run') && (
            <EngineProvider api={exportApi}>
              <ExportButton source="hrm.policy_publication_report" title={t('pub.report.title')} columns={EXPORT_COLUMNS} query={{ publicationId: entry.id }} companyId={activeCompany?.id ?? entry.companyId} />
            </EngineProvider>)}
          <h3>{t('pub.report.notYet')}</h3>
          {data.notYet.length === 0 ? <p>{t('pub.report.none')}</p> : rows(data.notYet, 'pub.report.notYet')}
          {data.done.length > 0 && <><h3>{t('pub.report.done')}</h3>{rows(data.done, 'pub.report.done')}</>}
        </div>)}
    </Dialog>
  );
}
