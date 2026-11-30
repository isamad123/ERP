// Pieces shared by the performance screens (slice S1.49a; FR-HRM-PRF-01, FR-HRM-PRF-02): status chips with words, percents from fractions, the server's words for a refusal with field errors
// mapped beside the fields, progress bars, dates, and evidence files that belong to a goal (owner type `hrm.goals`, owner id the goal).
import { useRef, useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Download, Paperclip } from 'lucide-react';
import { Button, StatusChip, useToast } from '@erp/ui';
import { formatDate, formatDateTime, formatDecimal, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { PROOF_ACCEPT, PROOF_OWNER, proofFilesApi, type ProofFile } from '../../api/attendance-requests';
import type { CycleStatus, GoalStatus, ParticipantStatus } from '../../api/performance';
import { CYCLE_CHIP, GOAL_CHIP, PARTICIPANT_CHIP, fractionToPercent } from './performance-model';
import './performance.css';
import './performance-messages';

export const PERF = '/performance';

export function CycleChip({ status }: { status: CycleStatus }) {
  const { t } = useText();
  return <StatusChip status={CYCLE_CHIP[status] ?? 'info'} label={t(`perf.cycle.status.${status}` as MessageKey)} />;
}

export function ParticipantChip({ status }: { status: ParticipantStatus }) {
  const { t } = useText();
  return <StatusChip status={PARTICIPANT_CHIP[status] ?? 'info'} label={t(`perf.participant.${status}` as MessageKey)} />;
}

/** A goal's state in words; a goal that was submitted and waits for a decision says so clearly (never by colour alone). */
export function GoalChip({ status, waiting }: { status: GoalStatus; waiting: boolean }) {
  const { t } = useText();
  if (waiting) return <StatusChip status="pending" label={t('perf.goal.waiting')} />;
  return <StatusChip status={GOAL_CHIP[status] ?? 'info'} label={t(`perf.goal.status.${status}` as MessageKey)} />;
}

export const isForbidden = (error: unknown): boolean => error instanceof ApiProblem && error.status === 403;
export const isMissing = (error: unknown): boolean => error instanceof ApiProblem && error.status === 404;

export interface Refused { message: string; fields: Record<string, string> }

/** The server's words for a refusal: the general text, and the text of each field error by the server's field name (the form maps the names to its fields). */
export function usePerfRefusal(): (error: unknown) => Refused {
  const { t, server } = useText();
  const say = (key: string | undefined): string | null => (key ? server(key) : null);
  return (error) => {
    if (error instanceof ApiProblem) {
      if (error.status === 0) return { message: t('perf.error.network'), fields: {} };
      const fields: Record<string, string> = {};
      for (const [name, keys] of Object.entries(error.fieldErrors)) { const text = say(keys[0]); if (text) fields[name] = text; }
      const first = Object.values(fields)[0];
      const message = say(error.key) ?? say(error.errors[0]) ?? first ?? t('perf.error.generic');
      return { message, fields };
    }
    return { message: t('perf.error.generic'), fields: {} };
  };
}

/** Plain text of a refusal for a toast or a panel. */
export function usePerfMessage(): (error: unknown) => string {
  const refusal = usePerfRefusal();
  return (error) => refusal(error).message;
}

/** A fraction as the percent the person reads ("35%" with their digits). */
export function usePercent() {
  const { t } = useText();
  const { numbers } = useLocaleSettings();
  return (fraction: number | null | undefined): string => (fraction === null || fraction === undefined ? '' : t('perf.percent', { value: formatDecimal(fractionToPercent(fraction), numbers) }));
}

/** A figure (a target or an actual) as the person reads it. */
export function useFigure() {
  const { numbers } = useLocaleSettings();
  return (value: number | null | undefined): string => (value === null || value === undefined ? '' : formatDecimal(String(value), numbers));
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

/** A progress bar with a name and the percent in words beside it; no figure means "no progress recorded yet". */
export function ProgressBar({ progress, label }: { progress: number | null; label: string }) {
  const { t } = useText();
  const percent = usePercent();
  if (progress === null) return <span className="erp-muted">{t('perf.progress.none')}</span>;
  const value = Math.max(0, Math.min(1, progress));
  return (
    <span className="erp-perf-progress">
      <progress className="erp-perf-bar" aria-label={label} max={100} value={Math.round(value * 100)} />
      <span>{percent(progress)}</span>
    </span>
  );
}

// ------------------------------------------------------------------------------------------------------------------ evidence files

export const goalFilesKey = (goalId: string) => ['hrm', 'performance', 'files', goalId];

export function useGoalFiles(goalId: string | null) {
  return useQuery({ queryKey: goalFilesKey(goalId ?? ''), queryFn: ({ signal }) => proofFilesApi.list(PROOF_OWNER.goals, goalId as string, signal), enabled: !!goalId, staleTime: 30_000 });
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
      toast.error(t('perf.file.downloadError'));
    }
  };
}

/** The evidence of one progress entry: each file as a button that downloads it through the signed-in client. */
export function EvidenceLinks({ goalId, fileIds }: { goalId: string; fileIds: string[] }) {
  const { t } = useText();
  const files = useGoalFiles(fileIds.length > 0 ? goalId : null);
  const download = useFileDownload();
  if (fileIds.length === 0) return <span className="erp-muted">{t('perf.file.none')}</span>;
  return (
    <ul className="erp-perf-files">
      {fileIds.map((id) => {
        const file = files.data?.find((f) => f.id === id);
        return <li key={id}>{file ? <Button variant="quiet" icon={<Download size={16} aria-hidden="true" />} onPress={() => { void download(file); }}><bdi>{file.fileName}</bdi></Button> : <span className="erp-muted">{files.isPending ? t('perf.loading') : t('perf.file.attached')}</span>}</li>;
      })}
    </ul>
  );
}

/** Chooses and uploads evidence files for a goal; the ids of the stored files are handed back (several may be added). */
export function EvidenceUpload({ goalId, fileIds, onChange }: { goalId: string; fileIds: string[]; onChange: (fileIds: string[]) => void }) {
  const { t } = useText();
  const input = useRef<HTMLInputElement>(null);
  const queryClient = useQueryClient();
  const [names, setNames] = useState<Record<string, string>>({});
  const [failed, setFailed] = useState(false);
  const upload = useMutation({
    mutationFn: (file: File) => proofFilesApi.upload(PROOF_OWNER.goals, goalId, file),
    onSuccess: async (stored, file) => { setFailed(false); setNames((n) => ({ ...n, [stored.id]: file.name })); onChange([...fileIds, stored.id]); await queryClient.invalidateQueries({ queryKey: goalFilesKey(goalId) }); },
    onError: () => setFailed(true),
  });
  return (
    <div className="erp-stack erp-perf-upload">
      <input ref={input} type="file" accept={PROOF_ACCEPT} hidden aria-hidden="true" tabIndex={-1} data-testid="evidence-input"
        onChange={(e) => { const chosen = e.target.files?.[0]; e.target.value = ''; if (chosen) upload.mutate(chosen); }} />
      <div className="erp-row erp-wrap">
        <Button variant="secondary" icon={<Paperclip size={16} aria-hidden="true" />} isPending={upload.isPending} onPress={() => input.current?.click()}>{t('perf.file.add')}</Button>
      </div>
      {fileIds.length > 0 && (
        <ul className="erp-perf-files" aria-label={t('perf.file.list')}>
          {fileIds.map((id) => (
            <li key={id}><bdi>{names[id] ?? t('perf.file.attached')}</bdi> <Button variant="quiet" aria-label={t('perf.file.removeNamed', { name: names[id] ?? t('perf.file.attached') })} onPress={() => onChange(fileIds.filter((x) => x !== id))}>{t('perf.file.remove')}</Button></li>
          ))}
        </ul>)}
      {failed && <p role="alert" className="erp-field-error">{t('perf.file.failed')}</p>}
    </div>
  );
}
