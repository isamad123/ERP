// "My required training and certifications" (slice S1.50b; FR-HRM-LND-05, LND-06): two small lists under My learning, from the caller's own requirements and certifications. Loaded by the lazy
// My learning screen, never by the shell.
import { useQuery } from '@tanstack/react-query';
import { EmptyState, ErrorPanel, ScrollRegion, Skeleton } from '@erp/ui';
import { formatInteger, useLocaleSettings, useText } from '@erp/i18n';
import { trainingApi } from '../../api/training';
import { useShell } from '../../shell/context';
import { nameIn } from './learning-model';
import { isForbidden, useLearningRefusal, useWhen } from './learning-parts';
import { CertificationTable, RequirementChip } from './training-parts';
import './learning.css';
import './training-messages';

/** Shown for the signed-in person only (never for another person's page). */
export function MyTraining() {
  const { t } = useText();
  const { can } = useShell();
  const { locale, numbers } = useLocaleSettings();
  const when = useWhen();
  const refusal = useLearningRefusal();
  const allowed = can('hrm.learning_records.read');
  const requirements = useQuery({ queryKey: ['hrm', 'training', 'my', 'requirements'], queryFn: ({ signal }) => trainingApi.myRequirements(signal), enabled: allowed, retry: false });
  const certifications = useQuery({ queryKey: ['hrm', 'training', 'my', 'certifications'], queryFn: ({ signal }) => trainingApi.myCertifications(signal), enabled: allowed, retry: false });
  if (!allowed) return null;
  const failed = (e: unknown) => (isForbidden(e) ? t('trn.my.denied') : refusal(e));
  return (
    <div className="erp-stack">
      <section className="erp-stack">
        <h2>{t('trn.my.required')}</h2>
        {requirements.isPending && <Skeleton lines={3} />}
        {requirements.isError && <ErrorPanel title={t('trn.my.error')} message={failed(requirements.error)} />}
        {requirements.data && (requirements.data.requirements ?? []).length === 0 && <EmptyState title={t('trn.my.required.empty')}>{null}</EmptyState>}
        {requirements.data && (requirements.data.requirements ?? []).length > 0 && (
          <ScrollRegion label={t('trn.my.required')}>
            <table className="erp-table erp-lrn-table">
              <caption className="erp-visually-hidden">{t('trn.my.required')}</caption>
              <thead><tr><th scope="col">{t('trn.col.course')}</th><th scope="col">{t('trn.col.due')}</th><th scope="col">{t('trn.col.status')}</th><th scope="col">{t('trn.col.overdue')}</th></tr></thead>
              <tbody>
                {(requirements.data.requirements ?? []).map((r) => (
                  <tr key={r.id}>
                    <th scope="row"><bdi>{r.courseCode}</bdi> {nameIn(r.courseName, locale)}</th>
                    <td>{when.day(r.dueDate)}</td>
                    <td><RequirementChip status={r.status} />{r.renewal && <p className="erp-small erp-muted">{t('trn.req.renewal')}</p>}</td>
                    <td>{r.status === 'overdue' ? formatInteger(r.daysOverdue, numbers) : ''}</td>
                  </tr>))}
              </tbody>
            </table>
          </ScrollRegion>)}
      </section>
      <section className="erp-stack">
        <h2>{t('trn.my.certs')}</h2>
        {certifications.isPending && <Skeleton lines={3} />}
        {certifications.isError && <ErrorPanel title={t('trn.my.error')} message={failed(certifications.error)} />}
        {certifications.data && (certifications.data.certifications ?? []).length === 0 && <EmptyState title={t('trn.my.certs.empty')}>{null}</EmptyState>}
        {certifications.data && (certifications.data.certifications ?? []).length > 0 && <CertificationTable items={certifications.data.certifications} label={t('trn.my.certs')} showPerson={false} />}
      </section>
    </div>
  );
}
