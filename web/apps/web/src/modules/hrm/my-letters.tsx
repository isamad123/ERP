// "Letters and policies to acknowledge" (slice S1.24b, ruling Q5; FR-HRM-DOC-05, DOC-07): the employee's own issued letters with the PDF and the button "I have read and accept" (recorded with
// the time, no signature, ruling Q9), and the letters the employee may ask for themselves (types marked "self-service, no approval" are made at once). Policy publications join this page (S1.24c, my-policies.tsx);
// S1.26 places it in the self-service home.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, EmptyState, ErrorPanel, PageHeader, SelectField, Skeleton, StatusChip, useToast, type Status } from '@erp/ui';
import { formatDate, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { lettersApi, type LetterEntry } from '../../api/letters';
import { useShell } from '../../shell/context';
import { LETTERS_KEY, openPdf, typeName, useRefusal } from './letters';
import { MyPolicies } from './my-policies';
import './letters-messages';

const TONE: Record<string, Status> = { issued: 'pending', acknowledged: 'approved' };
const MINE = [...LETTERS_KEY, 'mine'] as const;

export default function MyLettersScreen() {
  const { t } = useText();
  const { can, writable } = useShell();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const toast = useToast();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  useDocumentTitle(t('letters.my.title'));
  const [asking, setAsking] = useState('');
  const readsLetters = can('hrm.employee_letters.read');
  const list = useQuery({ queryKey: MINE, queryFn: ({ signal }) => lettersApi.list({ mine: true }, signal), enabled: readsLetters });
  const types = useQuery({ queryKey: ['hrm', 'letter-types'], queryFn: ({ signal }) => lettersApi.types(signal), enabled: can('hrm.letter_requests.create') });
  const accept = useMutation({
    mutationFn: (e: LetterEntry) => lettersApi.acknowledge(e.id, e.rowVersion),
    onSuccess: async () => { toast.success(t('letters.my.accepted')); await queryClient.invalidateQueries({ queryKey: LETTERS_KEY }); },
    onError: (e) => toast.error(refusal(e)),
  });
  const ask = useMutation({
    mutationFn: () => lettersApi.request({ letterType: asking, language: lang }),
    onSuccess: async (entry) => { toast.success(t(entry.status === 'issued' ? 'letters.my.made' : 'letters.my.routed')); setAsking(''); await queryClient.invalidateQueries({ queryKey: LETTERS_KEY }); },
    onError: (e) => toast.error(refusal(e)),
  });
  if (!can('hrm.employee_letters.read') && !can('hrm.policy_acknowledgements.create')) return <div className="erp-page"><PageHeader title={t('letters.my.title')} /><EmptyState title={t('letters.my.denied')} /></div>;
  const items = list.data?.items ?? [];
  const askable = (types.data ?? []).filter((x) => x.isActive && x.selfService);
  const date = (d: string | null) => (d ? formatDate(d, lang, timeZone, numbers) : '');
  return (
    <div className="erp-page">
      <PageHeader title={t('letters.my.title')} description={t('letters.my.description')} />
      <div className="erp-stack">
        {readsLetters && can('hrm.letter_requests.create') && askable.length > 0 && (
          <section className="erp-card erp-stack" aria-label={t('letters.my.ask')}>
            <SelectField label={t('letters.my.ask')} options={askable.map((x) => ({ id: x.code, label: typeName(x, lang) }))} value={asking} onChange={setAsking} />
            <div className="erp-row"><Button variant="secondary" isPending={ask.isPending} isDisabled={!writable || asking === ''} onPress={() => ask.mutate()}>{t('letters.my.askButton')}</Button></div>
          </section>)}
        {readsLetters && list.isPending && <Skeleton />}
        {readsLetters && list.isError && <ErrorPanel title={t('letters.loadError')} message={refusal(list.error)} />}
        {readsLetters && list.data && items.length === 0 && <EmptyState title={t('letters.my.empty')}>{t('letters.my.empty.body')}</EmptyState>}
        {readsLetters && items.map((e) => (
          <section key={e.id} className="erp-card erp-stack" aria-label={typeName({ label: e.typeLabel, code: e.letterType }, lang)}>
            <div className="erp-row erp-wrap">
              <strong>{typeName({ label: e.typeLabel, code: e.letterType }, lang)}</strong>
              <StatusChip status={TONE[e.status] ?? 'inactive'} label={t(`letters.my.status.${e.status}` as MessageKey)} />
            </div>
            {e.letterNo && <span><bdi>{e.letterNo}</bdi>{e.issuedAt ? <> · <bdi>{date(e.issuedAt)}</bdi></> : null}</span>}
            {e.status === 'acknowledged' && e.acknowledgedAt && <span>{t('letters.my.acceptedOn', { date: date(e.acknowledgedAt) })}</span>}
            {e.status === 'issued' && <Banner tone="info" title={t('letters.my.toAccept')}>{null}</Banner>}
            <div className="erp-row erp-wrap">
              <Button variant="quiet" onPress={() => { void openPdf(lettersApi.file(e.id)).catch((x: unknown) => toast.error(refusal(x))); }}>{t('letters.act.open')}</Button>
              {e.status === 'issued' && can('hrm.employee_letters.acknowledge') && <Button variant="primary" isDisabled={!writable || accept.isPending} onPress={() => accept.mutate(e)}>{t('letters.my.accept')}</Button>}
            </div>
          </section>))}
      <MyPolicies />
      </div>
    </div>
  );
}
