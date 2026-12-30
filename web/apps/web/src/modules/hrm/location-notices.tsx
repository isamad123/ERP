// The location notice editor (slice S1.64c Build item 19, on the S1.64b notices; FR-HRM-ATT-43, PRV-06): the versions of a company's notice with their state, when each
// was published and how many people acknowledged it; a new version drafted in English (required) and Urdu; publishing it after a confirmation that everyone with
// location capture is asked to read and acknowledge it again before their next punch with a position. The server decides and refuses in its own words.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, Dialog, EmptyState, ErrorPanel, PageHeader, SelectField, Skeleton, StatusChip, TextAreaField, TextField, useToast, type Status } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { locationApi, type NoticeVersion } from '../../api/location';
import { useShell } from '../../shell/context';
import { useCompanyChoice } from './live-parts';
import { LOCATION_KEY, useLocationFormat, useLocationRefusal } from './location-parts';

const STATUS_CHIP: Record<NoticeVersion['status'], Status> = { draft: 'draft', published: 'active', superseded: 'inactive' };

export default function LocationNoticesScreen() {
  const { t } = useText();
  const { can, writable } = useShell();
  const f = useLocationFormat();
  const refusal = useLocationRefusal();
  useDocumentTitle(t('loc.notices.title'));
  const allowed = can('hrm.location_notices.read');
  const manager = can('hrm.location_notices.manage');
  const { company, setCompany, options } = useCompanyChoice();
  const [drafting, setDrafting] = useState(false);
  const [publishing, setPublishing] = useState<NoticeVersion | null>(null);
  const notices = useQuery({ queryKey: [...LOCATION_KEY, 'notices', company], queryFn: ({ signal }) => locationApi.notices(company, signal), enabled: allowed && !!company });
  if (!allowed) return <div className="erp-page"><PageHeader title={t('loc.notices.title')} /><EmptyState title={t('loc.notices.denied')} /></div>;
  const versions = notices.data?.versions ?? [];
  const hasDraft = versions.some((v) => v.status === 'draft');
  return (
    <div className="erp-page">
      <PageHeader title={t('loc.notices.title')} description={t('loc.notices.description')}
        actions={manager && !hasDraft ? <Button variant="primary" isDisabled={!writable || !company} onPress={() => setDrafting(true)}>{t('loc.notices.new')}</Button> : undefined} />
      <div className="erp-stack">
        {options.length > 1 && <SelectField label={t('loc.company')} options={options} value={company} onChange={setCompany} />}
        {notices.isLoading && <Skeleton lines={4} />}
        {notices.isError && <ErrorPanel title={t('loc.notices.loadError')} message={refusal(notices.error)} />}
        {notices.data?.outdated && (
          <Banner tone="warning" title={t('loc.notices.old', { at: f.instant(notices.data.outdated.since) })}>
            <ul>
              {notices.data.outdated.purposeChanged && <li>{t('loc.notices.old.purpose')}</li>}
              {notices.data.outdated.retentionChanged && <li>{t('loc.notices.old.retention')}</li>}
            </ul>
            <p>{t(hasDraft ? 'loc.notices.old.draft' : 'loc.notices.old.body')}</p>
          </Banner>
        )}
        {notices.data && (versions.length === 0 ? <EmptyState title={t('loc.notices.empty')}>{t('loc.notices.empty.body')}</EmptyState> : versions.map((v) => (
          <section key={v.versionNo} className="erp-card erp-stack" aria-labelledby={`loc-notice-${v.versionNo}`}>
            <div className="erp-row erp-wrap">
              <h2 id={`loc-notice-${v.versionNo}`}>{t('loc.notices.version', { version: v.versionNo })}</h2>
              <StatusChip status={STATUS_CHIP[v.status] ?? 'draft'} label={t(`loc.notices.status.${v.status}` as MessageKey)} />
              {v.publishedAt && <span className="erp-muted">{t('loc.notices.publishedAt', { at: f.instant(v.publishedAt) })}</span>}
              {v.status !== 'draft' && <span className="erp-muted">{t('loc.notices.acknowledgements', { count: v.acknowledgements })}</span>}
            </div>
            {v.texts.map((text) => (
              <article key={text.language} className="erp-stack" lang={text.language} dir={text.language === 'ur' ? 'rtl' : 'ltr'}>
                <h3><span data-customer-data>{text.title}</span> <span className="erp-small erp-muted">({t(text.language === 'ur' ? 'loc.language.ur' : text.language === 'en' ? 'loc.language.en' : 'loc.language.other')})</span></h3>
                <p className="erp-loc-use" data-customer-data>{text.body}</p>
              </article>
            ))}
            {manager && v.status === 'draft' && <div><Button variant="primary" isDisabled={!writable} onPress={() => setPublishing(v)}>{t('loc.notices.publish')}</Button></div>}
          </section>
        )))}
      </div>
      {drafting && <DraftDialog company={company} onClose={() => setDrafting(false)} />}
      {publishing && <PublishDialog company={company} version={publishing} onClose={() => setPublishing(null)} />}
    </div>
  );
}

function DraftDialog({ company, onClose }: { company: string; onClose: () => void }) {
  const { t } = useText();
  const toast = useToast();
  const refusal = useLocationRefusal();
  const client = useQueryClient();
  const [enTitle, setEnTitle] = useState('');
  const [enBody, setEnBody] = useState('');
  const [urTitle, setUrTitle] = useState('');
  const [urBody, setUrBody] = useState('');
  const urdu = urTitle.trim() !== '' || urBody.trim() !== '';
  const save = useMutation({
    mutationFn: () => locationApi.draftNotice(company, [
      { language: 'en', title: enTitle.trim(), body: enBody.trim() },
      ...(urdu ? [{ language: 'ur', title: urTitle.trim(), body: urBody.trim() }] : []),
    ]),
    onSuccess: async () => { toast.success(t('loc.notices.drafted')); await client.invalidateQueries({ queryKey: [...LOCATION_KEY, 'notices'] }); onClose(); },
  });
  const ready = enTitle.trim() !== '' && enBody.trim() !== '' && (!urdu || (urTitle.trim() !== '' && urBody.trim() !== ''));
  return (
    <Dialog title={t('loc.notices.new')} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => (<>
        <Button variant="quiet" onPress={close}>{t('loc.cancel')}</Button>
        <Button variant="primary" isPending={save.isPending} isDisabled={!ready} onPress={() => save.mutate()}>{t('loc.notices.saveDraft')}</Button>
      </>)}>
      {save.isError && <Banner tone="danger" title={refusal(save.error)}>{null}</Banner>}
      <p className="erp-small erp-muted">{t('loc.notices.draft.help')}</p>
      <TextField label={t('loc.notices.enTitle')} isRequired value={enTitle} onChange={setEnTitle} maxLength={200} />
      <TextAreaField label={t('loc.notices.enBody')} isRequired value={enBody} onChange={setEnBody} maxLength={20000} />
      <TextField label={t('loc.notices.urTitle')} value={urTitle} onChange={setUrTitle} maxLength={200} />
      <TextAreaField label={t('loc.notices.urBody')} value={urBody} onChange={setUrBody} maxLength={20000} />
    </Dialog>
  );
}

function PublishDialog({ company, version, onClose }: { company: string; version: NoticeVersion; onClose: () => void }) {
  const { t } = useText();
  const toast = useToast();
  const refusal = useLocationRefusal();
  const client = useQueryClient();
  const publish = useMutation({
    mutationFn: () => locationApi.publishNotice(company, version.versionNo),
    onSuccess: async () => { toast.success(t('loc.notices.published')); await client.invalidateQueries({ queryKey: [...LOCATION_KEY, 'notices'] }); onClose(); },
  });
  return (
    <Dialog title={t('loc.notices.publish.title', { version: version.versionNo })} role="alertdialog" isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => (<>
        <Button variant="quiet" onPress={close}>{t('loc.cancel')}</Button>
        <Button variant="primary" isPending={publish.isPending} onPress={() => publish.mutate()}>{t('loc.notices.publish')}</Button>
      </>)}>
      {publish.isError && <Banner tone="danger" title={refusal(publish.error)}>{null}</Banner>}
      <p>{t('loc.notices.publish.body')}</p>
    </Dialog>
  );
}
