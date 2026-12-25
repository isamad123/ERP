// My tax declarations (slice S1.36b Build item 8; FR-HRM-PAY-19, FR-HRM-SSP-01, FR-XM-32): the employee declares the credits their tax rule allows for the current tax year, with proof files,
// and sends them for verification. Lines the verifier decided stay as decided (verified amount and reason shown); only pending lines change. The server decides the tax year, the kinds allowed
// and whether the declaration may be sent; this page shows its answer and never assumes. Someone else always verifies (the employee never decides their own declaration).
import { useRef, useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Paperclip, Plus, Trash2 } from 'lucide-react';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, EmptyState, ErrorPanel, IconButton, PageHeader, ScrollRegion, SelectField, Skeleton, TextField, useToast } from '@erp/ui';
import { useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { PROOF_ACCEPT, PROOF_OWNER, proofFilesApi } from '../../api/attendance-requests';
import { taxApi, type Declaration, type MyDeclarations } from '../../api/tax';
import { useShell } from '../../shell/context';
import { changed, checkDrafts, countOf, decidedLines, draftsOf, pendingLines, type LineDraft } from './tax-model';
import { MyCertificates } from './my-certificates';
import { FileList, StatusOf, UnitsOf, filesKey, isDenied, useAmount, useDates, useOwnerFiles, useTaxRefusal } from './tax-support';
import './tax-messages';
import './tax.css';

const KEY = ['hrm', 'tax', 'mine'];
const NO_EMPLOYMENT = 'errors.hrm.tax.no_employment';

export default function MyTaxPage() {
  const { t } = useText();
  useDocumentTitle(t('tax.my.title'));
  const mine = useQuery({ queryKey: KEY, queryFn: ({ signal }) => taxApi.mine(signal), retry: false });
  const header = <PageHeader title={t('tax.my.title')} description={t('tax.my.description')} />;
  if (mine.isPending) return <div className="erp-page">{header}<Skeleton lines={6} /><span className="erp-visually-hidden" role="status">{t('tax.loading')}</span></div>;
  if (mine.isError) {
    const none = mine.error instanceof ApiProblem && mine.error.key === NO_EMPLOYMENT;
    return (
      <div className="erp-page">
        {header}
        {none ? <Banner tone="info">{t('tax.my.noEmployment')}</Banner> : (
          <ErrorPanel message={isDenied(mine.error) ? t('tax.my.denied') : t('tax.my.error')} reference={mine.error instanceof ApiProblem ? mine.error.reference : null}
            action={isDenied(mine.error) ? undefined : <Button variant="secondary" onPress={() => { void mine.refetch(); }}>{t('tax.retry')}</Button>} />
        )}
      </div>
    );
  }
  const data = mine.data;
  const current = data.currentTaxYear === null ? null : data.declarations.find((d) => d.taxYear === data.currentTaxYear) ?? null;
  const earlier = data.declarations.filter((d) => d.taxYear !== data.currentTaxYear);
  return (
    <div className="erp-page erp-stack">
      {header}
      {data.currentTaxYear === null ? <Banner tone="info" title={t('tax.my.noRule.title')}>{t('tax.my.noRule')}</Banner> : (
        <CurrentYear key={`${current?.id ?? 'new'}-${current?.rowVersion ?? 0}-${current?.status ?? ''}`} data={data} year={data.currentTaxYear} declaration={current} />
      )}
      {earlier.length > 0 && <Earlier items={earlier} />}
      <MyCertificates />
    </div>
  );
}

function CurrentYear({ data, year, declaration }: { data: MyDeclarations; year: number; declaration: Declaration | null }) {
  const { t } = useText();
  const dates = useDates();
  const amount = useAmount();
  const toast = useToast();
  const queryClient = useQueryClient();
  const refusal = useTaxRefusal();
  const { writable } = useShell();
  const [drafts, setDrafts] = useState<LineDraft[]>(() => draftsOf(declaration?.lines ?? []));
  const [declarationId, setDeclarationId] = useState<string | null>(declaration?.id ?? null);
  const [problem, setProblem] = useState<string | null>(null);
  const [shown, setShown] = useState(false);
  const [added, setAdded] = useState(0);
  const waiting = declaration?.status === 'submitted';
  const editable = writable && !waiting;
  const kinds = data.creditKinds;
  const unitKinds = data.unitKinds ?? [];
  const invalid = checkDrafts(drafts, kinds, unitKinds);
  const dirty = changed(drafts, declaration?.lines ?? []);
  const saved = pendingLines(declaration?.lines ?? []);
  const decided = decidedLines(declaration?.lines ?? []);
  const files = useOwnerFiles(PROOF_OWNER.tax, declarationId);
  const refresh = () => queryClient.invalidateQueries({ queryKey: KEY });
  const body = () => drafts.map((d) => {
    const units = unitKinds.includes(d.kind) ? countOf(d.units) : null;
    return { ...(d.id ? { id: d.id } : {}), kind: d.kind, declaredAmount: d.amount.trim(), fileIds: d.fileIds, ...(units === null ? {} : { units }) };
  });

  const save = useMutation({
    mutationFn: () => taxApi.save(year, body(), data.employmentId),
    onSuccess: async () => { setProblem(null); setShown(false); toast.success(t('tax.my.saved')); await refresh(); },
    onError: (e) => setProblem(refusal(e)),
  });
  const submit = useMutation({
    mutationFn: () => taxApi.submit(year, data.employmentId),
    onSuccess: async () => { setProblem(null); toast.success(t('tax.my.submitted')); await refresh(); },
    onError: (e) => setProblem(refusal(e)),
  });
  // A file belongs to the saved declaration: the first upload saves an empty declaration to have one (nothing else is sent before the person saves).
  const upload = useMutation({
    mutationFn: async ({ key, chosen }: { key: string; chosen: File[] }) => {
      let id = declarationId;
      if (!id) {
        id = (await taxApi.save(year, [], data.employmentId)).id;
        setDeclarationId(id);
      }
      const ids: string[] = [];
      const lost: string[] = [];
      for (const file of chosen) {
        try { ids.push((await proofFilesApi.upload(PROOF_OWNER.tax, id, file)).id); } catch { lost.push(file.name); }
      }
      return { key, ids, lost, id };
    },
    onSuccess: async ({ key, ids, lost, id }) => {
      setDrafts((cur) => cur.map((d) => (d.key === key ? { ...d, fileIds: [...d.fileIds, ...ids] } : d)));
      setProblem(lost.length > 0 ? t('tax.files.failed', { names: lost.join(', ') }) : null);
      await queryClient.invalidateQueries({ queryKey: filesKey(PROOF_OWNER.tax, id) });
    },
    onError: (e) => setProblem(refusal(e)),
  });

  const patch = (key: string, change: Partial<LineDraft>) => setDrafts((cur) => cur.map((d) => (d.key === key ? { ...d, ...change } : d)));
  const addLine = () => { setAdded(added + 1); setDrafts((cur) => [...cur, { key: `new-${added}`, kind: kinds[0] ?? '', amount: '', fileIds: [], units: '' }]); };
  const trySave = () => { setShown(true); if (invalid.size === 0) save.mutate(); };
  const busy = save.isPending || submit.isPending || upload.isPending;
  const fileName = (id: string) => files.data?.find((f) => f.id === id)?.fileName ?? t('tax.files.unnamed');

  return (
    <section className="erp-stack" aria-labelledby="erp-tax-year">
      <div className="erp-row erp-wrap">
        <h2 id="erp-tax-year" className="erp-h3">{t('tax.my.year', { year: dates.year(year) })}</h2>
        {declaration ? <StatusOf status={declaration.status} /> : <span className="erp-muted">{t('tax.my.notStarted')}</span>}
      </div>
      {waiting && <Banner tone="info">{t('tax.my.waiting', { date: dates.at(declaration.submittedAt) })}</Banner>}
      {declaration?.status === 'rejected' && <Banner tone="warning" title={t('tax.my.rejected')}>{declaration.rejectReason ?? t('tax.my.rejected.noReason')}</Banner>}
      {declaration?.status === 'verified' && <Banner tone="success">{t('tax.my.verified', { date: dates.at(declaration.decidedAt) })}</Banner>}
      {problem && <Banner tone="danger">{problem}</Banner>}

      {decided.length > 0 && (
        <ScrollRegion label={t('tax.my.decided')}>
          <table className="erp-table erp-run-table">
            <caption>{t('tax.my.decided')}</caption>
            <thead><tr>
              <th scope="col">{t('tax.col.kind')}</th><th scope="col" className="erp-run-num">{t('tax.col.declared')}</th><th scope="col" className="erp-run-num">{t('tax.col.verified')}</th>
              <th scope="col">{t('tax.col.status')}</th><th scope="col">{t('tax.col.reason')}</th><th scope="col">{t('tax.col.proof')}</th>
            </tr></thead>
            <tbody>
              {decided.map((l) => (
                <tr key={l.id}>
                  <th scope="row"><bdi>{l.kind}</bdi><UnitsOf line={l} /></th>
                  <td className="erp-run-num">{amount(l.declaredAmount)}</td>
                  <td className="erp-run-num">{l.status === 'verified' ? amount(l.verifiedAmount) : '—'}</td>
                  <td><StatusOf status={l.status} /></td>
                  <td>{l.reason ?? '—'}</td>
                  <td>{declarationId && <FileList owner={PROOF_OWNER.tax} ownerId={declarationId} ids={l.fileIds} />}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </ScrollRegion>
      )}

      {!editable ? (
        saved.length > 0 && (
          <ScrollRegion label={t('tax.my.pending')}>
            <table className="erp-table erp-run-table">
              <caption>{t('tax.my.pending')}</caption>
              <thead><tr><th scope="col">{t('tax.col.kind')}</th><th scope="col" className="erp-run-num">{t('tax.col.declared')}</th><th scope="col">{t('tax.col.proof')}</th></tr></thead>
              <tbody>
                {saved.map((l) => (
                  <tr key={l.id}>
                    <th scope="row"><bdi>{l.kind}</bdi><UnitsOf line={l} /></th>
                    <td className="erp-run-num">{amount(l.declaredAmount)}</td>
                    <td>{declarationId && <FileList owner={PROOF_OWNER.tax} ownerId={declarationId} ids={l.fileIds} />}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </ScrollRegion>
        )
      ) : kinds.length === 0 ? <EmptyState title={t('tax.my.noKinds')} /> : (
        <section className="erp-stack" aria-labelledby="erp-tax-lines">
          <h3 id="erp-tax-lines" className="erp-h4">{t('tax.my.pending')}</h3>
          <p className="erp-muted">{t('tax.my.help')}</p>
          {drafts.length === 0 && <p className="erp-muted" role="status">{t('tax.my.noLines')}</p>}
          <ol className="erp-stack erp-tax-lines">
            {drafts.map((d, i) => {
              const bad = shown ? invalid.get(d.key) : undefined;
              return (
                <li key={d.key} className="erp-stack erp-tax-line" aria-label={t('tax.my.line', { n: i + 1 })}>
                  <div className="erp-row erp-wrap">
                    <SelectField label={t('tax.col.kind')} isRequired options={kinds.map((k) => ({ id: k, label: k }))} value={d.kind || null} onChange={(kind) => patch(d.key, { kind })}
                      error={bad?.kind ? t('tax.my.err.kind') : null} />
                    <TextField label={t('tax.col.declared')} isRequired isCode inputMode="text" maxLength={20} value={d.amount} onChange={(v) => patch(d.key, { amount: v })}
                      error={bad?.amount ? t('tax.my.err.amount') : null} />
                    {unitKinds.includes(d.kind) && (
                      <TextField label={t('tax.col.units')} isRequired isCode inputMode="numeric" maxLength={2} value={d.units} onChange={(v) => patch(d.key, { units: v })}
                        help={t('tax.my.units.help')} error={bad?.units ? t('tax.my.err.units') : null} />
                    )}
                  </div>
                  <div className="erp-stack">
                    <span>{t('tax.col.proof')}</span>
                    {d.fileIds.length === 0 ? <span className="erp-muted">{t('tax.files.none')}</span> : (
                      <ul className="erp-stack" aria-label={t('tax.files.list')}>
                        {d.fileIds.map((id) => (
                          <li key={id} className="erp-row erp-wrap">
                            <bdi>{fileName(id)}</bdi>
                            <IconButton label={t('tax.files.unlink', { name: fileName(id) })} icon={<Trash2 size={16} aria-hidden="true" />} onPress={() => patch(d.key, { fileIds: d.fileIds.filter((f) => f !== id) })} />
                          </li>
                        ))}
                      </ul>
                    )}
                    <ProofPicker label={t('tax.files.add.line', { n: i + 1 })} busy={upload.isPending} onChosen={(chosen) => upload.mutate({ key: d.key, chosen })} />
                  </div>
                  <div><Button variant="quiet" icon={<Trash2 size={16} aria-hidden="true" />} onPress={() => setDrafts((cur) => cur.filter((x) => x.key !== d.key))}>{t('tax.my.remove', { n: i + 1 })}</Button></div>
                </li>
              );
            })}
          </ol>
          <div className="erp-row erp-wrap">
            <Button variant="secondary" icon={<Plus size={16} aria-hidden="true" />} onPress={addLine}>{t('tax.my.add')}</Button>
            <Button variant="primary" isPending={save.isPending} isDisabled={busy || (!dirty && declaration !== null)} onPress={trySave}>{t('tax.my.save')}</Button>
            <Button variant="secondary" isPending={submit.isPending} isDisabled={busy || dirty || saved.length === 0} onPress={() => submit.mutate()}>{t('tax.my.submit')}</Button>
          </div>
          {dirty && saved.length + drafts.length > 0 && <p className="erp-muted" role="status">{t('tax.my.unsaved')}</p>}
          <p className="erp-small erp-muted">{t('tax.my.proofHelp')}</p>
        </section>
      )}
    </section>
  );
}

function ProofPicker({ label, busy, onChosen }: { label: string; busy: boolean; onChosen: (files: File[]) => void }) {
  const input = useRef<HTMLInputElement>(null);
  return (
    <div>
      <input ref={input} type="file" multiple accept={PROOF_ACCEPT} hidden aria-hidden="true" tabIndex={-1} data-testid="tax-proof-input"
        onChange={(e) => { const chosen = Array.from(e.target.files ?? []); e.target.value = ''; if (chosen.length > 0) onChosen(chosen); }} />
      <Button variant="secondary" icon={<Paperclip size={16} aria-hidden="true" />} isPending={busy} onPress={() => input.current?.click()}>{label}</Button>
    </div>
  );
}

function Earlier({ items }: { items: Declaration[] }) {
  const { t } = useText();
  const dates = useDates();
  return (
    <section className="erp-stack" aria-labelledby="erp-tax-earlier">
      <h2 id="erp-tax-earlier" className="erp-h3">{t('tax.my.earlier')}</h2>
      <ScrollRegion label={t('tax.my.earlier')}>
        <table className="erp-table erp-run-table">
          <caption className="erp-visually-hidden">{t('tax.my.earlier')}</caption>
          <thead><tr><th scope="col">{t('tax.col.year')}</th><th scope="col">{t('tax.col.status')}</th><th scope="col">{t('tax.col.lines')}</th><th scope="col">{t('tax.col.decidedAt')}</th></tr></thead>
          <tbody>
            {items.map((d) => (
              <tr key={d.id}>
                <th scope="row">{dates.year(d.taxYear)}</th>
                <td><StatusOf status={d.status} /></td>
                <td>{t('tax.counts', { verified: dates.count(d.lines.filter((l) => l.status === 'verified').length), rejected: dates.count(d.lines.filter((l) => l.status === 'rejected').length), pending: dates.count(d.lines.filter((l) => l.status === 'pending').length) })}</td>
                <td>{dates.at(d.decidedAt)}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </ScrollRegion>
    </section>
  );
}
