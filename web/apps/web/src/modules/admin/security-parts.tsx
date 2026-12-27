// What the security pages share (slice S1.98): the names of lists and fields from the label catalogue, the fields the server protects on a list, the names of people behind ids, and a dialog that states
// what will happen before it does.
import { useCallback, useState, type ReactNode } from 'react';
import { useQueries, useQuery } from '@tanstack/react-query';
import { useLabel } from '@erp/engine';
import { Banner, Button, Dialog } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { access } from '../../api/access';
import { ApiProblem, CANCELLED } from '../../api/client';
import { users } from '../../api/users';
import { useShell } from '../../shell/context';
import { recordKey, useProblemText } from './users-parts';
import './ops-messages';
import './security-messages';

/** What is read about a person is forgotten when it is off the screen and is never kept in the browser. */
export const IN_MEMORY = { gcTime: 0, staleTime: Infinity, retry: false, refetchOnWindowFocus: false, refetchOnReconnect: false } as const;

// The lists of the product, as the field security page names them (the files themselves are not loaded).
export const TABLES = Object.keys(import.meta.glob('../../../../../generated/metadata/*.json')).map((path) => /([^/]+)\.json$/.exec(path)?.[1] ?? '').filter(Boolean).sort();
export const isTable = (code: string) => TABLES.includes(code);

/** The names people know: "Employees" for `hrm.employments`; the code when the catalogue has none. */
export function useNames() {
  const label = useLabel();
  const of = (key: string, code: string) => { const text = label(key); return text === key ? code : text; };
  return { table: (code: string) => of(`entities.${code}`, code), field: (table: string, key: string) => of(`fields.${table}.${key}`, key) };
}

/** What every record carries for the system itself: nothing a person would ask about or mark. */
const KEEPING = new Set(['id', 'row_version', 'created_at', 'created_by', 'updated_at', 'updated_by', 'is_deleted', 'deleted_at', 'deleted_by']);

/** The fields the server protects on a list, with the kind each has now. The read asks for a role; which one does not matter here. Custom fields cannot be marked (S1.74a1) and are left out. */
export function useFieldsOf(table: string | null) {
  const { can } = useShell();
  const roles = useQuery({ queryKey: ['iam', 'roles', 'all'], queryFn: access.roles, staleTime: 30_000, enabled: can('iam.roles.read') });
  const role = roles.data?.[0]?.id;
  const found = useQuery({
    queryKey: ['iam', 'field-preview', role, table], queryFn: async () => (await access.fieldPreview(role ?? '', table ?? '')).fields.filter((f) => !f.field.startsWith('custom.') && !KEEPING.has(f.field)),
    enabled: role !== undefined && table !== null && isTable(table), staleTime: 60_000, retry: false,
  });
  // Without the roles there is no answer to wait for: their refusal is the refusal (review S1.98 L3).
  const failed = roles.isError ? roles : found;
  return { data: found.data, isPending: found.isPending && !roles.isError, isError: failed.isError, error: failed.error, refetch: () => { void failed.refetch(); } };
}

/** Users by id with their names, for readers of the user list; somebody else sees how many there are, never an id. */
export function useUsers(ids: readonly string[]): (id: string) => { displayName: string; status: string } | null {
  const { can } = useShell();
  const wanted = [...new Set(ids)];
  const found = useQueries({ queries: wanted.map((id) => ({ queryKey: recordKey(id), queryFn: () => users.get(id), enabled: can('iam.users.read'), staleTime: 60_000, retry: false })) });
  return (id) => found[wanted.indexOf(id)]?.data ?? null;
}
export function useUserNames(ids: readonly string[]): (id: string) => string | null {
  const user = useUsers(ids);
  return (id) => user(id)?.displayName ?? null;
}

/** The refusal of a step that changes something, in the server's words; no answer, or one that says nothing, never means that nothing was done: it is not known (R-2810). */
export function useChangeProblem(unsure: MessageKey = 'sec.unsure'): (error: unknown) => string {
  const { t } = useText();
  const refusal = useProblemText();
  return useCallback((e) => {
    if (e instanceof ApiProblem && e.key === CANCELLED) return t(CANCELLED);
    return !(e instanceof ApiProblem) || e.status === 0 || e.status >= 500 ? t(unsure) : refusal(e);
  }, [t, refusal, unsure]);
}

/**
 * A step without a reason: what will happen, then the button; a refusal stays in the dialog, in the server's words. While the server works nothing closes it: "Cancel" would not stop what is on its way, and the
 * answer would be told to nobody (review S1.98 M3).
 */
export function ConfirmDialog({ title, working, confirmLabel, danger, isDisabled, onClose, onConfirm, problem, children }: {
  title: string; working?: string; confirmLabel: string; danger?: boolean; isDisabled?: boolean; onClose: () => void; onConfirm: () => Promise<void>; problem?: (error: unknown) => string; children: ReactNode;
}) {
  const { t } = useText();
  const refusal = useChangeProblem();
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const run = async () => {
    setBusy(true);
    setError(null);
    try { await onConfirm(); onClose(); } catch (e) { setError((problem ?? refusal)(e)); } finally { setBusy(false); }
  };
  return (
    <Dialog role="alertdialog" title={title} isOpen onOpenChange={(open) => { if (!open && !busy) onClose(); }}
      actions={() => (
        <>
          <Button variant="secondary" isDisabled={busy} onPress={onClose}>{t('common.cancel')}</Button>
          <Button variant={danger ? 'danger' : 'primary'} isPending={busy} isDisabled={isDisabled ?? false} onPress={() => { void run(); }}>{confirmLabel}</Button>
        </>
      )}>
      <div className="erp-stack">
        {children}
        <div role="status">{busy && <p>{working ?? t('sec.working')}</p>}</div>
        {error && <Banner tone="danger">{error}</Banner>}
      </div>
    </Dialog>
  );
}
