// The leave controller of the app (slice S1.68b Build items 8 to 11; FR-HRM-MOB-50 to -53, LVE-04 to -06, LVE-17, OFF-01, FR-XM-32). It runs the reads of the summary and the history,
// the preview, the saving and sending of a request, a person's actions on their own requests, the drafts kept on the phone and an approver's decision, and reports what happened.
// It decides nothing the server decides: whether leave may be taken, how its days count, whether a person may cancel, and whether somebody may decide a request (never their own,
// FR-XM-32) are the server's answers, shown in plain words. Applying and deciding need a connection (OFF-01); only the form values of a draft are kept on the phone.
import {
  ApiError, LeaveDrafts, OfflineError, askQuestion, cancelLeave, changeLeave, createLeave, decideTask, fetchCoverage, fetchDecisionNotes, fetchLeaveDetail, fetchLeaveHistory, fetchLeaveSummary, fetchTask, leaveGaps,
  previewLeave, submitLeave, updateLeaveDraft, withdrawLeave,
} from '@erp/mobile-api-client';
import type {
  ApiClient, Clock, Coverage, Decision, DecisionNote, KeyValueStore, LeaveDetail, LeaveDraft, LeaveFilter, LeaveHistory, LeaveInput, LeavePreview, LeaveRow, LeaveSaved, LeaveSummary, PreviewAbout, TaskView,
} from '@erp/mobile-api-client';

export interface LeaveDeps {
  api(): ApiClient | null;
  store(): KeyValueStore | null;
  clock: Clock;
  /** A new local id for a draft kept on the phone (never sent). */
  newId(): string;
}

export type Loaded<T> = { kind: 'server'; value: T } | { kind: 'offline' } | { kind: 'error'; code: string };

/** The server's refusal as a code: the first field error when the answer names fields (400 with `errors`), else its title. */
export function refusalCode(error: unknown): string {
  if (error instanceof ApiError) {
    const fields = error.extensions.errors;
    if (fields && typeof fields === 'object') {
      for (const v of Object.values(fields as Record<string, unknown>)) {
        if (Array.isArray(v) && typeof v[0] === 'string') return v[0];
      }
    }
    return error.code;
  }
  return 'errors.client.unknown';
}

export type ApplyOutcome =
  | { kind: 'gaps'; gaps: ReturnType<typeof leaveGaps> }
  | { kind: 'busy' }
  | { kind: 'unavailable' }
  /** The server has it (a draft or a request waiting for a decision). */
  | { kind: 'saved'; saved: LeaveSaved; sent: boolean }
  /** No connection: the form values are kept on the phone; nothing was sent. `sent` says whether the person asked to send. */
  | { kind: 'kept_on_phone'; draft: LeaveDraft; wantedToSend: boolean }
  | { kind: 'refused'; code: string };

/** What happened; `asked`: a cancellation that waits for somebody's approval (R-3240). */
type Done = 'submit' | 'cancel' | 'asked' | 'withdraw' | 'change';
export type ActOutcome = { kind: 'done'; action: Done } | { kind: 'offline' } | { kind: 'busy' } | { kind: 'refused'; code: string };

export class LeaveController {
  private busy = false;

  constructor(private readonly d: LeaveDeps) {}

  private async read<T>(call: (api: ApiClient) => Promise<T>): Promise<Loaded<T>> {
    const api = this.d.api();
    if (!api) return { kind: 'offline' };
    try {
      return { kind: 'server', value: await call(api) };
    } catch (error) {
      return error instanceof OfflineError ? { kind: 'offline' } : { kind: 'error', code: refusalCode(error) };
    }
  }

  // ---------------------------------------------------------------- reads (items 8 and 10): balances are the company's, so they are never kept on the phone
  summary(): Promise<Loaded<LeaveSummary>> {
    return this.read((api) => fetchLeaveSummary(api));
  }

  history(filter: LeaveFilter = {}): Promise<Loaded<LeaveHistory>> {
    return this.read((api) => fetchLeaveHistory(api, filter));
  }

  detail(id: string): Promise<Loaded<LeaveDetail>> {
    return this.read((api) => fetchLeaveDetail(api, id));
  }

  /** The approvers' decisions and comments on the person's own request (MOB-52). Without them the page still shows the status: a refusal is never an error here. */
  async notes(instanceId: string | null): Promise<DecisionNote[]> {
    if (!instanceId) return [];
    const loaded = await this.read((api) => fetchDecisionNotes(api, instanceId));
    return loaded.kind === 'server' ? loaded.value : [];
  }

  /** The balance effect before submitting (LVE-04): needs the server; nothing is saved. */
  async preview(input: LeaveInput, about?: PreviewAbout): Promise<{ kind: 'gaps'; gaps: ReturnType<typeof leaveGaps> } | Loaded<LeavePreview>> {
    const gaps = leaveGaps(input);
    if (gaps.length > 0) return { kind: 'gaps', gaps };
    return this.read((api) => previewLeave(api, input, about));
  }

  // ---------------------------------------------------------------- drafts kept on the phone (item 9)
  private drafts(): LeaveDrafts | null {
    const store = this.d.store();
    return store ? new LeaveDrafts(store) : null;
  }

  async phoneDrafts(): Promise<LeaveDraft[]> {
    return (await this.drafts()?.list()) ?? [];
  }

  async deletePhoneDraft(id: string): Promise<void> {
    await this.drafts()?.remove(id);
  }

  // ---------------------------------------------------------------- applying (item 9)
  /**
   * Saves a new request, or sends it for approval (`send`). With no connection the form values are kept on the phone as a draft and nothing is sent: the company checks the
   * balance and its rules, so sending needs the server (OFF-01). A second tap while one is running does nothing. `phoneDraftId` removes that draft once the server has the
   * request. An existing server draft (`serverDraft`) is changed in place and, when `send` is true, then sent.
   */
  async apply(input: LeaveInput, send: boolean, options: { phoneDraftId?: string | null; serverDraft?: LeaveRow | null } = {}): Promise<ApplyOutcome> {
    const gaps = leaveGaps(input);
    if (gaps.length > 0) return { kind: 'gaps', gaps };
    if (this.busy) return { kind: 'busy' };
    this.busy = true;
    try {
      const api = this.d.api();
      if (!api) return await this.keep(input, send, options.phoneDraftId ?? null);
      try {
        let saved: LeaveSaved;
        if (options.serverDraft) {
          saved = await updateLeaveDraft(api, options.serverDraft.id, input, options.serverDraft.rowVersion);
          if (send) saved = await submitLeave(api, saved.id, saved.rowVersion);
        } else {
          saved = await createLeave(api, input, send);
        }
        if (options.phoneDraftId) await this.drafts()?.remove(options.phoneDraftId);
        return { kind: 'saved', saved, sent: send };
      } catch (error) {
        if (error instanceof OfflineError) return await this.keep(input, send, options.phoneDraftId ?? null);
        return { kind: 'refused', code: refusalCode(error) };
      }
    } finally {
      this.busy = false;
    }
  }

  private async keep(input: LeaveInput, wantedToSend: boolean, id: string | null): Promise<ApplyOutcome> {
    const drafts = this.drafts();
    if (!drafts) return { kind: 'unavailable' };
    const draft: LeaveDraft = { ...input, id: id ?? this.d.newId(), savedAt: this.d.clock.now().toISOString() };
    await drafts.save(draft);
    return { kind: 'kept_on_phone', draft, wantedToSend };
  }

  /** Asks to change approved leave: a new request linked to the old one (needs a connection). */
  async change(row: LeaveRow, input: LeaveInput): Promise<ActOutcome> {
    const gaps = leaveGaps(input);
    if (gaps.length > 0) return { kind: 'refused', code: 'errors.hrm.leave.request.dates' };
    return this.run(async (api) => {
      await changeLeave(api, row.id, input);
      return 'change';
    });
  }

  // ---------------------------------------------------------------- a person's actions on their own request (item 9)
  async act(row: LeaveRow, action: 'submit' | 'cancel' | 'withdraw', reason = ''): Promise<ActOutcome> {
    return this.run(async (api) => {
      if (action === 'submit') await submitLeave(api, row.id, row.rowVersion);
      else if (action === 'cancel') return (await cancelLeave(api, row.id, reason, row.rowVersion)).status === 'cancel_requested' ? 'asked' : 'cancel';
      else if (row.workflowInstanceId) await withdrawLeave(api, row.workflowInstanceId, reason);
      else throw new ApiError(409, 'errors.hrm.leave.request.withdraw');
      return action;
    });
  }

  private async run(call: (api: ApiClient) => Promise<Done>): Promise<ActOutcome> {
    if (this.busy) return { kind: 'busy' };
    const api = this.d.api();
    if (!api) return { kind: 'offline' };
    this.busy = true;
    try {
      return { kind: 'done', action: await call(api) };
    } catch (error) {
      return error instanceof OfflineError ? { kind: 'offline' } : { kind: 'refused', code: refusalCode(error) };
    } finally {
      this.busy = false;
    }
  }

  // ---------------------------------------------------------------- the approver's decision (item 11, LVE-17, FR-XM-32)
  /** The task the approvals inbox opened, the request behind it and the team's cover: all from the server, never kept on the phone. */
  async decision(taskId: string): Promise<Loaded<{ task: TaskView; detail: LeaveDetail; coverage: Coverage | null }>> {
    return this.read(async (api) => {
      const task = await fetchTask(api, taskId);
      const detail = await fetchLeaveDetail(api, task.documentId);
      // The cover is a help: when the approver may not read it the decision still opens.
      const coverage = await fetchCoverage(api, task.documentId).catch((e: unknown) => {
        if (e instanceof OfflineError) throw e;
        return null;
      });
      return { task, detail, coverage };
    });
  }

  async ask(taskId: string, question: string): Promise<{ kind: 'done' | 'offline' | 'busy' } | { kind: 'refused'; code: string }> {
    if (this.busy) return { kind: 'busy' };
    const api = this.d.api();
    if (!api) return { kind: 'offline' };
    this.busy = true;
    try {
      await askQuestion(api, taskId, question);
      return { kind: 'done' };
    } catch (error) {
      return error instanceof OfflineError ? { kind: 'offline' } : { kind: 'refused', code: refusalCode(error) };
    } finally {
      this.busy = false;
    }
  }

  /** Approves, rejects or returns the task. Online only; the server refuses a person's own request and a reject or return with no reason. */
  async decide(taskId: string, decision: Decision, comment: string): Promise<{ kind: 'done'; status: string } | { kind: 'offline' } | { kind: 'busy' } | { kind: 'refused'; code: string }> {
    if (this.busy) return { kind: 'busy' };
    const api = this.d.api();
    if (!api) return { kind: 'offline' };
    this.busy = true;
    try {
      return { kind: 'done', ...(await decideTask(api, taskId, decision, comment)) };
    } catch (error) {
      return error instanceof OfflineError ? { kind: 'offline' } : { kind: 'refused', code: refusalCode(error) };
    } finally {
      this.busy = false;
    }
  }
}
