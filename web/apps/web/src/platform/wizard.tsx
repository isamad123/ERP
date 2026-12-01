// The provisioning wizard (slice S1.17b Build item 7; FR-ADM-PLT-02, ruling Q6): details, cluster, edition and its signed entitlement, domain, first administrator, then the
// run with its steps, the smoke test and, when a step fails, which one and a "retry" (the same call: the provisioner resumes under its lock). The first administrator's
// invitation goes to that person's e-mail; nobody in the console sees the link. The issuer signs the entitlement offline (the platform never holds the private key).
import { useEffect, useRef, useState } from 'react';
import { useNavigate } from 'react-router';
import { useMutation, useQuery } from '@tanstack/react-query';
import { Banner, Button, CopyButton, EmptyState, ErrorPanel, PageHeader, ScrollRegion, SelectField, Skeleton, StatusChip, Tabs, TextAreaField, TextField } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { customersApi, type OperationState } from './api';
import { EMPTY_WIZARD, hostsOf, provisionBody, SIZE_PROFILES, stepProblems, WIZARD_STEPS, type WizardDraft, type WizardStep } from './customers-model';
import { useProblem } from './sign-in';
import './customers-messages';


export default function WizardPage() {
  const { t } = useText();
  const problem = useProblem();
  useEffect(() => { document.title = `${t('pcc.wizard.title')} – ${t('pc.product')}`; }, [t]);
  const heading = useRef<HTMLHeadingElement>(null);
  const [draft, setDraft] = useState<WizardDraft>(EMPTY_WIZARD);
  const [step, setStep] = useState<WizardStep>('details');
  const [shown, setShown] = useState<Set<WizardStep>>(new Set());
  const [run, setRun] = useState<OperationState | null>(null);
  const set = (key: keyof WizardDraft, value: string) => setDraft({ ...draft, [key]: value });
  const problems = stepProblems(step, draft);
  const index = WIZARD_STEPS.indexOf(step);
  const err = (field: string) => (shown.has(step) && problems.includes(field) ? t(`pcc.wizard.err.${field}` as MessageKey) : undefined);
  const clusters = useQuery({ queryKey: ['platform', 'clusters'], queryFn: ({ signal }) => customersApi.clusters(signal) });
  const drafts = useQuery({ queryKey: ['platform', 'edition-drafts', draft.code], queryFn: ({ signal }) => customersApi.editionDrafts(draft.code, signal), enabled: step === 'edition' });
  const start = useMutation({ mutationFn: () => customersApi.provision(provisionBody(draft)), onSuccess: (state) => setRun(state) });
  useEffect(() => { heading.current?.focus(); }, [step, run?.status]);

  // While a run goes on its progress is read every 1.5 seconds; a finished run (or a failed one) stops the polling.
  const running = run?.status === 'running';
  useEffect(() => {
    if (!running || !run) return undefined;
    const timer = window.setInterval(() => { void customersApi.provisioning(run.code).then(setRun, () => undefined); }, 1500);
    return () => window.clearInterval(timer);
  }, [running, run]);

  const next = () => {
    if (problems.length > 0) { setShown(new Set(shown).add(step)); return; }
    if (step === 'review') { start.mutate(); return; }
    setStep(WIZARD_STEPS[index + 1] ?? step);
  };

  if (run) return <RunView run={run} retry={() => start.mutate()} retrying={start.isPending} error={start.isError ? problem(start.error) : null} />;
  const cluster = clusters.data?.find((c) => c.name === draft.cluster);
  return (
    <div className="erp-page erp-stack">
      <PageHeader title={t('pcc.wizard.title')} description={t('pcc.wizard.description')} breadcrumbs={[{ label: t('pcc.customers.title'), href: '/customers' }, { label: t('pcc.wizard.title') }]} />
      <nav aria-label={t('pcc.wizard.steps')}>
        <ol className="erp-console-steps">
          {WIZARD_STEPS.map((s, i) => <li key={s} aria-current={s === step ? 'step' : undefined} className={s === step ? 'erp-console-step-current' : undefined}>{t(`pcc.wizard.step.${s}` as MessageKey)}{i < index ? ` ✓` : ''}</li>)}
        </ol>
      </nav>
      <h2 ref={heading} tabIndex={-1}>{t(`pcc.wizard.step.${step}` as MessageKey)}</h2>
      {start.isError && <Banner tone="danger">{problem(start.error)}</Banner>}
      {step === 'details' && (
        <div className="erp-stack">
          <TextField label={t('pcc.wizard.code')} help={t('pcc.wizard.codeHelp')} value={draft.code} onChange={(v) => set('code', v.toLowerCase())} error={err('code')} isRequired isCode maxLength={30} />
          <TextField label={t('pcc.wizard.name')} value={draft.name} onChange={(v) => set('name', v)} error={err('name')} isRequired maxLength={200} />
          <TextField label={t('pcc.wizard.legalName')} value={draft.legalName} onChange={(v) => set('legalName', v)} error={err('legalName')} isRequired maxLength={200} />
          <TextField label={t('pcc.wizard.country')} help={t('pcc.wizard.countryHelp')} value={draft.countryCode} onChange={(v) => set('countryCode', v)} error={err('countryCode')} isRequired isCode maxLength={2} />
          <TextField label={t('pcc.wizard.currency')} help={t('pcc.wizard.currencyHelp')} value={draft.currencyCode} onChange={(v) => set('currencyCode', v)} error={err('currencyCode')} isRequired isCode maxLength={3} />
          <SelectField label={t('pcc.wizard.size')} value={draft.sizeProfile} onChange={(v) => set('sizeProfile', v)} options={SIZE_PROFILES.map((p) => ({ id: p, label: t(`pcc.size.${p}` as MessageKey) }))} />
        </div>
      )}
      {step === 'cluster' && (
        clusters.isPending ? <Skeleton lines={3} /> : clusters.isError ? <ErrorPanel message={t('pcc.wizard.clustersError')} action={<Button variant="primary" onPress={() => { void clusters.refetch(); }}>{t('pcc.retry')}</Button>} />
          : (clusters.data ?? []).length === 0 ? <EmptyState title={t('pcc.wizard.noClusters')} /> : (
            <div className="erp-stack">
              <SelectField label={t('pcc.wizard.cluster')} value={draft.cluster || null} isRequired error={err('cluster')}
                onChange={(v) => setDraft({ ...draft, cluster: v, regionCode: clusters.data?.find((c) => c.name === v)?.region ?? '' })}
                options={(clusters.data ?? []).map((c) => ({ id: c.name, label: `${c.name} (${c.region}, ${c.databases}/${c.maxDatabases})`, isDisabled: c.status !== 'active' }))} />
              {cluster && <p className="erp-muted">{t('pcc.wizard.clusterRegion', { region: cluster.region })}</p>}
            </div>
          )
      )}
      {step === 'edition' && (
        <div className="erp-stack">
          <p>{t('pcc.wizard.editionHelp')}</p>
          {drafts.isPending ? <Skeleton lines={4} /> : drafts.isError ? <ErrorPanel message={t('pcc.wizard.draftsError')} action={<Button variant="primary" onPress={() => { void drafts.refetch(); }}>{t('pcc.retry')}</Button>} /> : (
            <Tabs label={t('pcc.wizard.editions')} tabs={(drafts.data ?? []).map((e) => {
              const text = JSON.stringify(e.payload, null, 2);
              return {
                id: e.edition, title: t(`pcc.edition.${e.edition}` as MessageKey),
                content: (
                  <div className="erp-stack">
                    <ScrollRegion label={t('pcc.wizard.payloadLabel', { edition: t(`pcc.edition.${e.edition}` as MessageKey) })}><pre className="erp-code erp-console-json">{text}</pre></ScrollRegion>
                    <CopyButton text={text} label={t('pcc.wizard.copyPayload')} />
                  </div>
                ),
              };
            })} />
          )}
        </div>
      )}
      {step === 'domain' && (
        <TextAreaField label={t('pcc.wizard.hosts')} help={t('pcc.wizard.hostsHelp')} value={draft.hosts} onChange={(v) => set('hosts', v)} error={err('hosts')} isRequired />
      )}
      {step === 'admin' && (
        <div className="erp-stack">
          <p>{t('pcc.wizard.adminHelp')}</p>
          <TextField label={t('pcc.wizard.adminEmail')} type="email" value={draft.adminEmail} onChange={(v) => set('adminEmail', v)} error={err('adminEmail')} isRequired />
          <TextField label={t('pcc.wizard.adminName')} value={draft.adminName} onChange={(v) => set('adminName', v)} error={err('adminName')} isRequired maxLength={200} />
        </div>
      )}
      {step === 'review' && (
        <div className="erp-stack">
          <dl className="erp-console-facts">
            <div><dt>{t('pcc.wizard.code')}</dt><dd><bdi className="erp-code">{draft.code}</bdi></dd></div>
            <div><dt>{t('pcc.wizard.name')}</dt><dd><bdi>{draft.name}</bdi></dd></div>
            <div><dt>{t('pcc.wizard.cluster')}</dt><dd><bdi className="erp-code">{draft.cluster}</bdi></dd></div>
            <div><dt>{t('pcc.wizard.hosts')}</dt><dd><bdi className="erp-code">{hostsOf(draft.hosts).join(', ')}</bdi></dd></div>
            <div><dt>{t('pcc.wizard.adminEmail')}</dt><dd><bdi>{draft.adminEmail}</bdi></dd></div>
          </dl>
          <TextAreaField label={t('pcc.wizard.signed')} help={t('pcc.wizard.signedHelp')} value={draft.signed} onChange={(v) => set('signed', v)} error={err('signed')} isRequired />
        </div>
      )}
      <div className="erp-console-filter-actions">
        <Button variant="secondary" isDisabled={index === 0} onPress={() => setStep(WIZARD_STEPS[index - 1] ?? step)}>{t('pcc.wizard.back')}</Button>
        <Button variant="primary" isPending={start.isPending} onPress={next}>{t(step === 'review' ? 'pcc.wizard.create' : 'pcc.wizard.next')}</Button>
      </div>
    </div>
  );
}

function RunView({ run, retry, retrying, error }: { run: OperationState; retry: () => void; retrying: boolean; error: string | null }) {
  const { t } = useText();
  const navigate = useNavigate();
  const ok = run.status === 'succeeded';
  return (
    <div className="erp-page erp-stack">
      <PageHeader title={t('pcc.wizard.runTitle', { code: run.code })} breadcrumbs={[{ label: t('pcc.customers.title'), href: '/customers' }, { label: t('pcc.wizard.title') }]} />
      <div role="status" aria-live="polite" className="erp-stack">
        <StatusChip status={run.status === 'running' ? 'pending' : ok ? 'approved' : 'rejected'} label={t(`pcc.op.${run.status}` as MessageKey)} />
        <ol className="erp-console-steps">
          {run.steps.map((s) => {
            const done = run.done.includes(s);
            return <li key={s} aria-current={run.current === s ? 'step' : undefined}>{t(`pcc.run.step.${s}` as MessageKey)}: {done ? t('pcc.run.done') : s === run.failedStep ? t('pcc.run.failedHere') : run.current === s ? t('pcc.run.working') : t('pcc.run.waiting')}</li>;
          })}
        </ol>
      </div>
      {run.status === 'failed' && (
        <Banner tone="danger" title={t('pcc.run.failedAt', { step: run.failedStep ? t(`pcc.run.step.${run.failedStep}` as MessageKey) : '' })}
          action={<Button variant="primary" isPending={retrying} onPress={retry}>{t('pcc.run.retry')}</Button>}>
          <bdi>{run.error}</bdi>
        </Banner>
      )}
      {error && <Banner tone="danger">{error}</Banner>}
      {ok && run.smoke && (
        <div className="erp-stack">
          <h2>{t('pcc.smoke.title')}</h2>
          <Banner tone={run.smoke.passed ? 'success' : 'warning'}>{t(run.smoke.passed ? 'pcc.smoke.passed' : 'pcc.smoke.failed')}</Banner>
          <ul>{run.smoke.checks.map((c) => <li key={c.name}><StatusChip status={c.passed ? 'approved' : 'rejected'} label={t(`pcc.smoke.check.${c.name}` as MessageKey)} /> {c.detail && <bdi className="erp-muted">{c.detail}</bdi>}</li>)}</ul>
          <div><Button variant="primary" onPress={() => { void navigate(`/customers/${run.code}`); }}>{t('pcc.run.open')}</Button></div>
        </div>
      )}
    </div>
  );
}
