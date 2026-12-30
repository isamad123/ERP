// The customer's own fields on a hand-written page (gap part G16, B84; FR-KRN-MET-02): the definitions the person may see, the values as typed, what to send, and the refusals next to
// their fields. A compulsory one is demanded here, where it can be typed; the server demands it again.
import { useState, type ReactNode } from 'react';
import { useQuery } from '@tanstack/react-query';
import { CustomSection, customBody, customDefaults, customProblems, type CustomFormField } from '@erp/engine';
import { ApiProblem, requestJson } from '../../api/client';

/** The own field definitions the person may see (null: none, or no right to read them: the page then shows no section and the server still decides). */
export function useOwnDefinitions(table: string, companyId: string | null, enabled: boolean) {
  return useQuery({
    queryKey: ['engine', table, 'custom-fields', companyId],
    enabled,
    retry: false,
    staleTime: 30_000,
    queryFn: async ({ signal }) => {
      try {
        const answer = await requestJson<{ items?: CustomFormField[] }>('GET', `/api/kernel/custom-fields/${encodeURIComponent(table)}${companyId ? `?companyId=${encodeURIComponent(companyId)}` : ''}`, { signal });
        return Array.isArray(answer?.items) ? answer.items : null;
      } catch {
        return null;
      }
    },
  });
}

export interface OwnFields {
  defined: CustomFormField[];
  /** The values as the form holds them: the stored or default ones until the person types. */
  values: Record<string, unknown>;
  /** What to send as `custom`; absent while the table has no own fields, so that nothing is demanded or changed. */
  body: Record<string, unknown> | undefined;
  /** False while the definitions are still being read: do not send yet. */
  ready: boolean;
  /** Puts "required" next to the compulsory fields that are empty; true when there is none. */
  check: () => boolean;
  /** Puts the server's refusals next to their fields. */
  refused: (error: unknown) => void;
  clear: () => void;
  section: (editable: boolean) => ReactNode;
}

const ofServer = (error: unknown): Record<string, string> =>
  error instanceof ApiProblem ? Object.fromEntries(Object.entries(error.fieldErrors).filter(([k]) => k.startsWith('custom.')).map(([k, v]) => [k.slice('custom.'.length), v[0] ?? ''])) : {};

export function useOwnFields(table: string, companyId: string | null, options: {
  stored?: Record<string, unknown>; enabled?: boolean;
  /** Values the page keeps itself (a saved draft of a form), with their setter. */
  held?: Record<string, unknown> | undefined; hold?: (values: Record<string, unknown>) => void;
  /** Persons are not of one company: their definitions are read without one. */
  anyCompany?: boolean;
} = {}): OwnFields {
  const { stored = {}, enabled = true, held, hold, anyCompany = false } = options;
  const wanted = enabled && (anyCompany || !!companyId);
  const fields = useOwnDefinitions(table, companyId || null, wanted);
  const defined = fields.data ?? [];
  const [own, setOwn] = useState<Record<string, unknown> | null>(null);
  const [problems, setProblems] = useState<Record<string, string>>({});
  const typed = hold ? (held && Object.keys(held).length > 0 ? held : null) : own;
  const values = typed ?? { ...customDefaults(defined), ...stored };
  const change = (key: string, value: unknown) => {
    const next = { ...values, [key]: value };
    setProblems({});
    if (hold) hold(next); else setOwn(next);
  };
  return {
    defined,
    values,
    body: defined.length > 0 ? customBody(defined, values) : undefined,
    ready: !wanted || !fields.isPending,
    check: () => { const found = customProblems(defined, values); setProblems(found); return Object.keys(found).length === 0; },
    refused: (error) => { const found = ofServer(error); if (Object.keys(found).length > 0) setProblems(found); },
    clear: () => { setOwn(null); setProblems({}); },
    section: (editable) => <CustomSection fields={defined} values={values} stored={stored} problems={problems} editable={editable} onChange={change} />,
  };
}

/** A record's own values as they are stored, for a page that only shows it. */
export function OwnValues({ table, companyId, values = {} }: { table: string; companyId: string; values?: Record<string, unknown> | undefined }) {
  const fields = useOwnDefinitions(table, companyId, true);
  return <CustomSection fields={(fields.data ?? []).filter((f) => values[f.fieldKey] !== undefined)} values={values} stored={values} problems={{}} editable={false} onChange={() => undefined} />;
}
