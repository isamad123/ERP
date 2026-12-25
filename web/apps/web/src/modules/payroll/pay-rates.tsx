// The exchange rates of a pay period (slice S1.75b, R-2064; FR-HRM-PAY-37, FR-XM-32): the approved rate of each currency people of the pay group are paid in, what waits for approval and the
// earlier rates; and the request for a rate, which another person always approves in the approvals inbox. A reference rate is only offered, never chosen for the person.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { parseDate, type CalendarDate } from '@internationalized/date';
import { Banner, Button, DateField, Dialog, ErrorPanel, SelectField, Skeleton, StatusChip, TextField, useToast } from '@erp/ui';
import { formatDate, useLocaleSettings, useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { payApi, type PeriodRate, type PeriodRateCurrency, type PeriodRates } from '../../api/pay';
import { useShell } from '../../shell/context';
import { useRefusal } from './run-support';
import './pay-messages';
import './runs-messages';

export function PeriodRatesDialog({ periodId, group, onClose }: { periodId: string; group: string; onClose: () => void }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const refusal = useRefusal();
  const day = useDay();
  const [asking, setAsking] = useState<PeriodRateCurrency | null>(null);
  const rates = useQuery({ queryKey: ['hrm', 'pay', 'rates', periodId], queryFn: () => payApi.rates(periodId), refetchOnMount: 'always', retry: false });
  const d = rates.data;
  const mayAsk = writable && can('hrm.pay_period_rates.manage') && !!d && !d.closed;
  if (asking && d) return <AskDialog rates={d} currency={asking} onClose={() => setAsking(null)} />;
  return (
    <Dialog title={d ? t('pay.rate.title', { group, from: day(d.periodStart), to: day(d.periodEnd) }) : t('pay.rate.open')} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => <Button variant="secondary" onPress={close}>{t('common.close')}</Button>}>
      <div className="erp-stack">
        <p className="erp-muted">{t('pay.rate.intro')}</p>
        <Banner tone="info">{t('pay.rate.statutory')}</Banner>
        {rates.isPending && <Skeleton lines={3} />}
        {rates.isError && <ErrorPanel message={rates.error instanceof ApiProblem && rates.error.status === 403 ? refusal(rates.error) : t('pay.rate.loadError')} />}
        {d?.fixed && <Banner tone="info">{t('pay.rate.fixed')}</Banner>}
        {d && d.currencies.length === 0 && <p role="status">{t('pay.rate.none')}</p>}
        {d?.currencies.map((c) => (
          <section key={c.currencyCode} className="erp-stack" aria-label={c.currencyCode}>
            <h3><bdi>{c.currencyCode}</bdi></h3>
            {c.current ? <RateLine rate={c.current} from={c.currencyCode} to={d.currencyCode} />
              : <p><StatusChip status="blocked" label={t('pay.rate.missing', { currency: c.currencyCode })} /></p>}
            {c.pending && <Banner tone="info">{t('pay.rate.pending', { currency: c.currencyCode })}</Banner>}
            {c.history.length > 0 && (
              <details><summary>{t('pay.rate.earlier', { count: c.history.length })}</summary>
                <ul>{c.history.map((h) => <li key={h.id}><RateLine rate={h} from={c.currencyCode} to={d.currencyCode} /></li>)}</ul>
              </details>)}
            {mayAsk && !c.pending && !(c.current && d.fixed) && (
              <div className="erp-row"><Button onPress={() => setAsking(c)}>{c.current ? t('pay.rate.correct') : t('pay.rate.ask')}</Button></div>)}
          </section>))}
      </div>
    </Dialog>
  );
}

export function useDay() {
  const { locale, timeZone, numbers } = useLocaleSettings();
  return (d: string) => formatDate(`${d}T12:00:00Z`, locale === 'ur' ? 'ur' : 'en', timeZone, numbers);
}

function RateLine({ rate, from, to }: { rate: PeriodRate; from: string; to: string }) {
  const { t } = useText();
  const day = useDay();
  return (
    <p className="erp-stack">
      <bdi>{t('pay.rate.current', { from, to, rate: rate.rate, date: day(rate.rateDate) })}</bdi>
      <span className="erp-small erp-muted">{t('pay.rate.source', { source: rate.source ?? '' })}</span>
    </p>
  );
}

function AskDialog({ rates, currency, onClose }: { rates: PeriodRates; currency: PeriodRateCurrency; onClose: () => void }) {
  const { t, server } = useText();
  const toast = useToast();
  const client = useQueryClient();
  const refusal = useRefusal();
  const day = useDay();
  const from = currency.currencyCode;
  const references = useQuery({ queryKey: ['hrm', 'pay', 'reference-rates', rates.payPeriodId, from], queryFn: () => payApi.referenceRates(rates.payPeriodId, from), retry: false });
  const list = references.data?.items ?? [];
  const [how, setHow] = useState<string | null>(null);
  const [picked, setPicked] = useState<string | null>(null);
  const [rate, setRate] = useState('');
  const [date, setDate] = useState<CalendarDate | null>(null);
  const [source, setSource] = useState('');
  const [reason, setReason] = useState('');
  const fits = /^\d{1,9}(\.\d{1,10})?$/.test(rate.trim()) && /[1-9]/.test(rate);
  const ready = how === 'reference' ? picked !== null : how === 'manual' && fits && date !== null && source.trim() !== '';
  const send = useMutation({
    mutationFn: () => payApi.askRate(rates.payPeriodId, {
      fromCurrency: from, ...(reason.trim() ? { reason: reason.trim() } : {}),
      ...(how === 'reference' ? { referenceRateId: picked ?? '' } : { rate: rate.trim(), rateDate: date?.toString() ?? '', source: source.trim() }),
    }),
    onSuccess: async () => { await client.invalidateQueries({ queryKey: ['hrm', 'pay'] }); toast.success(t('pay.rate.sent', { currency: from })); onClose(); },
  });
  const field = (n: string) => (send.error instanceof ApiProblem ? send.error.fieldErrors[n]?.map((k) => server(k) ?? k).join(' ') ?? null : null);
  return (
    <Dialog title={currency.current ? t('pay.rate.correct') : t('pay.rate.ask')} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => <>
        <Button variant="secondary" onPress={close}>{t('common.cancel')}</Button>
        <Button variant="primary" isPending={send.isPending} isDisabled={!ready} onPress={() => send.mutate()}>{t('pay.rate.send')}</Button>
      </>}>
      <div className="erp-stack">
        <p>{t('pay.rate.currency')}: <bdi>{from}</bdi></p>
        <SelectField label={t('pay.rate.how')} isRequired value={how} onChange={setHow}
          options={[{ id: 'reference', label: t('pay.rate.how.reference') }, { id: 'manual', label: t('pay.rate.how.manual') }]} />
        {how === 'reference' && (references.isPending ? <Skeleton lines={1} /> : list.length === 0 ? <p role="status">{t('pay.rate.pick.none')}</p>
          : <SelectField label={t('pay.rate.pick')} isRequired value={picked} onChange={setPicked} error={field('referenceRateId')}
              options={list.map((r) => ({ id: r.id, label: `${r.rate} (${day(r.rateDate)})`, detail: r.type }))} />)}
        {how === 'manual' && <>
          <TextField label={t('pay.rate.value', { from, to: rates.currencyCode })} isRequired isCode maxLength={20} value={rate} onChange={setRate}
            error={field('rate') ?? (rate.trim() !== '' && !fits ? t('pay.rate.invalid') : null)} />
          <DateField label={t('pay.rate.date')} isRequired value={date} onChange={(v) => setDate(v ? parseDate(v.toString()) : null)} error={field('rateDate')} />
          <TextField label={t('pay.rate.sourceText')} help={t('pay.rate.sourceText.help')} isRequired maxLength={300} value={source} onChange={setSource} error={field('source')} />
        </>}
        <TextField label={t('pay.rate.reason')} maxLength={300} value={reason} onChange={setReason} />
        {send.isError && <Banner tone="danger">{refusal(send.error)}</Banner>}
      </div>
    </Dialog>
  );
}
