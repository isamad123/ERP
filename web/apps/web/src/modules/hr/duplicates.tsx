// The duplicate review queue (slice S1.21b Build item 10; FR-HRM-EMP-18): every possible match the hire form, the import or a person edit found, as pairs side by side. "Not a duplicate" closes the case (a note is optional);
// "Merge" keeps one record and retires the other, held for a second person's approval while the customer's setting asks for it (FR-XM-32). A person outside the reviewer's records is not named and the pair cannot be decided.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, Dialog, EmptyState, ErrorPanel, PageHeader, RadioGroupField, SelectField, Skeleton, StatusChip, TextAreaField, useToast } from '@erp/ui';
import { useDocumentTitle } from '@erp/engine';
import { formatDate, formatDateTime, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { employeesApi, type DuplicateCase, type DuplicatePerson } from '../../api/employees';
import { useShell } from '../../shell/context';
import { useRefusal } from './employees-common';
import './employee-changes-messages';
import './employees.css';

const STATUSES = ['open', 'distinct', 'merged'] as const;
const KEY = ['hrm', 'duplicates'] as const;

export default function DuplicatesScreen() {
  const { t } = useText();
  const { can } = useShell();
  const refusal = useRefusal();
  const [status, setStatus] = useState<(typeof STATUSES)[number]>('open');
  useDocumentTitle(t('dup.title'));
  const list = useQuery({ queryKey: [...KEY, status], queryFn: ({ signal }) => employeesApi.duplicates(status, signal), refetchOnMount: 'always' });
  if (!can('hrm.person_duplicate_cases.read')) return <div className="erp-page"><PageHeader title={t('dup.title')} /><EmptyState title={t('dup.denied')} /></div>;
  const forbidden = list.error instanceof ApiProblem && list.error.status === 403;
  return (
    <div className="erp-page">
      <PageHeader title={t('dup.title')} description={t('dup.description')} />
      <SelectField label={t('emp.filter.status')} options={STATUSES.map((s) => ({ id: s, label: t(`dup.status.${s}` as MessageKey) }))} value={status} onChange={(v) => setStatus(v as typeof status)} />
      {list.isPending && <Skeleton lines={4} />}
      {list.isError && (forbidden ? <EmptyState title={t('dup.denied')} /> : <ErrorPanel title={t('emp.error.load')} message={refusal(list.error)} action={<Button variant="primary" onPress={() => { void list.refetch(); }}>{t('common.retry')}</Button>} />)}
      {list.isSuccess && (list.data.items.length === 0 ? <EmptyState title={t(`dup.empty.${status}` as MessageKey)} /> : (
        <ul className="erp-stack" aria-label={t('dup.title')}>{list.data.items.map((c) => <li key={c.id}><Case item={c} /></li>)}</ul>
      ))}
    </div>
  );
}

function PersonCard({ who, heading }: { who: DuplicatePerson | null; heading: string }) {
  const { t } = useText();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const detail = useQuery({ queryKey: ['hrm', 'person', who?.id], enabled: who !== null, retry: false, queryFn: () => employeesApi.person(who?.id ?? '') });
  if (!who) return <section className="erp-stack" aria-label={heading}><h3 className="erp-emp-h3">{heading}</h3><Banner tone="info" title={t('dup.outside')}>{t('dup.outside.body')}</Banner></section>;
  const p = detail.data;
  const rows: [string, React.ReactNode][] = [
    [t('dup.field.personNo'), <bdi key="n">{who.personNo}</bdi>],
    [t('dup.field.name'), <bdi key="m">{who.name}</bdi>],
    ...(p?.nameLocal ? [[t('emp.field.nameLocal'), <bdi key="l" lang="ur">{p.nameLocal}</bdi>] as [string, React.ReactNode]] : []),
    ...(p?.dateOfBirth ? [[t('emp.field.dateOfBirth'), <bdi key="d">{formatDate(`${p.dateOfBirth}T12:00:00Z`, lang, timeZone, numbers)}</bdi>] as [string, React.ReactNode]] : []),
    ...(p?.gender ? [[t('emp.field.gender'), String(p.gender)] as [string, React.ReactNode]] : []),
  ];
  return (
    <section className="erp-stack" aria-label={heading}>
      <h3 className="erp-emp-h3">{heading}</h3>
      <dl className="erp-emp-review">{rows.map(([k, v]) => (<div key={k}><dt>{k}</dt><dd>{v}</dd></div>))}</dl>
    </section>
  );
}

function Case({ item }: { item: DuplicateCase }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const [dialog, setDialog] = useState<null | 'distinct' | 'merge'>(null);
  const both = item.person !== null && item.other !== null;
  const open = item.status === 'open' && both && writable;
  return (
    <article className="erp-stack erp-emp-case" aria-label={`${item.person?.name ?? ''} / ${item.other?.name ?? ''}`}>
      <div className="erp-row erp-wrap">
        <StatusChip status={item.status === 'open' ? 'pending' : item.status === 'merged' ? 'active' : 'inactive'} label={t(`dup.status.${item.status}` as MessageKey)} />
        <span>{t(`dup.match.${item.matchKind}` as MessageKey)}</span>
        <span className="erp-muted">{t(`dup.source.${item.source}` as MessageKey)}</span>
        <bdi className="erp-muted">{formatDateTime(item.createdAt, lang, timeZone, numbers)}</bdi>
      </div>
      <div className="erp-emp-pair"><PersonCard who={item.person} heading={t('dup.person.new')} /><PersonCard who={item.other} heading={t('dup.person.existing')} /></div>
      {item.decisionNote && <p className="erp-muted">{item.decisionNote}</p>}
      {open && (
        <div className="erp-row">
          {can('hrm.person_duplicate_cases.update') && <Button variant="secondary" onPress={() => setDialog('distinct')}>{t('dup.distinct')}</Button>}
          {can('hrm.persons.merge') && <Button variant="secondary" onPress={() => setDialog('merge')}>{t('dup.merge')}</Button>}
        </div>
      )}
      {dialog === 'distinct' && <DistinctDialog item={item} onClose={() => setDialog(null)} />}
      {dialog === 'merge' && <MergeDialog item={item} onClose={() => setDialog(null)} />}
    </article>
  );
}

function DistinctDialog({ item, onClose }: { item: DuplicateCase; onClose: () => void }) {
  const { t } = useText();
  const toast = useToast();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const [note, setNote] = useState('');
  const [error, setError] = useState<string | null>(null);
  const save = useMutation({
    mutationFn: () => employeesApi.markDistinct(item.id, item.rowVersion, note.trim()),
    onSuccess: async () => { toast.success(t('dup.distinct.done')); await queryClient.invalidateQueries({ queryKey: KEY }); onClose(); },
    onError: (e) => setError(refusal(e)),
  });
  return (
    <Dialog title={t('dup.distinct.title')} isOpen onOpenChange={(o) => { if (!o) onClose(); }}
      actions={(close) => (<><Button variant="quiet" onPress={close}>{t('emp.dialog.cancel')}</Button><Button variant="primary" isPending={save.isPending} onPress={() => save.mutate()}>{t('dup.distinct')}</Button></>)}>
      <div className="erp-stack">
        <p>{t('dup.distinct.body')}</p>
        {error && <Banner tone="danger" title={error}>{null}</Banner>}
        <TextAreaField label={t('dup.note')} value={note} onChange={setNote} />
      </div>
    </Dialog>
  );
}

function MergeDialog({ item, onClose }: { item: DuplicateCase; onClose: () => void }) {
  const { t } = useText();
  const toast = useToast();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const [keep, setKeep] = useState(item.other?.id ?? '');
  const [reason, setReason] = useState('');
  const [error, setError] = useState<string | null>(null);
  const [missing, setMissing] = useState(false);
  const retire = keep === item.person?.id ? item.other?.id : item.person?.id;
  const save = useMutation({
    mutationFn: () => employeesApi.merge(retire ?? '', keep, reason.trim()),
    onSuccess: async (r) => { toast.success(t(r.status === 'pending' ? 'dup.merge.sent' : 'dup.merge.done')); await queryClient.invalidateQueries({ queryKey: KEY }); onClose(); },
    onError: (e) => setError(refusal(e)),
  });
  const submit = () => { if (reason.trim() === '') { setMissing(true); return; } setMissing(false); setError(null); save.mutate(); };
  return (
    <Dialog title={t('dup.merge.title')} isOpen onOpenChange={(o) => { if (!o) onClose(); }}
      actions={(close) => (<><Button variant="quiet" onPress={close}>{t('emp.dialog.cancel')}</Button><Button variant="primary" isPending={save.isPending} onPress={submit}>{t('dup.merge')}</Button></>)}>
      <div className="erp-stack">
        <p>{t('dup.merge.body')}</p>
        {error && <Banner tone="danger" title={error}>{null}</Banner>}
        <RadioGroupField label={t('dup.merge.keep')} value={keep} onChange={setKeep}
          options={[item.other, item.person].filter((x): x is DuplicatePerson => x !== null).map((x) => ({ id: x.id, label: `${x.name} (${x.personNo})` }))} />
        <TextAreaField label={t('dup.merge.reason')} value={reason} onChange={setReason} error={missing ? t('emp.error.required') : null} />
      </div>
    </Dialog>
  );
}
