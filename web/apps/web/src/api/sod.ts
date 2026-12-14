// Segregation of duties (slice S1.63c Build item 14; routes in src/Platform/Erp.Kernel.Api/Access/SodEndpoints.cs; FR-KRN-IAM-15, FR-ADM-ROL-08): the shipped
// suggestions, the customer's rules (a change answers "pending" while it waits for a second person), the findings and the report of who holds both sides today.
import { requestJson } from './client';

const base = '/api/iam/sod';
const enc = encodeURIComponent;

export type SodSeverity = 'block' | 'warn';
export type SodScope = 'user' | 'document';
type Names = Record<string, string>;

export interface SodSuggestion {
  code: string; module: string; name: Names; description: Names; severity: SodSeverity; scope: SodScope; left: string; right: string; activeRuleId: string | null;
}

export interface SodRule {
  id: string; code: string; name: Names; description: Names | null; severity: SodSeverity; scope: SodScope; left: string; right: string; source: 'suggested' | 'tenant';
  module: string; validFrom: string; validTo: string | null; reason: string | null; active: boolean; rowVersion: number; updatedAt: string; updatedByName: string | null;
}

export interface SodFinding {
  id: string; at: string; ruleId: string; ruleCode: string; ruleName: Names; userId: string; userName: string | null; kind: 'assignment' | 'runtime' | 'report';
  outcome: 'refused' | 'warned' | 'acknowledged'; left: string; right: string; companyId: string | null; action: string | null; objectType: string | null; objectId: string | null;
  note: string | null; by: string; byName: string | null;
}

export interface SodConflict {
  userId: string; displayName: string; username: string; userStatus: string; ruleId: string; ruleCode: string; ruleName: Names; severity: SodSeverity; left: string;
  leftRole: string; leftVia: string; right: string; rightRole: string; rightVia: string; companyId: string | null; acknowledgedAt: string | null; acknowledgedNote: string | null;
}

export interface SodImpact { roles: { id: string; code: string; name: Names; baseline: boolean }[]; people: number }

export interface SodChange { outcome: 'done' | 'pending'; id: string | null; requestId: string | null }

export interface NewSodRule {
  suggestionCode?: string | null; code?: string | null; name?: Names | null; severity?: SodSeverity | null; scope?: SodScope | null; left?: string | null; right?: string | null; reason: string;
}

export const sod = {
  suggestions: (signal?: AbortSignal) => requestJson<{ items: SodSuggestion[] }>('GET', `${base}/suggestions`, signal ? { signal } : {}).then((a) => a.items),
  impact: (left: string, right: string, signal?: AbortSignal) =>
    requestJson<SodImpact>('GET', `${base}/impact?scope=user&left=${enc(left)}&right=${enc(right)}`, signal ? { signal } : {}),
  rules: (history: boolean, signal?: AbortSignal) => requestJson<{ items: SodRule[] }>('GET', `${base}/rules?history=${history}`, signal ? { signal } : {}).then((a) => a.items),
  add: (body: NewSodRule) => requestJson<SodChange>('POST', `${base}/rules`, { body }),
  change: (id: string, body: { severity: SodSeverity; reason: string; rowVersion: number }) => requestJson<SodChange>('PUT', `${base}/rules/${enc(id)}`, { body }),
  end: (id: string, reason: string) => requestJson<SodChange>('POST', `${base}/rules/${enc(id)}/end`, { body: { reason } }),
  findings: (signal?: AbortSignal) => requestJson<{ items: SodFinding[] }>('GET', `${base}/findings?limit=200`, signal ? { signal } : {}).then((a) => a.items),
  conflicts: (signal?: AbortSignal) => requestJson<{ items: SodConflict[] }>('GET', `${base}/conflicts`, signal ? { signal } : {}).then((a) => a.items),
  acknowledge: (ruleId: string, userId: string, note: string) => requestJson<SodChange>('POST', `${base}/conflicts/acknowledge`, { body: { ruleId, userId, note } }),
};
