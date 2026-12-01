// The account mapping tab of the payroll journals (slice S1.45; FR-XM-27, D-43): which account a payroll item is debited and credited to, per company. It is the generated table
// `itg.account_mappings`, so the list and the form are made by the list and form engine from its metadata; the server checks every save again.
import { useMemo } from 'react';
import { useNavigate, useParams } from 'react-router';
import { FormPage, ListPage, type Row, type TableMetadata, type ValidationSchema } from '@erp/engine';
import { useLocaleSettings, useText } from '@erp/i18n';
import { useToast } from '@erp/ui';
import metadataJson from '@erp/generated/metadata/itg.account_mappings.json';
import schemaJson from '@erp/generated/validation/itg.account_mappings.json';
import { companyName, useShell } from '../../shell/context';
import { MAPPINGS_TAB_PATH } from './journals-support';
import './journals-messages';

const metadata = metadataJson as TableMetadata;
const schema = schemaJson as ValidationSchema;
export const MAPPINGS_PATH = '/payroll/journals/mappings';

function useCompanyOptions(permission?: string) {
  const { me, can } = useShell();
  const { locale } = useLocaleSettings();
  return useMemo(() => me.companies.filter((c) => !permission || can(permission, c.id)).map((c) => ({ id: c.id, label: companyName(c, locale), detail: c.code })), [me.companies, can, permission, locale]);
}

export function MappingList() {
  const navigate = useNavigate();
  const { can, writable, activeCompany } = useShell();
  const { t } = useText();
  const options = useCompanyOptions();
  return (
    <ListPage metadata={metadata} columns={['companyId', 'sourceKind', 'sourceKey', 'allocationKey', 'debitAccount', 'creditAccount']}
      companies={{ activeId: activeCompany?.id ?? null, options }}
      canCreate={writable && can('itg.account_mappings.create', activeCompany?.id)} canShare={can('cfg.saved_views.share')} canExport={can('itg.exports.run')}
      description={t('jrn.mappings.help')}
      onCreate={() => { void navigate(`${MAPPINGS_PATH}/new`); }} onOpen={(row: Row) => { void navigate(`${MAPPINGS_PATH}/${String(row.id)}`); }}
      rowLabel={(row) => `${String(row.sourceKey ?? '')}${row.allocationKey ? ` / ${String(row.allocationKey)}` : ''}`} />
  );
}

export function MappingForm() {
  const { id } = useParams();
  const navigate = useNavigate();
  const toast = useToast();
  const { t } = useText();
  const { can, writable, activeCompany } = useShell();
  const creatable = useCompanyOptions('itg.account_mappings.create');
  const all = useCompanyOptions();
  const creating = !id;
  const inHand = creatable.find((c) => c.id === activeCompany?.id);
  const back = () => { void navigate(MAPPINGS_TAB_PATH); };
  return (
    <FormPage metadata={metadata} schema={schema} id={id ?? null} fields={['companyId', 'sourceKind', 'sourceKey', 'allocationKey', 'debitAccount', 'creditAccount']}
      defaults={{ companyId: inHand?.id ?? creatable[0]?.id ?? null }} companies={creating ? creatable : all}
      canCreate={writable && creatable.length > 0} canUpdate={writable && can('itg.account_mappings.update')} canDelete={false}
      canHistory={can('aud.history.view')} recordTitle={(row) => `${String(row.sourceKey ?? '')}`}
      help={{ allocationKey: t('jrn.mappings.help.allocation'), sourceKey: t('jrn.mappings.help.sourceKey') }}
      onSaved={(row, created, how) => {
        toast.success(t(created ? 'jrn.mappings.created' : 'jrn.mappings.saved', { key: String(row.sourceKey ?? '') }));
        if (how === 'form') void navigate(created ? `${MAPPINGS_PATH}/${String(row.id)}` : MAPPINGS_TAB_PATH, { replace: created });
      }}
      onDeleted={back} onCancel={back} />
  );
}
