// The exit controller of the app (slice S1.71c Build items 13 to 15; FR-HRM-MOB-150, ONB-14 to -17). It reads the person's own exit, hands in or takes back a resignation, confirms the day of
// the exit interview, fills in the exit form and closes handover tasks. It decides nothing the server decides and keeps nothing on the phone: a half-written form is a draft with the company.
import {
  closeClearance, fetchClearance, fetchExit, fetchExitReasons, markClearanceDone, missingAnswers, openExitForm, resign, saveExitForm, submitExitForm, withdrawResignation,
} from '@erp/mobile-api-client';
import type { ClearanceTask, ExitForm, ExitInterview, ExitReason, ExitSummary, ReviewAnswers } from '@erp/mobile-api-client';
import { Guarded } from '../work/base';
import type { Acted, Loaded } from '../work/base';

export type FormSent = Acted<void> | { kind: 'missing'; ids: string[] };

export class ExitController extends Guarded {
  summary(lastDay?: string): Promise<Loaded<ExitSummary>> {
    return this.read((api) => fetchExit(api, lastDay));
  }

  reasons(): Promise<Loaded<ExitReason[]>> {
    return this.read(fetchExitReasons);
  }

  resign(lastDay: string, reason: string | null, note: string): Promise<Acted<void>> {
    return this.act((api) => resign(api, lastDay, reason, note));
  }

  withdraw(instanceId: string): Promise<Acted<void>> {
    return this.act((api) => withdrawResignation(api, instanceId));
  }

  /** The person's open handover tasks, without the interview items (they have their own card). */
  clearance(interview: readonly ExitInterview[]): Promise<Loaded<ClearanceTask[]>> {
    const own = new Set(interview.map((i) => i.itemId));
    return this.read(async (api) => (await fetchClearance(api)).items.filter((t) => !own.has(t.id)));
  }

  markClearance(task: ClearanceTask, note: string): Promise<Acted<void>> {
    return this.act((api) => closeClearance(api, task, note));
  }

  confirmMeeting(item: ExitInterview, note: string): Promise<Acted<void>> {
    return this.act((api) => markClearanceDone(api, { id: item.itemId, rowVersion: item.rowVersion }, note));
  }

  form(itemId: string): Promise<Loaded<ExitForm>> {
    return this.read((api) => openExitForm(api, itemId));
  }

  /** Keeps the draft with the company; the form with its new version is answered so the next save does not conflict. */
  save(form: ExitForm, answers: ReviewAnswers): Promise<Acted<ExitForm>> {
    return this.act(async (api) => ({ ...form, rowVersion: await saveExitForm(api, form, answers) }));
  }

  /** Sends the form to HR and closes its item. */
  async send(itemId: string, form: ExitForm, answers: ReviewAnswers): Promise<FormSent> {
    const ids = missingAnswers(form.blocks, answers);
    if (ids.length > 0) return { kind: 'missing', ids };
    return this.act(async (api) => {
      await saveExitForm(api, form, answers);
      await submitExitForm(api, form.responseId);
      // the form is with HR whatever happens to the tick on the checklist: the person can still close the item, HR can too
      await markClearanceDone(api, { id: itemId, rowVersion: null }, '').catch(() => undefined);
    });
  }
}
