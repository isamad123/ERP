// The controller of the person's own grievances (slice S1.71c Build item 16; FR-HRM-ERL-08, BR-14; R-1744). It has no store and no outbox on purpose: what is written here lives in the open
// screen only and goes straight to the company, so no word of a grievance can wait on the phone, be queued, or be found after sign-out or a wipe.
import { fetchCaseKinds, fetchDirectory, fetchOwnEmployments, fetchProfileSummary, fetchRaisedCases, raiseCase } from '@erp/mobile-api-client';
import type { CaseInput, CaseKind, Colleague, OwnEmployment, RaisedCase } from '@erp/mobile-api-client';
import { Guarded } from '../work/base';
import type { Acted, Loaded } from '../work/base';

export interface RaiseChoices {
  kinds: CaseKind[];
  employments: OwnEmployment[];
}

export class CasesController extends Guarded {
  raised(): Promise<Loaded<RaisedCase[]>> {
    return this.read(fetchRaisedCases);
  }

  choices(): Promise<Loaded<RaiseChoices>> {
    return this.read(async (api) => ({ kinds: await fetchCaseKinds(api), employments: await fetchOwnEmployments(api) }));
  }

  /** The person's line manager, so a matter about them can name them (they then never join the case team). */
  manager(employmentId: string): Promise<Loaded<{ id: string; name: string } | null>> {
    return this.read(async (api) => {
      const m = (await fetchProfileSummary(api, employmentId)).job?.manager;
      return m ? { id: m.employmentId, name: m.name || m.employeeNo } : null;
    });
  }

  /** Colleagues by name, from the staff directory's own rules; nothing found is kept. */
  colleagues(term: string): Promise<Loaded<Colleague[]>> {
    return this.read(async (api) => (await fetchDirectory(api, term)).people);
  }

  raise(input: CaseInput): Promise<Acted<string>> {
    return this.act((api) => raiseCase(api, input));
  }
}
