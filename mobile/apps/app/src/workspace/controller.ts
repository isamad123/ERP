// The controller of the role workspaces (slice S1.69d items 21 and 22; FR-HRM-MUX-02, WSP-01 to -11, -15 to -23, -27 to -33). It reads what the server decides (the team's day, the inbox, the
// HR queues, the executive dashboard) and sends the decisions the server takes (approve, reject, return, bulk approve, end a delegation); it works out nothing the server works out. The one
// thing kept on the phone is the last executive dashboard (WSP-32), through `ExecutiveCache`: only what the server marked cacheable, for the company's hours, removed at sign-out, wipe and
// when the offline limit locks the data (the encrypted store is closed then). Every read says whether it came from the server, from that copy, or could not be made.
import {
  ApiError, ExecutiveCache, OfflineError, askQuestion, bulkApprove, bulkCheck, decideTask, fetchDelegations, fetchExecDashboardText, fetchExecDefinitions, fetchExecMap, fetchHrWorkspace, fetchInbox,
  fetchInboxSummary, fetchInboxTaskDetail, fetchTeamToday, fetchWorkforce, fetchWorkspaceFlags, readExecDashboard, revokeDelegation,
} from '@erp/mobile-api-client';
import type {
  ApiClient, BulkChecked, BulkDone, Clock, DelegationRow, ExecDashboard, ExecDefinitionRow, ExecMapView, InboxSummary, InboxTask, InboxTaskDetail, KeyValueStore, TeamDay, WorkspaceFlags, WorkspacePage, Workforce,
} from '@erp/mobile-api-client';
import { STEP_UP, Guarded, refusalCode } from '../work/base';
import type { Acted, Loaded } from '../work/base';
import { prove } from '../work/proof';
import type { ProofOutcome } from '../work/proof';

export interface WorkspaceDeps {
  api: () => ApiClient | null;
  /** The encrypted store while the offline limit has not locked the data; null otherwise (nothing is kept or read then). */
  store: () => KeyValueStore | null;
  clock: Clock;
}

export type ExecutiveLoad =
  | { kind: 'server'; dashboard: ExecDashboard }
  | { kind: 'cached'; dashboard: ExecDashboard; savedAt: string }
  | { kind: 'offline' }
  | { kind: 'error'; code: string };

export class WorkspaceController extends Guarded {
  constructor(apiOf: () => ApiClient | null, private readonly d: Omit<WorkspaceDeps, 'api'>) {
    super(apiOf);
  }

  private cache(): ExecutiveCache | null {
    const store = this.d.store();
    return store ? new ExecutiveCache(store) : null;
  }

  flags(): Promise<Loaded<WorkspaceFlags>> {
    return this.read((api) => fetchWorkspaceFlags(api));
  }

  // ---------------------------------------------------------------- My team
  teamToday(status: string | null, page = 1): Promise<Loaded<TeamDay>> {
    return this.read((api) => fetchTeamToday(api, { status, page }));
  }

  inboxSummary(): Promise<Loaded<InboxSummary>> {
    return this.read((api) => fetchInboxSummary(api));
  }

  inbox(documentType: string | null, overdue: boolean): Promise<Loaded<InboxTask[]>> {
    return this.read((api) => fetchInbox(api, { documentType, overdue }));
  }

  taskDetail(taskId: string): Promise<Loaded<InboxTaskDetail>> {
    return this.read((api) => fetchInboxTaskDetail(api, taskId));
  }

  /** Sends the proof once to the step-up endpoint, so the amounts of a request come with the next read (S1.74d, R-2684); it is never kept. */
  prove(proof: { password?: string; code?: string }): Promise<ProofOutcome> {
    return prove(this.apiOf(), proof);
  }

  /** A decision on one task. A reject or return without a reason is stopped here and again by the server; the server alone refuses one's own request (FR-XM-32). Online only. */
  decide(detail: Pick<InboxTaskDetail, 'taskId' | 'reasonRequired'>, decision: 'approve' | 'reject' | 'return', comment: string): Promise<Acted<void>> {
    if (detail.reasonRequired.includes(decision) && comment.trim() === '') return Promise.resolve({ kind: 'refused', code: 'errors.workflow.reason_required' });
    return this.act(async (api) => {
      await decideTask(api, detail.taskId, decision, comment);
    });
  }

  ask(taskId: string, question: string): Promise<Acted<void>> {
    return this.act((api) => askQuestion(api, taskId, question));
  }

  /** What approving these now would do; nothing is written. */
  checkBulk(taskIds: readonly string[]): Promise<Acted<BulkChecked>> {
    return this.act((api) => bulkCheck(api, taskIds));
  }

  /** `confirmed` is the number the person saw and confirmed; it must equal the tasks sent, or the server approves nothing (R-891). */
  approveBulk(taskIds: readonly string[], confirmed: number, comment: string): Promise<Acted<BulkDone>> {
    return this.act((api) => bulkApprove(api, taskIds, comment, confirmed));
  }

  delegations(): Promise<Loaded<DelegationRow[]>> {
    return this.read((api) => fetchDelegations(api));
  }

  endDelegation(id: string, reason: string): Promise<Acted<void>> {
    if (reason.trim() === '') return Promise.resolve({ kind: 'refused', code: 'errors.workflow.reason_required' });
    return this.act((api) => revokeDelegation(api, id, reason));
  }

  // ---------------------------------------------------------------- HR
  hrQueue(source: string | null, page = 1): Promise<Loaded<WorkspacePage>> {
    return this.read((api) => fetchHrWorkspace(api, { source, page }));
  }

  workforce(): Promise<Loaded<Workforce>> {
    return this.read((api) => fetchWorkforce(api));
  }

  // ---------------------------------------------------------------- executive
  /**
   * The dashboard. From the server it is shown whole and, when the company's hours allow, its cacheable tiles are kept (WSP-32). Without a connection the kept copy is shown with the time it was
   * made, or nothing. A refusal because the phone or the person is no longer allowed removes the copy.
   */
  async executive(): Promise<ExecutiveLoad> {
    const api = this.apiOf();
    if (!api) return this.fromCache();
    try {
      const text = await fetchExecDashboardText(api);
      const dashboard = readExecDashboard(JSON.parse(text));
      await this.cache()?.save(text, dashboard.cacheHours, this.d.clock);
      return { kind: 'server', dashboard };
    } catch (error) {
      if (error instanceof OfflineError) return this.fromCache();
      if (error instanceof ApiError && (error.status === 401 || error.status === 403)) await this.cache()?.clear();
      return { kind: 'error', code: refusalCode(error) };
    }
  }

  private async fromCache(): Promise<ExecutiveLoad> {
    const kept = await this.cache()?.read(this.d.clock);
    return kept ? { kind: 'cached', dashboard: kept.dashboard, savedAt: kept.savedAt } : { kind: 'offline' };
  }

  definitions(): Promise<Loaded<ExecDefinitionRow[]>> {
    return this.read((api) => fetchExecDefinitions(api));
  }

  /** The map's counts per site; online only, never kept. A purpose is sent when the person typed one (the server asks for it while the company requires it). */
  map(companyId: string, purpose: string): Promise<Loaded<ExecMapView>> {
    return this.read((api) => fetchExecMap(api, companyId, purpose.trim() || null));
  }

  static needsProof(code: string): boolean {
    return code === STEP_UP;
  }
}
