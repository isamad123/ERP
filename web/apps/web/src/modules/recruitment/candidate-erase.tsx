// Erasing a candidate's data on request (slice S1.98; FR-HRM-REC-12, R-2965). It happens at once, nobody else is asked and nobody can bring it back, so it is confirmed on purpose: what goes and what stays, a tick, and
// the candidate's own e-mail address typed. The refusals (hired, an offer waiting, a file on legal hold, applications the person may not act for) are the server's, in its words.
import { useState } from 'react';
import { Banner, CheckboxField, TextAreaField, TextField, useToast } from '@erp/ui';
import { useText } from '@erp/i18n';
import { ApiProblem, CANCELLED } from '../../api/client';
import type { Candidate } from '../../api/recruitment';
import { offersApi } from '../../api/recruitment-offers';
import { ConfirmDialog } from '../admin/security-parts';

const GOES = ['contact', 'files', 'answers', 'words', 'signin', 'history'] as const;
const STAYS = ['steps', 'scores', 'consents'] as const;

export default function EraseCandidate({ candidate: c, name, onClose, onDone }: { candidate: Candidate; name: string; onClose: () => void; onDone: () => void }) {
  const { t, server } = useText();
  const toast = useToast();
  const [reason, setReason] = useState('');
  const [sure, setSure] = useState(false);
  const [typed, setTyped] = useState('');
  // The address says who it is without doubt; a role that does not see it types the name.
  const proof = (c.email ?? name).trim();
  const same = proof !== '' && typed.trim().toLowerCase() === proof.toLowerCase();
  /** No answer, or one that says nothing, never means that nothing was done (R-2810). */
  const problem = (e: unknown) => {
    if (e instanceof ApiProblem && e.key === CANCELLED) return t(CANCELLED);
    if (!(e instanceof ApiProblem) || e.status === 0 || e.status >= 500) return t('sec.erase.unsure');
    return server(Object.values(e.fieldErrors)[0]?.[0] ?? e.key) ?? t('sec.erase.refused');
  };
  return (
    <ConfirmDialog title={t('sec.erase.title', { name })} confirmLabel={t('sec.erase.confirm')} danger isDisabled={!sure || !same} onClose={onClose} problem={problem}
      onConfirm={async () => {
        try { await offersApi.erase(c.id, reason.trim()); } catch (e) { onDone(); throw e; }
        onDone();
        toast.success(t('sec.erase.done'));
      }}>
      <Banner tone="warning">{t('sec.erase.now')}</Banner>
      <section aria-labelledby="sec-erase-goes"><h3 id="sec-erase-goes" className="erp-h3">{t('sec.erase.goes')}</h3><ul>{GOES.map((x) => <li key={x}>{t(`sec.erase.goes.${x}`)}</li>)}</ul></section>
      <section aria-labelledby="sec-erase-stays"><h3 id="sec-erase-stays" className="erp-h3">{t('sec.erase.stays')}</h3><ul>{STAYS.map((x) => <li key={x}>{t(`sec.erase.stays.${x}`)}</li>)}</ul></section>
      {(c.applications ?? 0) > 0 && <p>{t('sec.erase.applications', { count: c.applications ?? 0 })}</p>}
      <TextAreaField label={t('sec.erase.reason')} help={t('sec.erase.reason.help')} value={reason} onChange={setReason} maxLength={500} />
      <CheckboxField label={t('sec.erase.sure', { name })} isSelected={sure} onChange={setSure} />
      <TextField label={t(c.email ? 'sec.erase.type.email' : 'sec.erase.type.name')} help={t('sec.erase.type.help', { proof })} value={typed} onChange={setTyped} autoComplete="off" isRequired />
    </ConfirmDialog>
  );
}
