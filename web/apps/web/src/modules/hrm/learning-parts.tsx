// Pieces shared by the learning screens (slice S1.50a; FR-HRM-LND-01 to LND-03, GHR-09): status chips with words, seats, money from an exact decimal, the server's words for a refusal (the
// keys that have words of their own come from this screen's catalogue), and certificate files that belong to the person's employment (owner type `hrm.learning_uploads`, owner id the employment).
import { useRef, useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Download, Paperclip } from 'lucide-react';
import { Button, StatusChip, useToast } from '@erp/ui';
import { formatDate, formatDateTime, formatDecimal, formatMoney, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { PROOF_ACCEPT, PROOF_OWNER, proofFilesApi, type ProofFile } from '../../api/attendance-requests';
import type { EnrolmentStatus, LearningSession, SessionStatus } from '../../api/learning';
import { CHIP, knownError, seatsOf, trimZeros } from './learning-model';
import './learning.css';
import './learning-messages';

export const LEARNING = '/learning';

export function EnrolmentChip({ status }: { status: EnrolmentStatus }) {
  const { t } = useText();
  return <StatusChip status={CHIP[status] ?? 'info'} label={t(`lrn.enrol.${status}` as MessageKey)} />;
}

const SESSION_CHIP: Record<SessionStatus, 'draft' | 'active' | 'approved' | 'inactive'> = { planned: 'draft', open: 'active', completed: 'approved', cancelled: 'inactive' };
export function SessionChip({ status }: { status: SessionStatus }) {
  const { t } = useText();
  return <StatusChip status={SESSION_CHIP[status]} label={t(`lrn.session.${status}` as MessageKey)} />;
}

/** Seats left as words: a number, "no limit" or "full, waitlist"; colour is never the only sign. */
export function Seats({ session }: { session: Pick<LearningSession, 'seatsLeft' | 'waitlisted'> }) {
  const { t } = useText();
  const seats = seatsOf(session);
  if (seats.kind === 'unlimited') return <span>{t('lrn.seats.unlimited')}</span>;
  if (seats.kind === 'left') return <span>{t('lrn.seats.left', { count: seats.count })}</span>;
  return <span>{t('lrn.seats.full')}{session.waitlisted > 0 ? ` (${t('lrn.seats.waiting', { count: session.waitlisted })})` : ''}</span>;
}

/** An amount from an exact decimal string; empty means free of charge. */
export function Cost({ value, currency }: { value: string | null | undefined; currency: string | null | undefined }) {
  const { t } = useText();
  const { locale, numbers } = useLocaleSettings();
  if (value === null || value === undefined || !/[1-9]/.test(value)) return <span className="erp-muted">{t('lrn.cost.free')}</span>;
  return <bdi>{formatMoney(value, currency ?? 'PKR', locale === 'ur' ? 'ur' : 'en', numbers)}</bdi>;
}

/** The server's words for an answer that refused: the catalogue's own words for the learning keys, else the server's text, else a general line. */
export function useLearningRefusal(): (error: unknown) => string {
  const { t, server } = useText();
  const say = (key: string | undefined): string | null => {
    if (!key) return null;
    const known = knownError(key);
    return known ? t(`lrn.err.${known}` as MessageKey) : server(key);
  };
  return (error) => {
    if (error instanceof ApiProblem) {
      if (error.status === 0) return t('lrn.error.network');
      const first = Object.values(error.fieldErrors)[0]?.[0];
      return say(error.key) ?? say(first) ?? say(error.errors[0]) ?? t('lrn.error.generic');
    }
    return t('lrn.error.generic');
  };
}

export const isForbidden = (error: unknown): boolean => error instanceof ApiProblem && error.status === 403;
export const isMissing = (error: unknown): boolean => error instanceof ApiProblem && error.status === 404;

// ------------------------------------------------------------------------------------------------------------------ certificate files

export const filesKey = (employmentId: string) => ['hrm', 'learning', 'files', employmentId];

export function useLearningFiles(employmentId: string | null) {
  return useQuery({ queryKey: filesKey(employmentId ?? ''), queryFn: ({ signal }) => proofFilesApi.list(PROOF_OWNER.learning, employmentId as string, signal), enabled: !!employmentId, staleTime: 30_000 });
}

export function useFileDownload() {
  const { t } = useText();
  const toast = useToast();
  return async (file: Pick<ProofFile, 'id' | 'fileName'>) => {
    try {
      const url = URL.createObjectURL(await proofFilesApi.content(file.id));
      const link = document.createElement('a');
      link.href = url;
      link.download = file.fileName;
      document.body.append(link);
      link.click();
      link.remove();
      URL.revokeObjectURL(url);
    } catch {
      toast.error(t('lrn.cert.downloadError'));
    }
  };
}

/** A certificate as a button that downloads it through the signed-in client (no token in an address). */
export function CertificateLink({ employmentId, fileId }: { employmentId: string; fileId: string | null }) {
  const { t } = useText();
  const files = useLearningFiles(fileId ? employmentId : null);
  const download = useFileDownload();
  if (!fileId) return <span className="erp-muted">{t('lrn.cert.none')}</span>;
  const file = files.data?.find((f) => f.id === fileId);
  if (!file) return <span className="erp-muted">{files.isPending ? t('lrn.loading') : t('lrn.cert.attached')}</span>;
  return <Button variant="quiet" icon={<Download size={16} aria-hidden="true" />} onPress={() => { void download(file); }}><bdi>{file.fileName}</bdi></Button>;
}

/** Chooses and uploads one certificate for a person's employment; the id of the stored file is handed back. */
export function CertificateUpload({ employmentId, fileId, onChange, label }: { employmentId: string; fileId: string; onChange: (fileId: string) => void; label?: string }) {
  const { t } = useText();
  const input = useRef<HTMLInputElement>(null);
  const queryClient = useQueryClient();
  const [name, setName] = useState('');
  const [failed, setFailed] = useState(false);
  const files = useLearningFiles(fileId ? employmentId : null);
  const known = files.data?.find((f) => f.id === fileId)?.fileName ?? name;
  const upload = useMutation({
    mutationFn: (file: File) => proofFilesApi.upload(PROOF_OWNER.learning, employmentId, file),
    onSuccess: async (stored, file) => { setFailed(false); setName(file.name); onChange(stored.id); await queryClient.invalidateQueries({ queryKey: filesKey(employmentId) }); },
    onError: () => setFailed(true),
  });
  return (
    <div className="erp-stack erp-lrn-upload">
      <input ref={input} type="file" accept={PROOF_ACCEPT} hidden aria-hidden="true" tabIndex={-1} data-testid="certificate-input"
        onChange={(e) => { const chosen = e.target.files?.[0]; e.target.value = ''; if (chosen) upload.mutate(chosen); }} />
      <div className="erp-row erp-wrap">
        <Button variant="secondary" icon={<Paperclip size={16} aria-hidden="true" />} isPending={upload.isPending} onPress={() => input.current?.click()}>{label ?? t('lrn.cert.add')}</Button>
        {fileId && <span><bdi>{known || t('lrn.cert.attached')}</bdi></span>}
        {fileId && <Button variant="quiet" onPress={() => { onChange(''); setName(''); }}>{t('lrn.cert.remove')}</Button>}
      </div>
      {failed && <p role="alert" className="erp-field-error">{t('lrn.cert.failed')}</p>}
    </div>
  );
}

/** Dates and times as the person reads them (their language, digits and time zone). */
export function useWhen() {
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  return {
    time: (iso: string | null | undefined) => (iso ? formatDateTime(iso, lang, timeZone, numbers) : ''),
    day: (iso: string | null | undefined) => (iso ? formatDate(iso.length === 10 ? `${iso}T12:00:00Z` : iso, lang, iso.length === 10 ? 'UTC' : timeZone, numbers) : ''),
  };
}

/** A decimal string as the person reads it (digits as chosen, trailing zeros dropped). */
export function useNumber() {
  const { numbers } = useLocaleSettings();
  return (value: string | null | undefined) => (value === null || value === undefined || value === '' ? '' : formatDecimal(trimZeros(value), numbers));
}

/** Whether a course is in use, as a chip with words. */
export function StatusActive({ active }: { active: boolean }) {
  const { t } = useText();
  return <StatusChip status={active ? 'active' : 'inactive'} label={active ? t('lrn.courses.active.yes') : t('lrn.courses.active.no')} />;
}
