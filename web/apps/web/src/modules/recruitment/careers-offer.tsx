// The candidate's offer page (slice S1.66c; FR-HRM-REC-10; D-02): opened from the single-use link in the e-mail, it shows who the offer is for, asks for a one-time code sent to
// the candidate's own address, shows the terms and the amounts only once the code is entered (S1.66d, review S1.66c L3), and records the answer: "accept" needs the typed word of consent, "decline" may give a reason. Nothing here sends a customer, company or user id, the
// code is never kept in the browser's storage, and an acceptance says plainly that it is not a qualified electronic signature (R-1171).
import { useState } from 'react';
import { useParams } from 'react-router';
import { useMutation, useQuery } from '@tanstack/react-query';
import { Banner, Button, EmptyState, OneTimeCodeField, Skeleton, TextAreaField, TextField, ScrollRegion } from '@erp/ui';
import { formatDate, useLocaleSettings, useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { careersApi } from '../../api/careers';
import { CareersFrame, Isolated, useLang, useProblem } from './careers';
import './recruitment-messages';
import './recruitment-offers-messages';

export function CareersOfferPage() {
  return <Isolated><CareersOfferPageBody /></Isolated>;
}

function CareersOfferPageBody() {
  const { token = '' } = useParams();
  const { t } = useText();
  const lang = useLang();
  const problem = useProblem();
  const { timeZone, numbers } = useLocaleSettings();
  const offer = useQuery({ queryKey: ['careers', 'offer', token, lang], queryFn: ({ signal }) => careersApi.offer(token, lang, signal), retry: false });
  const [website, setWebsite] = useState('');
  const [asked, setAsked] = useState(false);
  const [code, setCode] = useState('');
  const [words, setWords] = useState('');
  const [reason, setReason] = useState('');
  const [declining, setDeclining] = useState(false);
  const read = useMutation({ mutationFn: () => careersApi.offerRead(token, code, website, lang) });
  const ask = useMutation({ mutationFn: () => careersApi.offerCode(token, website, lang), onSuccess: () => setAsked(true) });
  const decide = useMutation({ mutationFn: (decision: 'accept' | 'decline') => careersApi.offerDecide(token, { decision, code, reason: reason.trim() || undefined, consent: decision === 'accept' ? words : undefined, website }, lang) });

  const gone = offer.isError && offer.error instanceof ApiProblem && (offer.error.status === 404 || offer.error.status === 410);
  if (offer.isPending) return <CareersFrame title={t('cof.title')}><Skeleton lines={4} /></CareersFrame>;
  if (offer.isError) return <CareersFrame title={t('cof.title')}><EmptyState title={gone ? t('cof.gone.title') : t('car.err.generic')}>{gone ? t('cof.gone.text') : null}</EmptyState></CareersFrame>;
  if (decide.isSuccess) {
    return (
      <CareersFrame title={t('cof.title')}>
        <Banner tone="success" title={decide.variables === 'accept' ? t('cof.done.accepted') : t('cof.done.declined')}>
          <p>{t('cof.done.text', { date: formatDate(decide.data.respondedAt, lang, timeZone, numbers) })}</p>
          {decide.data.documentSha256 && <p className="erp-muted">{t('cof.done.hash', { hash: decide.data.documentSha256 })}</p>}
        </Banner>
      </CareersFrame>
    );
  }

  const o = offer.data;
  const day = (v: string) => formatDate(v, lang, timeZone, numbers);
  return (
    <CareersFrame title={t('cof.title')}>
      <div className="erp-stack">
        <p>{t('cof.hello', { name: o.firstName, title: o.postingTitle })}</p>
        <dl className="erp-careers-grid">
          <div><dt>{t('cof.role')}</dt><dd>{o.jobTitle}</dd></div>
          <div><dt>{t('cof.start')}</dt><dd>{day(o.startDate)}</dd></div>
          <div><dt>{t('cof.until')}</dt><dd>{day(o.expiresOn)}</dd></div>
        </dl>
        {read.data && read.data.lines.length > 0 && (
          <ScrollRegion label={t('cof.lines')}>
            <table className="erp-table erp-run-table">
              <caption>{t('cof.lines')}</caption>
              <thead><tr><th scope="col">{t('cof.component')}</th><th scope="col">{t('cof.amount')}</th></tr></thead>
              <tbody>{read.data.lines.map((l) => <tr key={l.componentCode}><td>{l.name ?? l.componentCode}</td><td>{l.amount} {l.currencyCode}</td></tr>)}</tbody>
            </table>
          </ScrollRegion>
        )}
        {read.data?.terms && <section aria-labelledby="terms-title"><h2 id="terms-title">{t('cof.terms')}</h2><p className="erp-careers-terms">{read.data.terms}</p></section>}
        <Banner tone="info">{t('cof.notQualified')}</Banner>
        <div className="erp-careers-trap" aria-hidden="true">
          <label htmlFor="offer-website">{t('car.trap')}</label>
          <input id="offer-website" tabIndex={-1} autoComplete="off" value={website} onChange={(e) => setWebsite(e.currentTarget.value)} />
        </div>
        {!asked ? (
          <div><Button variant="primary" isPending={ask.isPending} onPress={() => ask.mutate()}>{t('cof.sendCode')}</Button></div>
        ) : (
          <div className="erp-stack">
            <p role="status">{t('cof.codeSent')}</p>
            <OneTimeCodeField label={t('car.code')} value={code} onChange={setCode} />
            {!read.isSuccess ? (
              <div className="erp-stack">
                <p className="erp-muted">{t('cof.behindCode')}</p>
                <div><Button variant="primary" isPending={read.isPending} isDisabled={code.length !== 6} onPress={() => read.mutate()}>{t('cof.show')}</Button></div>
              </div>
            ) : !declining ? (
              <>
                <TextField label={t('cof.words')} help={t('cof.wordsHelp')} value={words} onChange={setWords} autoComplete="off" />
                <div className="erp-careers-actions">
                  <Button variant="primary" isPending={decide.isPending} isDisabled={code.length !== 6 || words.trim().length === 0} onPress={() => decide.mutate('accept')}>{t('cof.accept')}</Button>
                  <Button variant="secondary" onPress={() => setDeclining(true)}>{t('cof.decline')}</Button>
                </div>
              </>
            ) : (
              <>
                <TextAreaField label={t('cof.reason')} value={reason} onChange={setReason} maxLength={1000} />
                <div className="erp-careers-actions erp-final-step">
                  <Button variant="danger" isPending={decide.isPending} isDisabled={code.length !== 6} onPress={() => decide.mutate('decline')}>{t('cof.declineConfirm')}</Button>
                  <Button variant="quiet" onPress={() => setDeclining(false)}>{t('cof.back')}</Button>
                </div>
              </>
            )}
          </div>
        )}
        {(ask.isError || read.isError || decide.isError) && <Banner tone="danger">{problem(ask.error ?? read.error ?? decide.error)}</Banner>}
      </div>
    </CareersFrame>
  );
}
