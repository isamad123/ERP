// What the company set-up pages share (slice S1.97): a table, a dialog that sends one change, stays open with the words of a refusal and does not go while the change is on its way, and a day kept as ISO text.
import type { ReactNode } from 'react';
import { parseDate } from '@internationalized/date';
import { useQueryClient, type UseQueryResult } from '@tanstack/react-query';
import { Banner, Button, DateField, Dialog, ScrollRegion, useToast } from '@erp/ui';
import { useText } from '@erp/i18n';
import { lost } from '../../api/client';
import { Loaded as Read } from '../admin/ops-parts';
import { StaleNote, useAnswerWords, useChange } from '../../app/answer';
import './company-setup-messages';

export const isDay = (iso: string) => iso >= '1900-01-01' && iso < '2200-01-01';

export function Day({ label, help, value, onChange, error, isRequired = true }: { label: string; help?: string; value: string; onChange: (iso: string) => void; error?: string | null; isRequired?: boolean }) {
  let day = null;
  try { day = value ? parseDate(value) : null; } catch { day = null; }
  return <DateField label={label} isRequired={isRequired} value={day} onChange={(v) => onChange(v ? v.toString() : '')} {...(help ? { help } : {})} {...(error ? { error } : {})} />;
}

/** What was read. A reload that fails keeps it, with whatever is being typed in it, and says so. */
export function Loaded<T>({ query, children }: { query: UseQueryResult<T>; children: (data: T) => ReactNode }) {
  if (query.data === undefined || lost(query)) return <Read query={query}>{children}</Read>;
  return <><StaleNote query={query} />{children(query.data)}</>;
}

export function Table({ label, heads, children }: { label: string; heads: string[]; children: ReactNode }) {
  return (
    <ScrollRegion className="erp-table-scroll" label={label}>
      <table className="erp-table erp-table-stack" aria-label={label}><thead><tr>{heads.map((h) => <th key={h} scope="col">{h}</th>)}</tr></thead><tbody>{children}</tbody></table>
    </ScrollRegion>
  );
}

/** `ready` says whether the change may be sent (it shows what is missing itself); `send` sends it; a refusal is said in the server's words and the dialog stays. */
export function SaveDialog({ title, action, danger = false, reload, done, ready, send, onClose, children }: {
  title: string; action: string; danger?: boolean; reload: readonly (readonly unknown[])[]; done: string; ready: () => boolean; send: () => Promise<unknown>; onClose: () => void; children: ReactNode;
}) {
  const { t } = useText();
  const toast = useToast();
  const words = useAnswerWords(t('co.error'));
  const queryClient = useQueryClient();
  const reread = () => Promise.all(reload.map((queryKey) => queryClient.invalidateQueries({ queryKey: [...queryKey] })));
  const change = useChange(words, reread);
  const submit = () => {
    change.clear();
    if (ready()) void change.run(send, async () => { toast.success(done); onClose(); await reread(); });
  };
  return (
    <Dialog title={title} {...(danger ? { role: 'alertdialog' as const } : {})} isOpen onOpenChange={(open) => { if (!open && !change.busy) onClose(); }}
      actions={() => <><Button variant="secondary" isDisabled={change.busy} onPress={onClose}>{t('common.cancel')}</Button><Button variant={danger ? 'danger' : 'primary'} isPending={change.busy} onPress={submit}>{action}</Button></>}>
      <div className="erp-stack">{change.problem && <Banner tone="danger">{change.problem}</Banner>}{children}</div>
    </Dialog>
  );
}
