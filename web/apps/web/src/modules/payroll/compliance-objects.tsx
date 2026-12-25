// Loaded return and tax-certificate layouts (R-582, ruling R-581; FR-HRM-CPL-02, CPL-04, GHR-08): a read-only list of the template objects loaded into this customer, per company and version, with status,
// the pack they came from, the pack object's validation record and whether the document layout they name is ready in English and Urdu. There is no editor: a layout arrives only as validated pack data
// (R-550, R-560). Nothing statutory is held here; every value is the server's.
import { useQuery } from '@tanstack/react-query';
import { Button, EmptyState, ErrorPanel, ScrollRegion, Skeleton, StatusChip } from '@erp/ui';
import { formatInteger, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { complianceApi, type TemplateObject } from '../../api/compliance';
import { useShell } from '../../shell/context';
import { textIn } from './compliance-model';
import { useRefusal } from './compliance-common';

const str = (value: unknown): string => (typeof value === 'string' ? value : '');

export default function ObjectsTab() {
  const { t } = useText();
  const { me } = useShell();
  const refusal = useRefusal();
  const { numbers, locale } = useLocaleSettings();
  const lang: 'en' | 'ur' = locale === 'ur' ? 'ur' : 'en';
  const list = useQuery({ queryKey: ['hrm', 'compliance', 'template-objects'], queryFn: ({ signal }) => complianceApi.templateObjects(signal) });
  const companyName = (id: string) => { const c = me.companies.find((x) => x.id === id); return c ? textIn(c.name, lang) || c.code : ''; };
  const origin = (o: TemplateObject, readable: boolean) => {
    if (o.source === 'tenant') return t('cpl.obj.origin.tenant');
    if (!o.pack) return readable ? t('cpl.obj.origin.tenant') : t('cpl.obj.origin.hidden');
    return t(o.pack.changedByCustomer ? 'cpl.obj.origin.packChanged' : 'cpl.obj.origin.pack', { pack: o.pack.packId, version: o.pack.packVersion });
  };
  const validation = (o: TemplateObject, readable: boolean) => {
    if (!readable) return '';
    const v = o.pack?.validation;
    return v ? t('cpl.obj.validation.record', { reviewer: str(v.reviewer), qualification: str(v.qualification), date: str(v.date) }) : t('cpl.obj.validation.none');
  };
  const document = (o: TemplateObject) => {
    if (!o.documentLayout) return t('cpl.obj.document.none');
    const ready = o.documentLayout.activeLanguages;
    return ready.length === 2 ? t('cpl.obj.document.ready', { languages: ready.join(', ') }) : t('cpl.obj.document.missing', { code: o.documentLayout.code });
  };
  return (
    <div className="erp-stack">
      <p>{t('cpl.obj.intro')}</p>
      {list.isPending && <Skeleton lines={3} />}
      {list.isError && <ErrorPanel title={t('cpl.loadError')} message={refusal(list.error)} action={<Button variant="primary" onPress={() => { void list.refetch(); }}>{t('cpl.retry')}</Button>} />}
      {list.data && list.data.items.length === 0 && <EmptyState title={t('cpl.obj.none')}>{t('cpl.obj.none.body')}</EmptyState>}
      {list.data && !list.data.packsReadable && <p>{t('cpl.obj.packsHidden')}</p>}
      {list.data && list.data.items.length > 0 && (
        <ScrollRegion label={t('cpl.obj.region')}>
          <table className="erp-table erp-cpl-table">
            <caption className="erp-visually-hidden">{t('cpl.obj.region')}</caption>
            <thead><tr>
              <th scope="col">{t('cpl.obj.col.code')}</th><th scope="col">{t('cpl.obj.col.company')}</th><th scope="col">{t('cpl.obj.col.kind')}</th><th scope="col">{t('cpl.obj.col.version')}</th>
              <th scope="col">{t('cpl.obj.col.status')}</th><th scope="col">{t('cpl.obj.col.origin')}</th><th scope="col">{t('cpl.obj.col.validation')}</th><th scope="col">{t('cpl.obj.col.document')}</th>
            </tr></thead>
            <tbody>{list.data.items.map((o) => (
              <tr key={o.id}>
                <td><bdi>{o.code}</bdi><div>{textIn(o.name, lang)}</div></td>
                <td><bdi>{companyName(o.companyId)}</bdi></td>
                <td>{t(`cpl.obj.kind.${o.kind}` as MessageKey)}</td>
                <td>{formatInteger(o.versionNo, numbers)}</td>
                <td><StatusChip status={o.isActive ? 'approved' : 'inactive'} label={t(`cpl.obj.status.${o.status}` as MessageKey)} /></td>
                <td>{origin(o, list.data.packsReadable)}</td>
                <td>{validation(o, list.data.packsReadable)}</td>
                <td>{document(o)}</td>
              </tr>))}
            </tbody>
          </table>
        </ScrollRegion>)}
    </div>
  );
}
