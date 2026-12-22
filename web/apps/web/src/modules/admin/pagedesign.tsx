// Page design (slice S1.74c, FR-KRN-DOC-06, R-1711): the header, footer, logo and page layout of one language and company, kept as the letterhead
// part of the document templates, so it has their versions and activation. The preview prints the design before it is saved. The server checks
// every body again.
import { useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { Link } from 'react-router';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, ErrorPanel, PageHeader, SelectField, Skeleton, TextAreaField, useToast, type Option } from '@erp/ui';
import { useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { templatesApi, type DocPreview, type TemplateRow, type TemplateVersion } from '../../api/templates';
import { nameOf } from '../../api/workflow';
import { companyName, useShell } from '../../shell/context';
import { useRefused } from './config-parts';
import { ALIGNS, buildLetterhead, FONTS, MARGINS, MAX_LOGO_BYTES, NEW_DESIGN, ORIENTATIONS, PAGE_SIZES, parseLetterhead, SIZES, type PageDesign } from './pagedesign-model';
import { LETTERHEAD_NAME } from './pagedesign-messages';
import { ConfirmDialog } from './tpl-parts';
import './configure.css';

const ALL = 'all';
const SAMPLE = 'sample';

export default function PageDesignScreen() {
  const { t } = useText();
  useDocumentTitle(t('design.title'));
  const { locale } = useLocaleSettings();
  const { can, me } = useShell();
  const [language, setLanguage] = useState('en');
  const [company, setCompany] = useState(ALL);
  const allowed = can('doc.templates.read');
  const list = useQuery({ queryKey: ['doc', 'templates'], queryFn: templatesApi.list, refetchOnMount: 'always', enabled: allowed });
  const companyId = company === ALL ? null : company;
  const template = list.data?.find((x) => x.kind === 'part' && x.code.toLowerCase() === 'letterhead' && x.language === language && x.companyId === companyId) ?? null;
  const versions = useQuery({ queryKey: ['doc', 'versions', template?.id], queryFn: () => templatesApi.versions(template?.id ?? ''), enabled: template !== null, refetchOnMount: 'always' });
  if (!allowed) return <Banner tone="danger">{t('design.denied')}</Banner>;
  const failure = list.error ?? versions.error;
  const problem = failure instanceof ApiProblem ? failure : null;
  const companies: Option[] = [{ id: ALL, label: t('design.company.all') }, ...me.companies.map((c) => ({ id: c.id, label: companyName(c, locale) }))];
  const loading = !failure && (list.isPending || (template !== null && versions.isPending));
  return (
    <div className="erp-page">
      <PageHeader title={t('design.title')} description={t('design.description')} />
      <div className="erp-row erp-wrap">
        <SelectField label={t('design.language')} options={['en', 'ur'].map((l) => ({ id: l, label: t(`design.language.${l}` as MessageKey) }))} value={language} onChange={setLanguage} />
        {me.companies.length > 0 && <SelectField label={t('design.company')} options={companies} value={company} onChange={setCompany} />}
      </div>
      {loading && <Skeleton lines={6} />}
      {failure && <ErrorPanel message={problem?.status === 403 ? t('design.denied') : t('design.loadError')} reference={problem?.reference ?? null} action={<Button variant="primary" onPress={() => { void list.refetch(); }}>{t('common.retry')}</Button>} />}
      {!loading && !failure && (
        <Designer key={`${language}-${company}-${template?.id ?? 'new'}`} template={template} versions={template ? versions.data ?? [] : []} language={language} companyId={companyId} documents={list.data ?? []} />
      )}
    </div>
  );
}

function Designer({ template, versions, language, companyId, documents }: { template: TemplateRow | null; versions: TemplateVersion[]; language: string; companyId: string | null; documents: TemplateRow[] }) {
  const { t } = useText();
  const { locale } = useLocaleSettings();
  const { can, writable } = useShell();
  const toast = useToast();
  const queryClient = useQueryClient();
  const refused = useRefused();
  const draft = versions.find((v) => v.status === 'draft');
  const active = versions.find((v) => v.id === template?.activeVersionId);
  const source = draft ?? active;
  const parsed = source ? parseLetterhead(source.body) : null;
  const [design, setDesign] = useState<PageDesign>(parsed ?? NEW_DESIGN);
  const [busy, setBusy] = useState<string | null>(null);
  const [failure, setFailure] = useState<string | null>(null);
  const [document_, setDocument] = useState(SAMPLE);
  const [preview, setPreview] = useState<{ result: DocPreview; url: string | null } | null>(null);
  const [activating, setActivating] = useState(false);
  const set = <K extends keyof PageDesign>(key: K, value: PageDesign[K]) => setDesign((d) => ({ ...d, [key]: value }));
  const body = buildLetterhead(design);
  const dirty = !source || body !== source.body;
  const editable = writable && (template ? can('doc.template_versions.update') && can('doc.template_versions.create') : can('doc.templates.create'));
  const candidates = documents.filter((x) => x.kind !== 'part' && x.isActive && x.activeVersionId && x.language === language && (x.companyId === null || x.companyId === companyId));
  const reload = () => queryClient.invalidateQueries({ queryKey: ['doc'] });
  const act = async (name: string, run: () => Promise<void>) => {
    setBusy(name);
    setFailure(null);
    try { await run(); } catch (error) { setFailure(refused(error).summary); } finally { setBusy(null); }
  };
  const save = () => act('save', async () => {
    if (!template) await templatesApi.create({ code: 'letterhead', name: LETTERHEAD_NAME, kind: 'part', entityType: '-', companyId, language, outputFormat: 'pdf', body });
    else if (draft) await templatesApi.saveDraft(draft.id, { body, outputFormat: 'pdf', rowVersion: draft.rowVersion });
    else await templatesApi.newDraft(template.id, { body, outputFormat: 'pdf' });
    await reload();
    toast.success(t('design.saved'));
  });
  const showPreview = () => act('preview', async () => {
    const target = candidates.find((x) => x.id === document_) ?? null;
    const text = target ? (await templatesApi.versions(target.id)).find((v) => v.id === target.activeVersionId)?.body : null;
    const result = await templatesApi.preview({ body: text ?? `<p>${t('design.preview.sampleText')}</p>`, outputFormat: 'pdf', language, entityType: target?.entityType ?? '-', companyId, letterheadBody: body });
    const url = result.pdf ? URL.createObjectURL(new Blob([Uint8Array.from(atob(result.pdf), (c) => c.charCodeAt(0))], { type: 'application/pdf' })) : null;
    setPreview((old) => { if (old?.url) URL.revokeObjectURL(old.url); return { result, url }; });
  });
  const pickLogo = (file: File | undefined) => {
    if (!file) return;
    if (!['image/png', 'image/jpeg'].includes(file.type) || file.size > MAX_LOGO_BYTES) { setFailure(t('design.logo.invalid')); return; }
    const reader = new FileReader();
    reader.onload = () => { setFailure(null); set('logo', String(reader.result)); };
    reader.readAsDataURL(file);
  };
  const options = <T extends string | number>(values: readonly T[], label: (v: T) => string): Option[] => values.map((v) => ({ id: String(v), label: label(v) }));
  return (
    <section className="erp-stack" aria-label={t('design.title')}>
      <p>{!source ? t('design.status.none') : draft ? t('design.status.draft', { n: draft.version }) : t('design.status.active', { n: source.version })}</p>
      {template && source && !parsed && (
        <Banner tone="warning">
          {t('design.byHand')} <Link className="erp-link" to={`/settings/document-templates?template=${template.id}`}>{t('design.byHand.open')}</Link>
        </Banner>
      )}
      {failure && <Banner tone="danger">{failure}</Banner>}
      <div dir={language === 'ur' ? 'rtl' : 'ltr'} className="erp-stack">
        <TextAreaField label={t('design.header')} value={design.header} onChange={(v) => set('header', v)} isReadOnly={!editable} />
        <TextAreaField label={t('design.footer')} value={design.footer} onChange={(v) => set('footer', v)} isReadOnly={!editable} />
      </div>
      <div className="erp-row erp-wrap">
        <SelectField label={t('design.align')} options={options(ALIGNS, (v) => t(`design.align.${v}` as MessageKey))} value={design.align} onChange={(v) => set('align', v as PageDesign['align'])} isDisabled={!editable} />
        <SelectField label={t('design.pageSize')} options={options(PAGE_SIZES, (v) => t(`design.pageSize.${v}` as MessageKey))} value={design.pageSize} onChange={(v) => set('pageSize', v as PageDesign['pageSize'])} isDisabled={!editable} />
        <SelectField label={t('design.orientation')} options={options(ORIENTATIONS, (v) => t(`design.orientation.${v}` as MessageKey))} value={design.orientation} onChange={(v) => set('orientation', v as PageDesign['orientation'])} isDisabled={!editable} />
        <SelectField label={t('design.margin')} options={options(MARGINS, (n) => t('design.margin.value', { n }))} value={String(design.margin)} onChange={(v) => set('margin', Number(v))} isDisabled={!editable} />
        <SelectField label={t('design.fontSize')} options={options(SIZES, (n) => t('design.fontSize.value', { n }))} value={String(design.fontSize)} onChange={(v) => set('fontSize', Number(v))} isDisabled={!editable} />
        <SelectField label={t('design.font')} options={options(FONTS, (v) => t(`design.font.${v}` as MessageKey))} value={design.font} onChange={(v) => set('font', v as PageDesign['font'])} isDisabled={!editable} />
      </div>
      {editable && (
        <label className="erp-stack">
          <span>{t('design.logo')}</span>
          <input type="file" accept="image/png,image/jpeg" onChange={(e) => pickLogo(e.target.files?.[0])} />
        </label>
      )}
      {design.logo && (
        <p className="erp-row erp-wrap">
          <span>{t('design.logo.present')}</span>
          {editable && <Button variant="quiet" onPress={() => set('logo', null)}>{t('design.logo.remove')}</Button>}
        </p>
      )}
      <SelectField label={t('design.preview.document')} options={[{ id: SAMPLE, label: t('design.preview.sample') }, ...candidates.map((x) => ({ id: x.id, label: nameOf(x.nameI18n, locale) }))]} value={document_} onChange={setDocument} />
      <div className="erp-route-actions">
        {editable && <Button variant="primary" isPending={busy === 'save'} isDisabled={!dirty || busy !== null} onPress={() => { void save(); }}>{t('design.save')}</Button>}
        <Button variant="secondary" isPending={busy === 'preview'} isDisabled={busy !== null} onPress={() => { void showPreview(); }}>{t('design.preview')}</Button>
        {editable && draft && <Button variant="secondary" isDisabled={dirty || busy !== null} onPress={() => setActivating(true)}>{t('design.activate')}</Button>}
      </div>
      {preview && (
        <section className="erp-stack" aria-label={t('design.preview.title')}>
          <h2 className="erp-h3">{t('design.preview.title')}</h2>
          {preview.url ? <a href={preview.url} target="_blank" rel="noopener noreferrer" className="erp-link">{t('design.preview.pdf')}</a> : <p className="erp-muted">{t('design.preview.nopdf')}</p>}
          <p className="erp-small erp-muted">{t('design.preview.note')}</p>
        </section>
      )}
      {draft && activating && (
        <ConfirmDialog title={t('design.activate.title', { n: draft.version })} effect={t('design.activate.effect')} confirmLabel={t('design.activate')} onClose={() => setActivating(false)}
          onConfirm={async () => { await templatesApi.activate(draft.id, draft.rowVersion); await reload(); toast.success(t('design.activated', { n: draft.version })); }} />
      )}
    </section>
  );
}
