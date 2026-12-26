// The installation's own part of the licence page, on premises only (S1.74d3; FR-KRN-ENT-08, FR-ADM-PLT-12, R-1257, R-1514): a new signed licence file without reinstalling, also while the licence is
// read-only or locked, and the diagnostic bundle for the vendor's support. The server checks the signature; a vendor-hosted installation refuses both.
import { useRef, useState } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { Banner, Button, useToast } from '@erp/ui';
import { useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { saveFile } from '../../api/exports';
import { opsApi, type LicenceUploaded } from '../../api/ops';
import { useShell } from '../../shell/context';
import { useFormats, useProblemText } from './ops-parts';

export default function LicenceFile() {
  const { t } = useText();
  const { can } = useShell();
  const f = useFormats();
  const toast = useToast();
  const client = useQueryClient();
  const problemText = useProblemText();
  const input = useRef<HTMLInputElement>(null);
  const [file, setFile] = useState<File | null>(null);
  const [busy, setBusy] = useState(false);
  const [failure, setFailure] = useState<{ text: string; detail: string | null } | null>(null);
  const [done, setDone] = useState<LicenceUploaded | null>(null);
  const run = async (work: () => Promise<void>) => {
    setBusy(true);
    setFailure(null);
    setDone(null);
    try { await work(); } catch (error) {
      // The server's text says "the details below say why": they are its own words about the signed file, in English.
      setFailure({ text: problemText(error), detail: error instanceof ApiProblem && error.key === 'errors.licence.upload_refused' ? error.detail : null });
    } finally { setBusy(false); }
  };
  const upload = () => run(async () => {
    if (!file) return;
    const answer = await opsApi.uploadLicence(file);
    setDone(answer);
    setFile(null);
    if (input.current) input.current.value = '';
    await client.invalidateQueries({ queryKey: ['lic'] });
    await client.invalidateQueries({ queryKey: ['kernel'] }); // the menu and the state banner follow the new licence
  });
  return (
    <section className="erp-stack" aria-labelledby="lic-file">
      <h2 id="lic-file" className="erp-h3">{t('lic.file')}</h2>
      {failure && <Banner tone="danger">{failure.text}{failure.detail && <p><bdi dir="ltr" lang="en">{failure.detail}</bdi></p>}</Banner>}
      {done && <Banner tone="success">{t(done.status === 'scheduled' ? 'lic.file.scheduled' : 'lic.file.done', { version: done.version, date: f.day(done.effectiveFrom) })}{done.modulesInstalled.length > 0 && <> {t('lic.file.modules')} <bdi>{done.modulesInstalled.join(', ')}</bdi></>}</Banner>}
      {can('cfg.licence.upload') && (
        <>
          <label className="erp-label" htmlFor="licence-file">{t('lic.file.label')}</label>
          <input ref={input} id="licence-file" type="file" onChange={(e) => setFile(e.target.files?.[0] ?? null)} />
          <p className="erp-small erp-muted">{t('lic.file.help')}</p>
          <div><Button variant="primary" isPending={busy} isDisabled={!file} onPress={() => { void upload(); }}>{t('lic.file.send')}</Button></div>
        </>
      )}
      {can('cfg.diagnostics.export') && (
        <>
          <p>{t('lic.diagnostics.body')}</p>
          <div><Button variant="secondary" isDisabled={busy} onPress={() => { void run(async () => { await saveFile('/api/cfg/diagnostics'); toast.success(t('lic.diagnostics.done')); }); }}>{t('lic.diagnostics')}</Button></div>
        </>
      )}
    </section>
  );
}
