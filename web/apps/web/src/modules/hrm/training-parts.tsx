// Pieces shared by the required training screens (slice S1.50b; FR-HRM-LND-04 to LND-07): status chips with words, the unit and course pickers' options, and the compact table of certifications.
import { useQuery } from '@tanstack/react-query';
import { Link, ScrollRegion, StatusChip } from '@erp/ui';
import { useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { attendanceReportsApi } from '../../api/attendance-reports';
import { learningApi } from '../../api/learning';
import type { CertState, Certification, RequirementStatus } from '../../api/training';
import { nameIn } from './learning-model';
import { useNumber, useWhen } from './learning-parts';
import { CERT_CHIP, REQUIREMENT_CHIP } from './training-model';
import './learning.css';
import './training-messages';

export function RequirementChip({ status }: { status: RequirementStatus }) {
  const { t } = useText();
  return <StatusChip status={REQUIREMENT_CHIP[status] ?? 'info'} label={t(`trn.status.${status}` as MessageKey)} />;
}

export function CertChip({ state }: { state: CertState }) {
  const { t } = useText();
  return <StatusChip status={CERT_CHIP[state] ?? 'info'} label={t(`trn.state.${state}` as MessageKey)} />;
}

/** The options of the unit filter (names in the person's language). */
export function useUnitOptions(enabled = true) {
  const { t } = useText();
  const { locale } = useLocaleSettings();
  const units = useQuery({ queryKey: ['hrm', 'training', 'units'], queryFn: ({ signal }) => attendanceReportsApi.units(signal), enabled, staleTime: 60_000 });
  return [{ id: '', label: t('trn.filter.allUnits') }, ...(units.data?.items ?? []).map((u) => ({ id: u.id, label: nameIn(u.nameI18n, locale) || u.code }))];
}

/** The options of the course filter (the catalogue's course master data). */
export function useCourseOptions(enabled = true) {
  const { t } = useText();
  const { locale } = useLocaleSettings();
  const courses = useQuery({ queryKey: ['hrm', 'learning', 'courses'], queryFn: ({ signal }) => learningApi.courses(signal), enabled, staleTime: 60_000 });
  return { all: courses.data ?? [], options: [{ id: '', label: t('trn.filter.allCourses') }, ...(courses.data ?? []).map((c) => ({ id: c.id, label: `${c.code} ${nameIn(c.nameI18n, locale)}`.trim() }))] };
}

/** A table of certifications with state, days left and a link to the renewal course. `showPerson` adds the employee and unit columns. */
export function CertificationTable({ items, label, showPerson }: { items: Certification[]; label: string; showPerson: boolean }) {
  const { t } = useText();
  const when = useWhen();
  const number = useNumber();
  return (
    <ScrollRegion label={label}>
      <table className="erp-table erp-lrn-table">
        <caption className="erp-visually-hidden">{label}</caption>
        <thead><tr>
          {showPerson && <th scope="col">{t('trn.col.employee')}</th>}
          {showPerson && <th scope="col">{t('trn.col.unit')}</th>}
          <th scope="col">{t('trn.cert.col.title')}</th><th scope="col">{t('trn.cert.col.expires')}</th><th scope="col">{t('trn.cert.col.left')}</th><th scope="col">{t('trn.cert.col.state')}</th><th scope="col">{t('trn.cert.col.renew')}</th>
        </tr></thead>
        <tbody>
          {items.map((c) => (
            <tr key={c.recordId}>
              {showPerson && <th scope="row"><bdi>{[c.employeeNo, c.name].filter(Boolean).join(' ')}</bdi></th>}
              {showPerson && <td>{c.unitName ? <bdi>{c.unitName}</bdi> : <span className="erp-muted">{t('trn.none')}</span>}</td>}
              {showPerson ? <td><bdi>{c.title}</bdi></td> : <th scope="row"><bdi>{c.title}</bdi></th>}
              <td>{c.expiresOn ? when.day(c.expiresOn) : <span className="erp-muted">{t('trn.cert.noExpiry')}</span>}</td>
              <td>{c.daysLeft === null ? '' : c.daysLeft >= 0 ? t('trn.cert.left', { count: number(String(c.daysLeft)) }) : t('trn.cert.expiredAgo', { count: number(String(-c.daysLeft)) })}</td>
              <td><CertChip state={c.state} /></td>
              <td>{c.renewal
                ? <><Link href={`/learning/catalogue`} aria-label={t('trn.cert.renew.open', { course: c.courseCode ?? c.title })}>{t('trn.cert.renew')}</Link> <span className="erp-small erp-muted">{t('trn.cert.renew.sessions', { count: number(String(c.renewal.openSessions)) })}</span></>
                : <span className="erp-muted">{t('trn.cert.renew.none')}</span>}</td>
            </tr>))}
        </tbody>
      </table>
    </ScrollRegion>
  );
}
