// What the parts of one case page know together (slice S1.72e): the case, its team (for names), the purpose a designated auditor gave, and what the reader may do. The server
// checks every action again; these only show and hide.
import { createContext, useContext } from 'react';
import type { CaseDetail, CaseMember } from '../../api/cases';

export interface CaseFacts {
  c: CaseDetail;
  members: CaseMember[];
  /** Given by a designated auditor for every read; undefined for a member and a line manager. */
  purpose: string | undefined;
  owner: boolean;
  writer: boolean;
  /** An owner, a designated auditor or a team member of role auditor: exports and the check of the note chain. */
  guardian: boolean;
  auditor: boolean;
  writable: boolean;
  me: string;
  nameOf: (userId: string | null | undefined) => string;
}

const Context = createContext<CaseFacts | null>(null);
export const CaseFactsProvider = Context.Provider;

export function useCase(): CaseFacts {
  const value = useContext(Context);
  if (!value) throw new Error('CaseFactsProvider is missing');
  return value;
}

const WRITERS = ['owner', 'investigator', 'committee', 'decider', 'witness_contact', 'hr_support'];
export const WORKING = ['open', 'decision_pending'];

export function factsOf(c: CaseDetail, members: CaseMember[], purpose: string | undefined, me: string, writable: boolean, unknown: string): CaseFacts {
  const owner = c.myRoles.includes('owner');
  const auditor = c.viewAs === 'auditor';
  return {
    c, members, purpose, owner, auditor, me, writable: writable && c.purgedAt === null, writer: c.myRoles.some((r) => WRITERS.includes(r)), guardian: owner || auditor || c.myRoles.includes('auditor'),
    nameOf: (id) => { const m = id ? members.find((x) => x.userId === id) : undefined; return m?.name ?? m?.employeeNo ?? unknown; },
  };
}
