// The "Required training" tab (slice S1.50b; FR-HRM-LND-04, LND-05): everyone's required training in the caller's scope with status, unit and course filters, and for HR a Waive action that needs a
// reason (the server refuses a person's own requirement and says why in its words).
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, Dialog, EmptyState, ErrorPanel, ScrollRegion, SelectField, Skeleton, TextAreaField, useToast } from '@erp/ui';
import { formatInteger, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { trainingApi, type Requirement } from '../../api/training';
import { useShell } from '../../shell/context';
import { nameIn } from './learning-model';
import { isForbidden, useLearningRefusal, useWhen } from './learning-parts';
import { REQUIREMENT_FILTERS, reasonOk } from './training-model';
import { RequirementChip, useCourseOptions, useUnitOptions } from './training-parts';
import './learning.css';
import './training-messages';
import { RecordPicker } from '../organization/org-record-picker';

export function RequiredTab() {
  const { t } = useText();
  const { can, writable } = useShell();
  const { locale, numbers } = useLocaleSettings();
  const when = useWhen();
  const refusal = useLearningRefusal();
  const [status, setStatus] = useState('');
  const [unitId, setUnitId] = useState('');
  const [courseId, setCourseId] = useState('');
  const [waiving, setWaiving] = useState<Requirement | null>(null);
  const units = useUnitOptions();
  const courses = useCourseOptions(can('hrm.courses.read'));
  const list = useQuery({
    queryKey: ['hrm', 'training', 'requirements', status, unitId, courseId],
    queryFn: ({ signal }) => trainingApi.requirements({ ...(status ? { status } : {}), ...(unitId ? { unitId } : {}), ...(courseId ? { courseId } : {}) }, signal),
    placeholderData: (p) => p,
  });
  const canWaive = can('hrm.training_requirements.waive');
  return (
    <div className="erp-stack">
      <div className="erp-lrn-fields">
        <SelectField label={t('trn.filter.status')} value={status} onChange={setStatus}
          options={REQUIREMENT_FILTERS.map((s) => ({ id: s, label: s ? t(`trn.status.${s}` as MessageKey) : t('trn.filter.all') }))} />
        <RecordPicker label={t('trn.filter.unit')} emptyId="" value={unitId} onChange={setUnitId} options={units} />
        <RecordPicker label={t('trn.filter.course')} emptyId="" value={courseId} onChange={setCourseId} options={courses.options} />
      </div>
      {list.isPending && <Skeleton lines={6} />}
      {list.isError && <ErrorPanel title={t('trn.req.error')} message={isForbidden(list.error) ? t('trn.denied.body') : refusal(list.error)} action={<Button onPress={() => { void list.refetch(); }}>{t('trn.retry')}</Button>} />}
      {list.data && list.data.requirements.length === 0 && <EmptyState title={t('trn.req.empty')}>{t('trn.req.empty.body')}</EmptyState>}
      {list.data && list.data.requirements.length > 0 && (
        <>
          <p className="erp-small erp-muted">{t('trn.req.total', { count: formatInteger(list.data.total, numbers) })}</p>
          <ScrollRegion label={t('trn.req.title')}>
            <table className="erp-table erp-lrn-table">
              <caption className="erp-visually-hidden">{t('trn.req.title')}</caption>
              <thead><tr>
                <th scope="col">{t('trn.col.employee')}</th><th scope="col">{t('trn.col.unit')}</th><th scope="col">{t('trn.col.course')}</th><th scope="col">{t('trn.col.due')}</th>
                <th scope="col">{t('trn.col.status')}</th><th scope="col">{t('trn.col.overdue')}</th>
                {canWaive && <th scope="col"><span className="erp-visually-hidden">{t('trn.col.actions')}</span></th>}
              </tr></thead>
              <tbody>
                {list.data.requirements.map((r) => (
                  <tr key={r.id}>
                    <th scope="row"><bdi>{[r.employeeNo, r.name].filter(Boolean).join(' ')}</bdi></th>
                    <td>{r.unitName ? <bdi>{r.unitName}</bdi> : <span className="erp-muted">{t('trn.none')}</span>}</td>
                    <td><bdi>{r.courseCode}</bdi> {nameIn(r.courseName, locale)}</td>
                    <td>{when.day(r.dueDate)}</td>
                    <td>
                      <RequirementChip status={r.status} />
                      {r.renewal && <p className="erp-small erp-muted">{t('trn.req.renewal')}</p>}
                      {r.status === 'waived' && r.waivedReason && <p className="erp-small erp-muted">{t('trn.req.reasonShown', { reason: r.waivedReason })}</p>}
                      {r.status === 'completed' && r.completedOn && <p className="erp-small erp-muted">{t('trn.req.completedOn', { date: when.day(r.completedOn) })}</p>}
                    </td>
                    <td>{r.status === 'overdue' ? formatInteger(r.daysOverdue, numbers) : ''}</td>
                    {canWaive && (
                      <td>{(r.status === 'due' || r.status === 'overdue') && (
                        <Button variant="quiet" isDisabled={!writable} aria-label={t('trn.waive.for', { course: r.courseCode, person: r.name ?? r.employeeNo ?? '' })} onPress={() => setWaiving(r)}>{t('trn.waive')}</Button>)}
                      </td>)}
                  </tr>))}
              </tbody>
            </table>
          </ScrollRegion>
        </>)}
      {waiving && <WaiveDialog requirement={waiving} onClose={() => setWaiving(null)} />}
    </div>
  );
}

export function WaiveDialog({ requirement, onClose }: { requirement: Requirement; onClose: () => void }) {
  const { t } = useText();
  const toast = useToast();
  const refusal = useLearningRefusal();
  const queryClient = useQueryClient();
  const [reason, setReason] = useState('');
  const [tried, setTried] = useState(false);
  const [message, setMessage] = useState<string | null>(null);
  const save = useMutation({
    mutationFn: () => trainingApi.waive(requirement.id, reason.trim()),
    onSuccess: async () => { toast.success(t('trn.waived')); await queryClient.invalidateQueries({ queryKey: ['hrm', 'training'] }); onClose(); },
    onError: (e) => setMessage(refusal(e)),
  });
  const submit = () => {
    setTried(true);
    if (!reasonOk(reason)) return;
    setMessage(null);
    save.mutate();
  };
  return (
    <Dialog title={t('trn.waive.title')} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => <>
        <Button variant="quiet" onPress={close}>{t('trn.cancel')}</Button>
        <Button variant="primary" isPending={save.isPending} onPress={submit}>{t('trn.waive.save')}</Button>
      </>}>
      <p className="erp-muted">{t('trn.waive.help')}</p>
      <p><bdi>{[requirement.employeeNo, requirement.name].filter(Boolean).join(' ')}</bdi> · <bdi>{requirement.courseCode}</bdi></p>
      {message && <Banner tone="danger" title={message}>{null}</Banner>}
      <TextAreaField label={t('trn.waive.reason')} isRequired maxLength={500} value={reason} onChange={setReason} error={tried && !reasonOk(reason) ? t('trn.waive.reason.required') : null} />
    </Dialog>
  );
}
