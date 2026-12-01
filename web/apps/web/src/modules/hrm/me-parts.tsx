// Shared parts of the employee portal screens (slice S1.26a): the way a refusal is told, the choice of employment for the rare person with more than one, and small helpers.
import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { EmptyState, PageHeader, SelectField, Skeleton } from '@erp/ui';
import { useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { meApi, type CodeName } from '../../api/me';
import { teamApi } from '../../api/team';
import './me-messages';

export const ME_KEY = ['hrm', 'me'] as const;

/** A refusal in the server's own words (a key), or the network or generic text. */
export function useRefusal(): (error: unknown) => string {
  const { t, server } = useText();
  return (error) => {
    if (error instanceof ApiProblem) return error.status === 0 ? t('me.error.network') : server(error.key) ?? t('me.error.generic');
    return t('me.error.generic');
  };
}

export const nameOf = (row: { name: Record<string, string>; code: string }, lang: string) => row.name[lang] ?? row.name.en ?? row.code;
export const labelOf = (label: Record<string, string>, code: string, lang: string) => label[lang] ?? label.en ?? code;
export const codeOptions = (rows: CodeName[], lang: string) => rows.map((r) => ({ id: r.code, label: nameOf(r, lang) }));

/**
 * The employment the screens speak for. A person with one employment (nearly everyone) sees no choice; with several, a select appears and every call names the chosen one,
 * which the server accepts only when it is the caller's own (it never takes another person's).
 */
export function useEmployment(): { employmentId: string | undefined; picker: React.ReactNode; ready: boolean } {
  const { t } = useText();
  const [chosen, setChosen] = useState<string | undefined>(undefined);
  const list = useQuery({ queryKey: [...ME_KEY, 'employments'], queryFn: ({ signal }) => meApi.employments(signal), staleTime: 60_000 });
  const items = list.data ?? [];
  const picker = items.length > 1
    ? <SelectField label={t('me.employment')} options={items.map((e) => ({ id: e.id, label: e.employeeNo }))} value={chosen ?? items[0]?.id ?? ''} onChange={setChosen} />
    : null;
  return { employmentId: items.length > 1 ? chosen ?? items[0]?.id : undefined, picker, ready: !list.isPending };
}

/**
 * Client availability (slice S1.26b, FR-HRM-SSP-10): a customer can switch a portal function off for the web client (`hrm.ssp.function.<code>.web`). The answer is the same for every client;
 * this screen is the web one, so it asks only about the web. When the answer cannot be had (no employment, offline) the function stays on: the server's own permission checks still apply.
 */
export function FunctionGate({ code, title, off, children }: { code: string; title: string; off: string; children: React.ReactNode }) {
  const functions = useQuery({ queryKey: [...ME_KEY, 'functions'], queryFn: ({ signal }) => teamApi.functions(signal), staleTime: 60_000, retry: false });
  if (functions.isPending) return <div className="erp-page"><PageHeader title={title} /><Skeleton /></div>;
  const web = functions.data?.find((f) => f.code === code)?.web ?? true;
  return web ? <>{children}</> : <div className="erp-page"><PageHeader title={title} /><EmptyState title={off} /></div>;
}
