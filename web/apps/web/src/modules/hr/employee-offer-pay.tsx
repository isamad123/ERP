// The salary structure of a hire from an offer, chosen by its name (G15, R-3466, R-3528; FR-HRM-REC-11): HR hires, a payroll manager approves the pay. A structure the offer does not fit into says why,
// and when none fits the page says who can help. Used by the hire page and, after a refused request, from the offer.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, Dialog, ErrorPanel, SelectField, Skeleton } from '@erp/ui';
import { useLocaleSettings, useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { offerHireApi, type StructureChoice } from '../../api/employee-offer';
import { nameOf } from './employee-pickers';
import './employees-messages';

export function OfferStructureField({ structures, value, onChange, error }: { structures: StructureChoice[]; value: string; onChange: (id: string) => void; error?: string | null }) {
  const { t, server } = useText();
  const { locale } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const fit = structures.filter((s) => !s.problem);
  const others = structures.filter((s) => s.problem);
  return (
    <div className="erp-stack">
      <p>{t('emp.offer.pay.intro')}</p>
      {fit.length === 0
        ? <Banner tone="warning" title={t(structures.length === 0 ? 'emp.offer.pay.noStructures' : 'emp.offer.pay.noneFits')}>{t('emp.offer.pay.help')}</Banner>
        : <SelectField label={t('emp.field.structure')} isRequired options={fit.map((s) => ({ id: s.id, label: nameOf(s.name, lang, s.code), detail: s.code }))} value={value} onChange={onChange} error={error ?? null} />}
      {others.length > 0 && (
        <details>
          <summary>{t('emp.offer.pay.others')}</summary>
          <ul>{others.map((s) => <li key={s.id}><bdi>{nameOf(s.name, lang, s.code)}</bdi>: {server(s.problem ?? '')}</li>)}</ul>
        </details>
      )}
    </div>
  );
}

/** Asks payroll for the pay again, with the same or another structure. */
export default function AskPayAgain({ offerId, onClose }: { offerId: string; onClose: () => void }) {
  const { t, server } = useText();
  const client = useQueryClient();
  const prefill = useQuery({ queryKey: ['hrm', 'offer-hire', offerId], queryFn: ({ signal }) => offerHireApi.prefill(offerId, signal), gcTime: 0 });
  const [structure, setStructure] = useState('');
  const ask = useMutation({
    mutationFn: () => offerHireApi.askPay(offerId, { hire: null, structureId: structure, reasonCode: null, rowVersion: prefill.data?.rowVersion ?? 0 }),
    onSuccess: async () => { await client.invalidateQueries({ queryKey: ['hrm', 'recruitment'] }); onClose(); },
  });
  const failed = ask.error instanceof ApiProblem ? server(Object.values(ask.error.fieldErrors)[0]?.[0] ?? ask.error.key) : null;
  return (
    <Dialog title={t('emp.offer.askAgain')} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={() => <Button variant="primary" isPending={ask.isPending} isDisabled={structure === ''} onPress={() => ask.mutate()}>{t('emp.offer.ask')}</Button>}>
      {prefill.isPending && <Skeleton lines={3} />}
      {prefill.isError && <ErrorPanel message={t('emp.error.load')} />}
      {prefill.data && <OfferStructureField structures={prefill.data.pay?.structures ?? []} value={structure} onChange={setStructure} />}
      {ask.isError && <Banner tone="danger">{failed ?? t('emp.error.generic')}</Banner>}
    </Dialog>
  );
}
