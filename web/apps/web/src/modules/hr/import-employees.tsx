// Import employees (slice S1.21b Build item 9; FR-HRM-EMP-07, -18, FR-KRN-INT-03): the entry to the import centre for the type `hrm.employees`. It says what a row holds (the columns of the type, from the centre's own list),
// what happens to duplicates (an exact identifier stops the row; a possible match stops it too and opens a case in the review queue), and that an import of employees is never rolled back (an employee's record is kept).
// The file is checked and committed in the import centre, so the checks, the limits and the error file are the ones every import has.
import { useQuery } from '@tanstack/react-query';
import { useNavigate } from 'react-router';
import { Banner, Button, EmptyState, ErrorPanel, Link, PageHeader, ScrollRegion, Skeleton } from '@erp/ui';
import { useDocumentTitle } from '@erp/engine';
import { useLocaleSettings, useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { importsApi } from '../../api/imports';
import { useShell } from '../../shell/context';
import './employee-changes-messages';
import './employees-messages';
import './employees.css';

export const EMPLOYEE_IMPORT_TYPE = 'hrm.employees';

export default function ImportEmployeesScreen() {
  const { t } = useText();
  const { can, writable } = useShell();
  const { locale } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const navigate = useNavigate();
  useDocumentTitle(t('imp.emp.title'));
  const mayCentre = can('itg.imports.manage');
  const types = useQuery({ queryKey: ['itg', 'imports', 'types'], enabled: mayCentre, queryFn: importsApi.types });
  const type = types.data?.find((x) => x.code === EMPLOYEE_IMPORT_TYPE) ?? null;
  const open = () => { void navigate(`/admin/imports?type=${EMPLOYEE_IMPORT_TYPE}`); };
  return (
    <div className="erp-page">
      <PageHeader title={t('imp.emp.title')} description={t('imp.emp.description')}
        actions={mayCentre ? <Button variant="primary" isDisabled={!writable || (type !== null && !type.canRun)} onPress={open}>{t('imp.emp.open')}</Button> : undefined} />
      {!mayCentre && <Banner tone="warning" title={t('imp.emp.noCentre')}>{t('imp.emp.noCentre.body')}</Banner>}
      <Banner tone="info" title={t('imp.emp.rules')}>
        <ul className="erp-emp-matches">
          <li>{t('imp.emp.rule.exact')}</li>
          <li>{t('imp.emp.rule.possible')}</li>
          <li>{t('imp.emp.rule.noRollback')}</li>
          <li>{t('imp.emp.rule.payGroup')}</li>
        </ul>
      </Banner>
      <p><Link href="/people/duplicates">{t('imp.emp.queue')}</Link></p>
      {mayCentre && types.isPending && <Skeleton lines={5} />}
      {mayCentre && types.isError && <ErrorPanel title={t('emp.error.load')} message={types.error instanceof ApiProblem && types.error.status === 403 ? t('emp.denied') : t('emp.error.generic')} />}
      {mayCentre && types.isSuccess && (type === null ? <EmptyState title={t('imp.emp.missing')} /> : (
        <ScrollRegion label={t('imp.emp.columns')}>
          <table className="erp-table erp-emp-table" aria-label={t('imp.emp.columns')}>
            <thead><tr><th scope="col">{t('imp.emp.col.name')}</th><th scope="col">{t('imp.emp.col.meaning')}</th><th scope="col">{t('imp.emp.col.required')}</th><th scope="col">{t('imp.emp.col.example')}</th></tr></thead>
            <tbody>{type.columns.map((c) => (
              <tr key={c.name}><th scope="row"><bdi>{c.name}</bdi></th><td>{c.label[lang] ?? c.label.en ?? c.name}</td><td>{c.required ? t('imp.emp.yes') : t('imp.emp.no')}</td><td><bdi>{c.example ?? ''}</bdi></td></tr>
            ))}</tbody>
          </table>
        </ScrollRegion>
      ))}
    </div>
  );
}
