// What the company set-up pages share (slice S1.97): a table, a dialog that sends one change and stays open with the server's words when it is refused, and a day kept as ISO text.
import { useState, type ReactNode } from 'react';
import { parseDate } from '@internationalized/date';
import { useQueryClient, type UseQueryResult } from '@tanstack/react-query';
import { Banner, Button, DateField, Dialog, ScrollRegion, useToast } from '@erp/ui';
import { useText } from '@erp/i18n';
import { lost, unclear } from '../../api/client';
import { useRefused } from '../admin/config-parts';
import { Loaded as Read } from '../admin/ops-parts';
import '../admin/config-messages';
import './company-setup-messages';

export const isDay = (iso: string) => iso >= '1900-01-01' && iso < '2200-01-01';

export function Day({ label, help, value, onChange, error, isRequired = true }: { label: string; help?: string; value: string; onChange: (iso: string) => void; error?: string | null; isRequired?: boolean }) {
  let day = null;
  try { day = value ? parseDate(value) : null; } catch { day = null; }
  return <DateField label={label} isRequired={isRequired} value={day} onChange={(v) => onChange(v ? v.toString() : '')} {...(help ? { help } : {})} {...(error ? { error } : {})} />;
}

/** What was read. A reload that fails keeps it, with whatever is being typed in it, and says so. */
export function Loaded<T>({ query, children }: { query: UseQueryResult<T>; children: (data: T) => ReactNode }) {
  const { t } = useText();
  if (query.data === undefined || lost(query)) return <Read query={query}>{children}</Read>;
  return <>{query.isError && <Banner tone="warning">{t('co.stale')}</Banner>}{children(query.data)}</>;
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
  title: string; action: string; danger?: boolean; reload: readonly unknown[]; done: string; ready: () => boolean; send: () => Promise<unknown>; onClose: () => void; children: ReactNode;
}) {
  const { t } = useText();
  const toast = useToast();
  const refused = useRefused();
  const queryClient = useQueryClient();
  const [failure, setFailure] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const submit = async () => {
    setFailure(null);
    if (!ready()) return;
    setBusy(true);
    try {
      await send();
      toast.success(done);
      onClose();
      await queryClient.invalidateQueries({ queryKey: [...reload] });
    } catch (error) {
      setBusy(false);
      if (unclear(error)) {
        // Without a clear answer nobody knows whether it was done: the page behind is read again, and what was typed stays (R-2810).
        setFailure(t('co.unsure'));
        void queryClient.invalidateQueries({ queryKey: [...reload] });
        return;
      }
      const r = refused(error);
      setFailure([...new Set(Object.values(r.fields))].join(' ') || r.summary);
    }
  };
  return (
    <Dialog title={title} {...(danger ? { role: 'alertdialog' as const } : {})} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={() => <><Button variant="secondary" onPress={onClose}>{t('common.cancel')}</Button><Button variant={danger ? 'danger' : 'primary'} isPending={busy} onPress={() => { void submit(); }}>{action}</Button></>}>
      <div className="erp-stack">{failure && <Banner tone="danger">{failure}</Banner>}{children}</div>
    </Dialog>
  );
}
