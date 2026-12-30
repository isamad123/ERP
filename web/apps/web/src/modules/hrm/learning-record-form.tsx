// The form of a learning record (slice S1.50a; FR-HRM-LND-03, GHR-09): "Add external learning" and "Correct". A learning record is never changed or deleted: a correction is the whole corrected
// record, kept as a new row that names the one it replaces. The certificate is uploaded for the person's employment (owner type `hrm.learning_uploads`). The server checks everything again.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { parseDate } from '@internationalized/date';
import { Banner, Button, DateField, Dialog, SelectField, TextAreaField, TextField } from '@erp/ui';
import { useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { learningApi, type LearningRecord } from '../../api/learning';
import { useShell } from '../../shell/context';
import { OUTCOMES, checkRecord, emptyRecord, fractionToPct, nameIn, recordBody, trimZeros, type RecordDraft } from './learning-model';
import { CertificateUpload, useLearningRefusal } from './learning-parts';
import './learning.css';
import './learning-messages';

const draftOf = (r: LearningRecord): RecordDraft => ({
  courseId: r.courseId ?? '', title: r.title ?? '', completedOn: r.completedOn ?? '', hours: trimZeros(r.hours), outcome: r.outcome ?? '', score: trimZeros(r.score), attendance: fractionToPct(r.attendancePct),
  result: r.result ?? '', certificateFileId: r.certificateFileId ?? '', expiresOn: r.expiresOn ?? '',
});

export function RecordDialog({ employmentId, person, correcting, onClose }: { employmentId: string; person?: string; correcting?: LearningRecord | undefined; onClose: () => void }) {
  const { t } = useText();
  const { can } = useShell();
  const { locale } = useLocaleSettings();
  const refusal = useLearningRefusal();
  const queryClient = useQueryClient();
  const [draft, setDraft] = useState<RecordDraft>(() => (correcting ? draftOf(correcting) : emptyRecord()));
  const [tried, setTried] = useState(false);
  const [message, setMessage] = useState<string | null>(null);
  const courses = useQuery({ queryKey: ['hrm', 'learning', 'courses'], queryFn: ({ signal }) => learningApi.courses(signal), enabled: !correcting && can('hrm.courses.read'), staleTime: 60_000 });
  const patch = (change: Partial<RecordDraft>) => setDraft((d) => ({ ...d, ...change }));
  const errors = tried ? checkRecord(draft, correcting) : {};
  const say = (key: string | undefined) => (key ? t(key as MessageKey) : null);
  const save = useMutation({
    mutationFn: () => (correcting ? learningApi.correctRecord(correcting.id, recordBody(draft)) : learningApi.addRecord(recordBody(draft, employmentId))),
    onSuccess: async () => { await queryClient.invalidateQueries({ queryKey: ['hrm', 'learning'] }); onClose(); },
    onError: (e) => setMessage(refusal(e)),
  });
  const submit = () => {
    setTried(true);
    if (Object.keys(checkRecord(draft, correcting)).length > 0) { setMessage(t('lrn.fix')); return; }
    setMessage(null);
    save.mutate();
  };
  return (
    <Dialog title={correcting ? t('lrn.record.correctTitle') : t('lrn.record.addTitle')} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => <>
        <Button variant="quiet" onPress={close}>{t('lrn.cancel')}</Button>
        <Button variant="primary" isPending={save.isPending} onPress={submit}>{correcting ? t('lrn.record.correctSave') : t('lrn.record.save')}</Button>
      </>}>
      {person && <p><strong><bdi>{person}</bdi></strong></p>}
      {correcting && <p className="erp-muted">{t('lrn.record.correctHelp')}</p>}
      {message && <Banner tone="danger" title={message}>{null}</Banner>}
      <div className="erp-lrn-fields">
        <div className="erp-lrn-wide"><TextField label={t('lrn.record.title')} isRequired maxLength={200} value={draft.title} onChange={(v) => patch({ title: v })} error={say(errors.title)} /></div>
        {!correcting && (courses.data?.length ?? 0) > 0 && (
          <SelectField label={t('lrn.record.course')} help={t('lrn.record.course.help')} value={draft.courseId} onChange={(v) => patch({ courseId: v })}
            options={[{ id: '', label: t('lrn.record.course.none') }, ...(courses.data ?? []).filter((c) => c.isActive).map((c) => ({ id: c.id, label: `${c.code} ${nameIn(c.nameI18n, locale)}`.trim() }))]} />)}
        <DateField label={t('lrn.record.completedOn')} isRequired value={draft.completedOn ? parseDate(draft.completedOn) : null} onChange={(v) => patch({ completedOn: v ? v.toString() : '' })} error={say(errors.completedOn)} />
        <SelectField label={t('lrn.record.outcome')} isRequired value={draft.outcome} onChange={(v) => patch({ outcome: v as RecordDraft['outcome'] })} error={say(errors.outcome)}
          options={OUTCOMES.map((o) => ({ id: o, label: t(`lrn.outcome.${o}` as MessageKey) }))} />
        <TextField label={t('lrn.record.hours')} isCode inputMode="numeric" value={draft.hours} onChange={(v) => patch({ hours: v })} error={say(errors.hours)} />
        <TextField label={t('lrn.record.score')} isCode inputMode="numeric" value={draft.score} onChange={(v) => patch({ score: v })} error={say(errors.score)} />
        {correcting && <TextField label={t('lrn.record.attendance')} help={t('lrn.record.attendance.help')} isCode inputMode="numeric" value={draft.attendance} onChange={(v) => patch({ attendance: v })} error={say(errors.attendance)} />}
        <DateField label={t('lrn.record.expiresOn')} help={t('lrn.record.expiresOn.help')} value={draft.expiresOn ? parseDate(draft.expiresOn) : null} onChange={(v) => patch({ expiresOn: v ? v.toString() : '' })} error={say(errors.expiresOn)} />
        <div className="erp-lrn-wide"><TextAreaField label={t('lrn.record.result')} maxLength={1000} value={draft.result} onChange={(v) => patch({ result: v })} /></div>
        <div className="erp-lrn-wide"><CertificateUpload employmentId={employmentId} fileId={draft.certificateFileId} onChange={(id) => patch({ certificateFileId: id })} /></div>
      </div>
    </Dialog>
  );
}
