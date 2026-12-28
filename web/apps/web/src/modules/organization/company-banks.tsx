// Banks (slice S1.97 item 3; FR-HRM-EMP-06, PAY-23): the banks people and companies hold accounts with, by the engine from the generated metadata of ref.banks. A country pack brings its banks; one that is
// missing is entered here, one no longer used is switched off. A bank is never deleted, because pay details name it (R-2949).
import { Route, Routes, useNavigate, useParams } from 'react-router';
import { EngineProvider, FormPage, ListPage, nameIn, type EngineApi, type FormValues, type Row, type TableMetadata, type ValidationSchema } from '@erp/engine';
import { useLocaleSettings, useText } from '@erp/i18n';
import { useToast } from '@erp/ui';
import metadataJson from '@erp/generated/metadata/ref.banks.json';
import schemaJson from '@erp/generated/validation/ref.banks.json';
import { sendText } from '../../api/client';
import { useShell } from '../../shell/context';
import './company-setup-messages';

const metadata = metadataJson as TableMetadata;
const schema = schemaJson as ValidationSchema;
const api: EngineApi = { send: sendText };
const PATH = '/settings/banks';

export default function BanksScreen() {
  return (
    <EngineProvider api={api}>
      <Routes>
        <Route index element={<BankList />} />
        <Route path="new" element={<BankForm />} />
        <Route path=":id" element={<BankForm />} />
      </Routes>
    </EngineProvider>
  );
}

function useTitle() {
  const { locale } = useLocaleSettings();
  return (row: FormValues) => `${String(row.code ?? '')} ${nameIn(row.nameI18n, locale)}`.trim();
}

function BankList() {
  const navigate = useNavigate();
  const { can, writable } = useShell();
  const { t } = useText();
  const title = useTitle();
  return (
    <ListPage metadata={metadata} columns={['code', 'nameI18n', 'countryCode', 'swiftCode', 'ibanPrefix', 'isActive']} canCreate={writable && can('ref.banks.create')} canShare={can('cfg.saved_views.share')} canExport={can('itg.exports.run')}
      description={writable && (can('ref.banks.create') || can('ref.banks.update')) ? t('co.bank.description') : `${t('co.bank.description')} ${t('co.bank.readOnly')}`} onCreate={() => { void navigate(`${PATH}/new`); }} onOpen={(row: Row) => { void navigate(`${PATH}/${row.id}`); }} rowLabel={title} />
  );
}

function BankForm() {
  const { id } = useParams();
  const navigate = useNavigate();
  const toast = useToast();
  const { t } = useText();
  const { can, writable } = useShell();
  const title = useTitle();
  return (
    <FormPage metadata={metadata} schema={schema} id={id ?? null} fields={['code', 'nameI18n', 'countryCode', 'swiftCode', 'ibanPrefix', 'isActive']} defaults={{ isActive: true, nameI18n: {} }}
      canCreate={writable && can('ref.banks.create')} canUpdate={writable && can('ref.banks.update')} canDelete={false} canHistory={can('aud.history.view')} recordTitle={title}
      help={{ code: t('co.bank.help.code'), countryCode: t('co.bank.help.country'), swiftCode: t('co.bank.help.swift'), ibanPrefix: t('co.bank.help.iban'), isActive: t('co.bank.help.active') }}
      onSaved={(row, created, how) => { toast.success(t('co.bank.saved', { bank: title(row) })); if (how === 'form') void navigate(created ? `${PATH}/${row.id}` : PATH, { replace: created }); }}
      onDeleted={() => { void navigate(PATH); }} onCancel={() => { void navigate(PATH); }} />
  );
}
