// A new privacy request (slice S1.89 part b; FR-ADM-SEC-06) at `/people/privacy/new`: choose the person, see where the product keeps data about them and what an erasure would do now, then ask for a copy or an erasure.
// Only what the server said it would accept is offered. An erasure names every kind of data that goes, ticks nothing beforehand and wants to be confirmed; it then waits for a second person.
import { useState } from 'react';
import { parseDate } from '@internationalized/date';
import { useNavigate } from 'react-router';
import { useMutation, useQuery } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, CheckboxField, ComboBoxField, DateField, EmptyState, Link, PageHeader, SelectField, Skeleton, TextAreaField, useToast, type Option } from '@erp/ui';
import { isolate, useText } from '@erp/i18n';
import { privacyApi, type Preview } from '../../api/privacy';
import { employeesApi } from '../../api/employees';
import { useShell } from '../../shell/context';
import { personName } from '../hr/employee-pickers';
import { BackLink, CONFIDENTIAL, PRIVACY_KEY, PRIVACY_PATH, PlanTable, PrivacyProblem, usePrivacyFormat, usePrivacyRefusal, useReadAgain } from './privacy-parts';

/** Employees of today and former ones, each person once (somebody with two employments is one person). */
async function findPeople(text: string, signal: AbortSignal): Promise<Option[]> {
  if (text.trim().length < 2) return [];
  const page = await employeesApi.list({ search: text.trim(), limit: 25 }, signal);
  const once = new Map(page.items.map((r) => [r.personId, r]));
  return [...once.values()].map((r) => ({ id: r.personId, label: personName(r) || r.employeeNo, detail: r.employeeNo }));
}

export default function PrivacyNew() {
  const { t } = useText();
  const { can } = useShell();
  const [person, setPerson] = useState<Option | null>(null);
  useDocumentTitle(t('prv.new'));
  const id = person?.id ?? '';
  const found = useQuery({ queryKey: [...PRIVACY_KEY, 'preview', id], queryFn: ({ signal }) => privacyApi.preview(id, [], signal), enabled: id !== '', ...CONFIDENTIAL });
  const heading = <PageHeader title={t('prv.new')} description={t('prv.new.description')} actions={<BackLink />} />;
  if (!can('hrm.privacy_requests.manage')) return <div className="erp-page">{heading}<EmptyState title={t('prv.denied')} /></div>;
  return (
    <div className="erp-page">
      {heading}
      <ComboBoxField label={t('prv.new.person')} help={t('prv.new.person.help')} isRequired search={findPeople} value={person} onChange={setPerson} />
      {found.isFetching && !found.data && <Skeleton lines={5} />}
      {found.isError && <PrivacyProblem error={found.error} retry={() => { void found.refetch(); }} />}
      {found.data && person && (<>
        <section className="erp-stack" aria-labelledby="prv-found">
          <h2 id="prv-found">{t('prv.found')}</h2>
          <p>{t('prv.found.help')}</p>
          <PlanTable items={found.data.items} label={t('prv.found')} />
        </section>
        <Ask key={person.id} found={found.data} who={[...new Set([person.label, person.detail])].filter(Boolean).join(' · ')} />
      </>)}
    </div>
  );
}

function Ask({ found, who }: { found: Preview; who: string }) {
  const { t } = useText();
  const f = usePrivacyFormat();
  const navigate = useNavigate();
  const toast = useToast();
  const refusal = usePrivacyRefusal();
  const readAgain = useReadAgain();
  const { writable } = useShell();
  const [kind, setKind] = useState<'access' | 'erasure' | null>(null);
  const [received, setReceived] = useState(found.today);
  const [reason, setReason] = useState('');
  const [language, setLanguage] = useState<string>(f.lang);
  const [chosen, setChosen] = useState<string[]>([]);
  const [sure, setSure] = useState(false);
  const goes = found.items.filter((i) => i.outcome === 'allowed');
  // The sign-in account and the personal values of the change log go with the identity, never by themselves.
  const together = goes.some((i) => i.category === 'identity') ? found.withIdentity.filter((c) => goes.some((i) => i.category === c)) : [];
  const choices = goes.filter((i) => !together.includes(i.category));
  const waiting = (k: string) => found.waiting.find((w) => w.kind === k);
  const send = useMutation({
    mutationFn: () => privacyApi.create({
      kind: kind ?? 'access', personId: found.personId, receivedOn: received, reason: reason.trim(), categories: kind === 'erasure' ? chosen : [], ...(kind === 'access' ? { language } : {}),
    }),
    gcTime: 0,
    onSuccess: (r) => { toast.success(t('prv.sent')); void navigate(`${PRIVACY_PATH}/${r.id}`, { replace: true }); },
    onError: (e) => readAgain(e), // it may have been made all the same: the page then shows the request that is on its way
  });
  const pick = (k: 'access' | 'erasure') => { setKind(k); setSure(false); setChosen([]); send.reset(); };
  const ready = kind !== null && reason.trim() !== '' && received !== '' && received <= found.today && (kind === 'access' || (chosen.length > 0 && sure));
  const already = (k: 'access' | 'erasure') => { const w = waiting(k); return w && <p>{t('prv.already')} <Link href={`${PRIVACY_PATH}/${w.id}`}><bdi>{w.requestNo}</bdi></Link></p>; };
  return (
    <section className="erp-stack" aria-labelledby="prv-ask">
      <h2 id="prv-ask">{t('prv.ask')}</h2>
      <div className="erp-case-grid">
        <div className="erp-card erp-case-card">
          <h3>{t('prv.kind.access')}</h3>
          <p>{t('prv.access.what')}</p>
          {waiting('access') ? already('access') : !found.hasUser ? <p>{t('prv.access.noUser')}</p>
            : <div className="erp-row"><Button variant={kind === 'access' ? 'primary' : 'secondary'} aria-expanded={kind === 'access'} isDisabled={!writable} onPress={() => pick('access')}>{t('prv.access.choose')}</Button></div>}
        </div>
        <div className="erp-card erp-case-card">
          <h3>{t('prv.kind.erasure')}</h3>
          <p>{t('prv.erasure.what')}</p>
          {waiting('erasure') ? already('erasure') : choices.length === 0 ? <p>{t('prv.erasure.none')}</p>
            : <div className="erp-row"><Button variant={kind === 'erasure' ? 'primary' : 'secondary'} aria-expanded={kind === 'erasure'} isDisabled={!writable} onPress={() => pick('erasure')}>{t('prv.erasure.choose')}</Button></div>}
        </div>
      </div>
      {kind && !waiting(kind) && (
        <form className="erp-stack" aria-label={t(`prv.kind.${kind}`)} onSubmit={(e) => { e.preventDefault(); if (ready && !send.isPending) send.mutate(); }}>
          <DateField label={t('prv.received')} help={t('prv.received.help')} isRequired value={received ? parseDate(received) : null} onChange={(v) => setReceived(v ? v.toString() : '')}
            error={received > found.today ? t('prv.received.future') : null} />
          <TextAreaField label={t('prv.reason')} help={t('prv.reason.help')} isRequired maxLength={1000} value={reason} onChange={setReason} />
          {kind === 'access' && <SelectField label={t('prv.language')} value={language} onChange={setLanguage} options={[{ id: 'en', label: t('prv.language.en') }, { id: 'ur', label: t('prv.language.ur') }]} />}
          {kind === 'erasure' && (<>
            <div className="erp-stack" role="group" aria-labelledby="prv-what">
              <h3 id="prv-what">{t('prv.erasure.which')}</h3>
              {choices.map((i) => (
                <CheckboxField key={i.category} label={f.category(i.category)} isSelected={chosen.includes(i.category)}
                  help={[t(i.action === 'anonymise' ? 'prv.fate.anonymise' : 'prv.fate.erase'), t('prv.records', { count: i.records ?? 0 }), ...(i.category === 'identity' && together.length > 0 ? [t('prv.erasure.together', { data: together.map(f.category).join('; ') })] : [])].join(' · ')}
                  onChange={(on) => { setSure(false); setChosen(on ? [...chosen, i.category] : chosen.filter((c) => c !== i.category)); }} />))}
            </div>
            <Banner tone="warning" title={t('prv.erasure.final')}>{t('prv.erasure.night')}</Banner>
            <p><strong>{t('prv.about', { who: isolate(who) })}</strong></p>
            <CheckboxField label={t('prv.erasure.sure')} isSelected={sure} isDisabled={chosen.length === 0} onChange={setSure} />
          </>)}
          <p className="erp-muted">{t('prv.second')}</p>
          <div className="erp-row"><Button type="submit" variant={kind === 'erasure' ? 'danger' : 'primary'} isDisabled={!ready || !writable} isPending={send.isPending}>{t(`prv.${kind}.send`)}</Button></div>
        </form>)}
      {send.isError && <Banner tone="danger">{refusal(send.error, true)}</Banner>}
    </section>
  );
}
