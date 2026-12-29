// The "Certifications" tab (slice S1.50b; FR-HRM-LND-06): certificates with state badges, days left, the expiry date and the renewal course, filtered by state and unit.
import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { Button, EmptyState, ErrorPanel, SelectField, Skeleton } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { trainingApi } from '../../api/training';
import { isForbidden, useLearningRefusal } from './learning-parts';
import { CERT_FILTERS } from './training-model';
import { CertificationTable, useUnitOptions } from './training-parts';
import './learning.css';
import './training-messages';
import { RecordPicker } from '../organization/org-record-picker';

export function CertificationsTab() {
  const { t } = useText();
  const refusal = useLearningRefusal();
  const [state, setState] = useState('');
  const [unitId, setUnitId] = useState('');
  const units = useUnitOptions();
  const list = useQuery({
    queryKey: ['hrm', 'training', 'certifications', state, unitId],
    queryFn: ({ signal }) => trainingApi.certifications({ ...(state ? { state } : {}), ...(unitId ? { unitId } : {}) }, signal),
    placeholderData: (p) => p,
  });
  return (
    <div className="erp-stack">
      <div className="erp-lrn-fields">
        <SelectField label={t('trn.filter.state')} value={state} onChange={setState} options={CERT_FILTERS.map((s) => ({ id: s, label: s ? t(`trn.state.${s}` as MessageKey) : t('trn.filter.all') }))} />
        <RecordPicker label={t('trn.filter.unit')} emptyId="" value={unitId} onChange={setUnitId} options={units} />
      </div>
      {list.isPending && <Skeleton lines={6} />}
      {list.isError && <ErrorPanel title={t('trn.certs.error')} message={isForbidden(list.error) ? t('trn.denied.body') : refusal(list.error)} action={<Button onPress={() => { void list.refetch(); }}>{t('trn.retry')}</Button>} />}
      {list.data && list.data.certifications.length === 0 && <EmptyState title={t('trn.certs.empty')}>{t('trn.certs.empty.body')}</EmptyState>}
      {list.data && list.data.certifications.length > 0 && <CertificationTable items={list.data.certifications} label={t('trn.certs.title')} showPerson />}
    </div>
  );
}
