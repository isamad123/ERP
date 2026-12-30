// Pay groups (slice S1.34a Build item 1; FR-HRM-PAY-01, GHR-06): the list and form made by the engine from the generated metadata of
// hrm.pay_groups. Reads are the generated list; creating and changing go to the pay group service (the generated writes are closed),
// which checks the frequency, the cut-off and payment offsets and the periods already generated. The approval threshold is salary-class
// data: without access to it the field is not shown. An employee's pay group is never set here: it changes through an employment event.
import { useMemo } from 'react';
import { useQuery } from '@tanstack/react-query';
import { Route, Routes, useNavigate, useParams } from 'react-router';
import { EngineProvider, FormPage, ListPage, nameIn, type EngineApi, type FormValues, type Row, type TableMetadata, type ValidationSchema } from '@erp/engine';
import { useLocaleSettings, useText } from '@erp/i18n';
import { useToast } from '@erp/ui';
import metadataJson from '@erp/generated/metadata/hrm.pay_groups.json';
import schemaJson from '@erp/generated/validation/hrm.pay_groups.json';
import { sendText } from '../../api/client';
import { companyName, useShell } from '../../shell/context';
import './pay-messages';
import { payApi } from '../../api/pay';
import { accountOptions } from './payment-accounts';
import { recordEditor } from '../organization/org-record-picker';

const metadata = metadataJson as TableMetadata;
const schema = schemaJson as ValidationSchema;
/** A new group takes the company's currency when none is typed (S1.34 Q2); an existing one always has its own. */
const newSchema: ValidationSchema = { ...schema, required: schema.required.filter((f) => f !== 'currencyCode') };
const api: EngineApi = { send: sendText };
export const PAY_GROUPS_PATH = '/payroll/pay-groups';

export default function PayGroupsScreen() {
  return (
    <EngineProvider api={api}>
      <Routes>
        <Route index element={<GroupList />} />
        <Route path="new" element={<GroupForm />} />
        <Route path=":id" element={<GroupForm />} />
      </Routes>
    </EngineProvider>
  );
}

function useGroupTitle() {
  const { locale } = useLocaleSettings();
  return (row: FormValues) => `${String(row.code ?? '')} ${nameIn(row.nameI18n, locale)}`.trim();
}

function useCompanyOptions(permission?: string) {
  const { me, can } = useShell();
  const { locale } = useLocaleSettings();
  return useMemo(() => me.companies.filter((c) => !permission || can(permission, c.id))
    .map((c) => ({ id: c.id, label: companyName(c, locale), detail: c.code })), [me.companies, can, permission, locale]);
}

function GroupList() {
  const navigate = useNavigate();
  const { can, writable, activeCompany } = useShell();
  const { t } = useText();
  const options = useCompanyOptions();
  const title = useGroupTitle();
  return (
    <ListPage metadata={metadata} columns={['code', 'nameI18n', 'frequency', 'currencyCode', 'companyId', 'isActive']}
      companies={{ activeId: activeCompany?.id ?? null, options }}
      canCreate={writable && can('hrm.pay_groups.create', activeCompany?.id)} canShare={can('cfg.saved_views.share')} canExport={can('itg.exports.run')}
      description={t('pay.groups.description')}
      onCreate={() => { void navigate(`${PAY_GROUPS_PATH}/new`); }} onOpen={(row: Row) => { void navigate(`${PAY_GROUPS_PATH}/${row.id}`); }}
      rowLabel={(row) => title(row)} />
  );
}

const GROUP_EDITORS = {
  companyBankAccountId: recordEditor((values) => {
    const { locale } = useLocaleSettings();
    const { can } = useShell();
    const company = typeof values.companyId === 'string' ? values.companyId : null;
    const asked = company !== null && can('hrm.pay_groups.update'); // who only reads a group is not shown its account, and the page does not ask for it (R-3261)
    const choices = useQuery({ queryKey: ['hrm', 'pay-group-accounts', company], enabled: asked, staleTime: 60_000, queryFn: ({ signal }) => payApi.bankAccounts(company as string, signal) });
    const options = useMemo(() => accountOptions(choices.data?.accounts ?? [], locale), [choices.data, locale]);
    return { options, isPending: asked && choices.isPending, failed: choices.isError };
  }),
};

function GroupForm() {
  const { id } = useParams();
  const navigate = useNavigate();
  const toast = useToast();
  const { t } = useText();
  const { can, writable, activeCompany } = useShell();
  const creatable = useCompanyOptions('hrm.pay_groups.create');
  const all = useCompanyOptions();
  const title = useGroupTitle();
  const creating = !id;
  const inHand = creatable.find((c) => c.id === activeCompany?.id);
  const defaults = { companyId: inHand?.id ?? creatable[0]?.id ?? null, isActive: true, earlyReleaseEnabled: false, nameI18n: {} };
  return (
    <FormPage metadata={metadata} schema={creating ? newSchema : schema} id={id ?? null}
      fields={['companyId', 'code', 'nameI18n', 'frequency', 'currencyCode', 'taxYearStartMonth', 'cutOffDay', 'paymentDay', 'companyBankAccountId', 'approvalThreshold', 'earlyReleaseEnabled', 'roundingMode', 'isActive']}
      defaults={defaults} companies={creating ? creatable : all} editors={GROUP_EDITORS}
      canCreate={writable && creatable.length > 0} canUpdate={writable && can('hrm.pay_groups.update')} canDelete={false}
      canHistory={can('aud.history.view')} recordTitle={title}
      help={{
        code: t('pay.groups.help.code'), currencyCode: t('pay.groups.help.currency'), taxYearStartMonth: t('pay.groups.help.startMonth'),
        cutOffDay: t('pay.groups.help.cutOff'), paymentDay: t('pay.groups.help.payment'), approvalThreshold: t('pay.groups.help.threshold'), earlyReleaseEnabled: t('pay.groups.help.early'), roundingMode: t('pay.groups.help.rounding'),
      }}
      onSaved={(row, created, how) => {
        // S1.38a: a changed approval threshold waits for a second person (the answer is 202 with `approvalThresholdChange`); the form says so instead of "saved".
        // S1.82b: every change of the early release switch waits for a second person too (R-2099).
        if (row.earlyReleaseChange) toast.success(t('pay.groups.earlyPending', { group: title(row) }));
        if (!created && row.approvalThresholdChange) toast.success(t('pay.groups.thresholdPending', { group: title(row) }));
        else if (!row.earlyReleaseChange) toast.success(created ? t('pay.groups.created', { group: title(row) }) : how === 'activation'
          ? t(row.isActive ? 'pay.groups.activated' : 'pay.groups.deactivated', { group: title(row) }) : t('pay.groups.saved', { group: title(row) }));
        if (how === 'form') void navigate(created ? `${PAY_GROUPS_PATH}/${row.id}` : PAY_GROUPS_PATH, { replace: created });
      }}
      onDeleted={() => { void navigate(PAY_GROUPS_PATH); }}
      onCancel={() => { void navigate(PAY_GROUPS_PATH); }} />
  );
}
