// What the company asset pages share (slice S1.89 part b): how they read, a refusal in the server's words, days and names, the status chip, and a dialog that sends one change and stays open with the reason
// when it is refused.
import { useState, type ReactNode } from 'react';
import { parseDate } from '@internationalized/date';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, DateField, Dialog, ErrorPanel, SelectField, StatusChip, useToast, type Status } from '@erp/ui';
import { formatDate, formatDecimal, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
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

export function useAssetRefusal(): (error: unknown) => string {
  const { t, server } = useText();
  return (e) => {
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

export function AssetStatus({ status, group = 'status' }: { status: string; group?: 'status' | 'mine' }) {
  const { t } = useText();
  return <StatusChip status={TONE[status] ?? 'info'} label={t(`ast.${group}.${status}` as MessageKey)} />;
}

export function ConditionField({ value, onChange, label }: { value: string; onChange: (v: string) => void; label: string }) {
  const { t } = useText();
  return <SelectField label={label} isRequired value={value || null} onChange={onChange} options={CONDITIONS.map((c) => ({ id: c, label: t(`ast.condition.${c}` as MessageKey) }))} />;
}

export function DayField({ label, help, value, onChange }: { label: string; help?: string; value: string; onChange: (iso: string) => void }) {
  return <DateField label={label} value={value ? parseDate(value) : null} onChange={(v) => onChange(v ? v.toString() : '')} {...(help ? { help } : {})} />;
}

export function AssetDialog<T>({ title, action, send, done, onDone, onClose, isDisabled, danger, children }: {
  title: string; action: string; send: () => Promise<T>; done: string; onDone?: (answer: T) => void; onClose: () => void; isDisabled?: boolean; danger?: boolean; children: ReactNode;
}) {
  const { t } = useText();
  const toast = useToast();
  const client = useQueryClient();
  const refusal = useAssetRefusal();
  const [problem, setProblem] = useState<string | null>(null);
  const run = useMutation({
    mutationFn: send, gcTime: 0,
    onSuccess: (answer) => { toast.success(done); onClose(); onDone?.(answer); void client.invalidateQueries({ queryKey: ASSETS_KEY }); },
    // Somebody else was quicker, or it is gone: the page behind the dialog reads again.
    onError: (e) => { setProblem(refusal(e)); if (e instanceof ApiProblem && (e.status === 409 || e.status === 404)) void client.invalidateQueries({ queryKey: ASSETS_KEY }); },
  });
  return (
    <Dialog title={title} isOpen onOpenChange={(open) => { if (!open && !run.isPending) onClose(); }}
      actions={() => (<>
        <Button variant="secondary" isDisabled={run.isPending} onPress={onClose}>{t('common.cancel')}</Button>
        <Button variant={danger ? 'danger' : 'primary'} isPending={run.isPending} isDisabled={isDisabled ?? false} onPress={() => { setProblem(null); run.mutate(); }}>{action}</Button>
      </>)}>
      <div className="erp-stack">
        {problem && <Banner tone="danger">{problem}</Banner>}
        {children}
      </div>
    </Dialog>
  );
}
