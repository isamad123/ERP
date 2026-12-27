// The versions of a file and bringing an earlier one back (slice S1.99; FR-KRN-DOC-01, R-3048): shared by the papers of an employee and the proof files of requests. The server answers only the versions this person may see and asks
// the record again for each step; `mayReplace` says whether the record still takes a new file.
import { useState } from 'react';
import { useQuery, useQueryClient, type QueryKey } from '@tanstack/react-query';
import { Banner, Button, Dialog, Skeleton, StatusChip, useToast } from '@erp/ui';
import { formatDateTime, useLocaleSettings, useText } from '@erp/i18n';
import { ApiProblem, CANCELLED, lost, unclear } from '../../api/client';
import { fileVersionsApi, type FileVersion } from '../../api/proof-files';
import '../admin/configure.css';
import './proof-files-messages';

export default function FileVersions({ fileId, title, mayReplace, handedIn, note, touched, onClose }: {
  fileId: string; title: string; mayReplace: boolean;
  /** The version the record counts on, where that is not simply the newest one (a paper that was handed in). */
  handedIn?: string | null;
  /** What has to be done after a version was brought back. */
  note?: string; touched: QueryKey; onClose: () => void;
}) {
  const { t, server } = useText();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const toast = useToast();
  const client = useQueryClient();
  const [asking, setAsking] = useState<FileVersion | null>(null);
  const [busy, setBusy] = useState<string | null>(null);
  const [problem, setProblem] = useState<string | null>(null);
  const key = ['doc', 'versions', fileId];
  const list = useQuery({ queryKey: key, queryFn: ({ signal }) => fileVersionsApi.of(fileId, signal), gcTime: 0, retry: false, refetchOnMount: 'always' });
  const words = (e: unknown) => (e instanceof ApiProblem ? (e.status === 0 ? t('error.network') : server(e.key)) : null) ?? t('pfv.error');
  const rows = list.data ?? [];
  const newest = rows[0]?.id;
  const download = async (v: FileVersion) => {
    setBusy(v.id);
    setProblem(null);
    try { await fileVersionsApi.save(v); } catch (e) { setProblem(words(e)); } finally { setBusy(null); }
  };
  const bringBack = async (v: FileVersion) => {
    setBusy(v.id);
    setProblem(null);
    try {
      await fileVersionsApi.bringBack(v.id);
      toast.success(t('pfv.done', { version: v.versionNo }));
    } catch (e) {
      setProblem(e instanceof ApiProblem && e.key === CANCELLED ? t(CANCELLED) : unclear(e) ? t('pfv.unsure') : words(e));
    } finally {
      setBusy(null);
      setAsking(null);
      await Promise.all([client.invalidateQueries({ queryKey: key }), client.invalidateQueries({ queryKey: touched })]);
    }
  };
  const again = <Button onPress={() => { void list.refetch(); }}>{t('common.retry')}</Button>;
  return (
    <Dialog title={t('pfv.title', { name: title })} isOpen onOpenChange={(open) => { if (!open && busy === null) onClose(); }} actions={() => <Button variant="secondary" isDisabled={busy !== null} onPress={onClose}>{t('common.close')}</Button>}>
      <div className="erp-stack">
        {problem && <Banner tone="danger">{problem}</Banner>}
        {list.isPending && <Skeleton lines={3} />}
        {list.isError && <Banner tone={lost(list) ? 'danger' : 'warning'} action={again}>{words(list.error)}</Banner>}
        {rows.length === 1 && <p>{t('pfv.only')}</p>}
        {rows.length > 0 && (
          <ol className="erp-config-list" aria-label={t('pfv.title', { name: title })}>
            {rows.map((v) => {
              const of = { version: v.versionNo, name: v.fileName };
              return (
                <li key={v.id} className="erp-card erp-config-card">
                  <div className="erp-row erp-wrap"><strong>{t('pfv.version', { version: v.versionNo })}</strong>{v.id === newest && <StatusChip status="active" label={t('pfv.newest')} />}{handedIn === v.id && <StatusChip status="info" label={t('pfv.handedIn')} />}</div>
                  <span><bdi>{v.fileName}</bdi> <span className="erp-muted">· {formatDateTime(v.uploadedAt, locale === 'ur' ? 'ur' : 'en', timeZone, numbers)}</span></span>
                  {v.status !== 'clean' && <span>{t(v.status === 'uploading' ? 'pfv.scanning' : 'pfv.unsafe')}</span>}
                  {v.status === 'clean' && (
                    <div className="erp-row erp-wrap">
                      <Button variant="quiet" isDisabled={busy !== null} aria-label={t('pfv.download.of', of)} onPress={() => { void download(v); }}>{t('pfv.download')}</Button>
                      {mayReplace && v.id !== newest && asking?.id !== v.id && <Button variant="quiet" isDisabled={busy !== null} aria-label={t('pfv.back.of', of)} onPress={() => setAsking(v)}>{t('pfv.back')}</Button>}
                    </div>)}
                  {asking?.id === v.id && (
                    <div className="erp-stack" role="group" aria-label={t('pfv.back.of', of)}>
                      <p>{t('pfv.back.effect', { version: v.versionNo })}{note ? ` ${note}` : ''}</p>
                      <div className="erp-row erp-wrap"><Button variant="primary" isPending={busy === v.id} onPress={() => { void bringBack(v); }}>{t('pfv.back.confirm')}</Button><Button isDisabled={busy !== null} onPress={() => setAsking(null)}>{t('common.cancel')}</Button></div>
                    </div>)}
                </li>);
            })}
          </ol>)}
      </div>
    </Dialog>
  );
}
