// Placing one person beyond a budget (slice S1.96, FR-HRM-POS-02): record the exception, which goes for approval, and see the ones recorded. The server decides who may,
// and what a placement may use an approved one for.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { grades as gradeApi, strengthExceptions } from '@erp/generated/api/hrm';
import { Banner, Button, Dialog, EmptyState, ErrorPanel, ScrollRegion, Skeleton, StatusChip, TextAreaField, useToast, type Option, type Status } from '@erp/ui';
import { formatDate, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem, requestJson } from '../../api/client';
import { employeesApi } from '../../api/employees';
import { useShell } from '../../shell/context';
import { EmployeePicker, IsoDateField, nameOf, personName, useCompanyOptions } from './employee-pickers';
import { PositionPicker } from './position-picker';
import './positions-messages';
import { everyPage } from '../../api/every-page';
import { RecordPicker } from '../organization/org-record-picker';

const TONE: Record<string, Status> = { pending_approval: 'pending', approved: 'approved', rejected: 'rejected', cancelled: 'inactive', used: 'info' };
const NO_GRADE = '__none';

export default function StrengthExceptions({ companyId, positions }: { companyId: string; positions: boolean }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const [asking, setAsking] = useState(false);
  const units = useCompanyOptions('units', companyId);
  const list = useQuery({ queryKey: ['hrm', 'strength', 'exceptions', companyId], queryFn: () => everyPage((page) => strengthExceptions.list({ companyId, ...page })) });
  const ids = [...new Set((list.data ?? []).map((x) => x.employmentId))].sort();
  const people = useQuery({ queryKey: ['hrm', 'strength', 'exception-people', ids], enabled: ids.length > 0 && can('hrm.employments.read'), gcTime: 0, queryFn: async ({ signal }) => (await employeesApi.byIds(ids, signal)).items });
  const who = (id: string) => {
    const p = people.data?.find((x) => x.id === id);
    return p ? `${personName(p) || p.employeeNo} · ${p.employeeNo}` : t('pos.exc.someone');
  };
  const title = t('pos.exc.title');
  return (
    <section className="erp-stack" aria-labelledby="strength-exceptions">
      <h2 id="strength-exceptions" className="erp-h2">{title}</h2>
      {can('hrm.strength_exceptions.create') && <div><Button variant="secondary" isDisabled={!writable} onPress={() => setAsking(true)}>{t('pos.exc.new')}</Button></div>}
      {list.isPending && <Skeleton lines={3} />}
      {list.isError && <ErrorPanel message={list.error instanceof ApiProblem && list.error.status === 403 ? t('pos.denied') : t('pos.loadError')} />}
      {list.data && (list.data.length === 0 ? <EmptyState title={t('pos.exc.empty')}>{null}</EmptyState> : (
        <ScrollRegion className="erp-pos-scroll" label={title}>
          <table className="erp-table erp-pos-table" aria-label={title}>
            <thead><tr>
              <th scope="col">{t('pos.exc.person')}</th><th scope="col">{t('pos.unit')}</th><th scope="col">{t('pos.exc.date')}</th><th scope="col">{t('pos.exc.reason')}</th><th scope="col">{t('pos.positions.col.status')}</th>
            </tr></thead>
            <tbody>{list.data.map((x) => (
              <tr key={x.id}>
                <td><bdi>{who(x.employmentId)}</bdi></td><td><bdi>{units.options.find((u) => u.id === x.orgUnitId)?.label ?? ''}</bdi></td>
                <td>{formatDate(x.effectiveDate, lang, timeZone, numbers)}</td><td dir="auto">{x.reason}</td>
                <td><StatusChip status={TONE[x.status] ?? 'inactive'} label={t(`pos.exc.status.${x.status}` as MessageKey)} /></td>
              </tr>))}</tbody>
          </table>
        </ScrollRegion>))}
      {asking && <NewException companyId={companyId} positions={positions} onClose={() => setAsking(false)} />}
    </section>
  );
}

function NewException({ companyId, positions, onClose }: { companyId: string; positions: boolean; onClose: () => void }) {
  const { t, server } = useText();
  const { locale } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const toast = useToast();
  const client = useQueryClient();
  const units = useCompanyOptions('units', companyId);
  const gradeList = useQuery({ queryKey: ['hrm', 'strength', 'grades', companyId], queryFn: () => everyPage((page) => gradeApi.list({ companyId, sort: 'code', ...page })) });
  const [person, setPerson] = useState<Option | null>(null);
  const [unit, setUnit] = useState('');
  const [grade, setGrade] = useState(NO_GRADE);
  const [position, setPosition] = useState<string | null>(null);
  const [date, setDate] = useState('');
  const [reason, setReason] = useState('');
  const save = useMutation({
    mutationFn: () => requestJson<unknown>('POST', '/api/hrm/strength-exceptions', { body: {
      employmentId: person?.id, orgUnitId: unit, gradeId: grade === NO_GRADE ? null : grade, positionId: position, effectiveDate: date, reason: reason.trim(),
    } }),
    onSuccess: async () => { toast.success(t('pos.exc.sent')); await client.invalidateQueries({ queryKey: ['hrm', 'strength', 'exceptions', companyId] }); onClose(); },
  });
  const problem = save.error instanceof ApiProblem ? server(Object.values(save.error.fieldErrors)[0]?.[0] ?? save.error.key) : undefined;
  return (
    <Dialog title={t('pos.exc.new')} isOpen onOpenChange={(o) => { if (!o) onClose(); }} drawer
      actions={(close) => (<><Button variant="quiet" onPress={close}>{t('common.cancel')}</Button>
        <Button variant="primary" isPending={save.isPending} isDisabled={!person || !unit || !date || !reason.trim()} onPress={() => save.mutate()}>{t('pos.exc.send')}</Button></>)}>
      <div className="erp-stack">
        {save.isError && <Banner tone="danger">{problem ?? t('pos.loadError')}</Banner>}
        <EmployeePicker label={t('pos.exc.person')} mode="employment" value={person} onChange={setPerson} isRequired />
        <RecordPicker label={t('pos.unit')} isRequired options={units.options} value={unit || null} onChange={setUnit} />
        <RecordPicker emptyId={NO_GRADE} label={t('pos.grade')} options={[{ id: NO_GRADE, label: t('pos.exc.noGrade') }, ...(gradeList.data ?? []).map((g) => ({ id: g.id, label: nameOf(g.nameI18n, lang, g.code), detail: g.code }))]} value={grade} onChange={setGrade} />
        <IsoDateField label={t('pos.exc.date')} value={date} onChange={setDate} isRequired />
        {positions && date && <PositionPicker companyId={companyId} asOf={date} value={position} onChange={setPosition} />}
        <TextAreaField label={t('pos.exc.reason')} isRequired value={reason} onChange={setReason} maxLength={500} />
      </div>
    </Dialog>
  );
}
