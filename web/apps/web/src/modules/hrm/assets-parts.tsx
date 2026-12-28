// What the company asset pages share (slice S1.89 part b): how they read, a refusal in the server's words, days and names, the status chip, and a dialog that sends one change and stays open with the reason
// when it is refused.
import { useEffect, useEffectEvent, useState, type ReactNode } from 'react';
import { parseDate } from '@internationalized/date';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, DateField, Dialog, ErrorPanel, SelectField, StatusChip, useToast, type Status } from '@erp/ui';
import { formatDate, formatDecimal, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem, CANCELLED, unclear } from '../../api/client';
import { CONDITIONS, type Names } from '../../api/assets';
import './assets-messages';
import './cases.css';

export const ASSETS_PATH = '/assets';
export const ASSETS_KEY = ['hrm', 'assets'];
/** The register may hold serial numbers and values: forgotten as soon as it is off the screen, and never read again behind the person's back (each such read is logged). */
export const CONFIDENTIAL = { gcTime: 0, staleTime: Infinity, retry: false, refetchOnWindowFocus: false, refetchOnReconnect: false } as const;

const TONE: Record<string, Status> = { in_stock: 'approved', issued: 'active', lost: 'blocked', retired: 'inactive', returned: 'inactive' };

export function useAssetFormat() {
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  return {
    lang,
    name: (names: Names | null | undefined, code: string | null) => names?.[lang] ?? names?.en ?? code ?? '',
    /** A day of the company (kept without a time). */
    day: (iso: string | null | undefined) => (iso ? formatDate(`${iso}T12:00:00Z`, lang, timeZone, numbers) : ''),
    /** The day of a moment, where the person works. */
    on: (at: string | null | undefined) => (at ? formatDate(at, lang, timeZone, numbers) : ''),
    value: (v: string) => formatDecimal(v.includes('.') ? v.replace(/\.?0+$/, '') : v, numbers),
  };
}

/** A refusal in the server's words. For a step that changes something (`change`), no answer or an unexpected one never means that nothing was saved: it is not known (R-2810, R-2815). */
export function useAssetRefusal(): (error: unknown, change?: boolean) => string {
  const { t, server } = useText();
  return (e, change = false) => {
    if (e instanceof ApiProblem && e.key === CANCELLED) return t(CANCELLED);
    if (change && (!(e instanceof ApiProblem) || e.status === 0 || e.status >= 500)) return t('ast.unsure');
    if (!(e instanceof ApiProblem)) return t('ast.error');
    if (e.status === 0) return t('ast.offline');
    if (e.status === 404) return t('ast.gone');
    return server(Object.values(e.fieldErrors)[0]?.[0] ?? e.key) ?? t('ast.error');
  };
}

export function AssetProblem({ error, retry }: { error: unknown; retry: () => void }) {
  const { t } = useText();
  const refusal = useAssetRefusal();
  const final = error instanceof ApiProblem && (error.status === 403 || error.status === 404);
  return <ErrorPanel title={t('ast.loadError')} message={refusal(error)} reference={error instanceof ApiProblem ? error.reference : null} action={final ? undefined : <Button onPress={retry}>{t('common.retry')}</Button>} />;
}

export function AssetStatus({ status, group = 'status' }: { status: string; group?: 'status' | 'mine' | 'held' }) {
  const { t } = useText();
  return <StatusChip status={TONE[status] ?? 'info'} label={t(`ast.${group}.${status}` as MessageKey)} />;
}

export function ConditionField({ value, onChange, label }: { value: string; onChange: (v: string) => void; label: string }) {
  const { t } = useText();
  return <SelectField label={label} isRequired value={value || null} onChange={onChange} options={CONDITIONS.map((c) => ({ id: c, label: t(`ast.condition.${c}` as MessageKey) }))} />;
}

export function DayField({ label, help, error, value, onChange }: { label: string; help?: string; error?: string | null; value: string; onChange: (iso: string) => void }) {
  return <DateField label={label} value={value ? parseDate(value) : null} onChange={(v) => onChange(v ? v.toString() : '')} error={error ?? null} {...(help ? { help } : {})} />;
}

/** Whether what was sent may stand there although no "yes" came: no clear answer, or the record moved on. */
const mayStand = (e: unknown) => unclear(e) || (e instanceof ApiProblem && e.status === 409);

export function AssetDialog<T>({ title, action, send, done, onDone, onClose, onRefused, isSaved, list, isDisabled, danger, children }: {
  title: string; action: string; send: () => Promise<T>; done: string; onDone?: (answer: T) => void; onClose: () => void; onRefused?: (error: unknown) => string | null; isSaved?: () => boolean; list?: unknown; isDisabled?: boolean; danger?: boolean; children: ReactNode;
}) {
  const { t } = useText();
  const toast = useToast();
  const client = useQueryClient();
  const refusal = useAssetRefusal();
  const [problem, setProblem] = useState<string | null>(null);
  const finish = () => { toast.success(done); onClose(); };
  const run = useMutation({
    mutationFn: send, gcTime: 0,
    onSuccess: (answer) => { finish(); onDone?.(answer); void client.invalidateQueries({ queryKey: ASSETS_KEY }); },
    // Somebody else was quicker, it is gone, or the answer was lost: the page behind the dialog reads again after every failure. `isSaved` is asked once that is through: what was sent may stand there already (R-3131).
    onError: async (e) => {
      const read = client.invalidateQueries({ queryKey: ASSETS_KEY });
      if (isSaved && mayStand(e)) { await read; if (isSaved()) { finish(); return; } }
      setProblem(onRefused?.(e) ?? refusal(e, true));
    },
  });
  // The list could not be read then and is read later, by itself (R-3175). Only a new reading closes the form, never typing.
  const onRead = useEffectEvent(() => { if (run.isError && mayStand(run.error) && isSaved?.()) finish(); });
  useEffect(() => { onRead(); }, [list]);
  const press = () => { if (isDisabled || run.isPending) return; setProblem(null); run.mutate(); };
  return (
    <Dialog title={title} isOpen onOpenChange={(open) => { if (!open && !run.isPending) onClose(); }}
      actions={() => (<>
        <Button variant="secondary" isDisabled={run.isPending} onPress={onClose}>{t('common.cancel')}</Button>
        <Button variant={danger ? 'danger' : 'primary'} isPending={run.isPending} isDisabled={isDisabled ?? false} onPress={press}>{action}</Button>
      </>)}>
      <form className="erp-stack" noValidate onSubmit={(e) => { e.preventDefault(); press(); }}>
        {problem && <Banner tone="danger">{problem}</Banner>}
        {children}
        <button type="submit" hidden aria-hidden="true" tabIndex={-1} />
      </form>
    </Dialog>
  );
}
