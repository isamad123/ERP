// The performance controller of the app (slice S1.71b Build item 8; FR-HRM-MOB-130, -131, PRF-11, OFF-01, FR-XM-32). It reads the person's review cycles, goals and review tasks,
// records goal progress, fills in and sends a review (the person's own self-assessment, or the review of a person in their team that the server assigned to them), and shows the person's
// own released result. It decides nothing the server decides: who reviews whom, what a manager may see, anonymity, when results are released and whether somebody may sign off. Typed
// answers of a review are kept on the phone as a draft until sent (OFF-01); sending needs the server. No task or location data is part of any form (TFA-56, TFA-59).
import {
  ReviewDrafts, acknowledgeResult, declineReview, fetchMyCycles, fetchMyGoals, fetchMyResult, fetchMyReviews, fetchReviewForm, goalProgressGaps, missingAnswers, progressBody, recordProgress, saveReviewAnswers,
  submitReview,
} from '@erp/mobile-api-client';
import type { ApiClient, Clock, GoalProgressGap, KeyValueStore, MyCycle, MyReviewResult, PerformanceGoal, ReviewAnswers, ReviewAnswerValue, ReviewForm, ReviewTask } from '@erp/mobile-api-client';
import { Guarded } from '../work/base';
import type { Acted, Loaded } from '../work/base';

export interface PerformanceDeps {
  api(): ApiClient | null;
  store(): KeyValueStore | null;
  clock: Clock;
}

export type SendOutcome =
  | { kind: 'sent' }
  /** Mandatory answers are missing (block ids): nothing was sent. */
  | { kind: 'missing'; ids: string[] }
  | { kind: 'offline' }
  | { kind: 'busy' }
  | { kind: 'refused'; code: string };

export class PerformanceController extends Guarded {
  constructor(private readonly d: PerformanceDeps) {
    super(d.api);
  }

  private drafts(): ReviewDrafts | null {
    const store = this.d.store();
    return store ? new ReviewDrafts(store) : null;
  }

  cycles(): Promise<Loaded<MyCycle[]>> {
    return this.read((api) => fetchMyCycles(api));
  }

  goals(cycleId: string): Promise<Loaded<PerformanceGoal[]>> {
    return this.read((api) => fetchMyGoals(api, cycleId));
  }

  /** What is missing before a progress update is sent: the figure reached for a goal with a target figure, else a percent from 0 to 100. The server checks again. */
  progressGaps(goal: PerformanceGoal, text: string): GoalProgressGap[] {
    return goalProgressGaps(text, goal.targetValue !== null);
  }

  recordProgress(goal: PerformanceGoal, text: string, comment: string): Promise<Acted<void>> {
    return this.act((api) => recordProgress(api, goal.id, progressBody(text, comment, goal.targetValue !== null)));
  }

  reviews(): Promise<Loaded<ReviewTask[]>> {
    return this.read((api) => fetchMyReviews(api));
  }

  /**
   * One review's form: the server's blocks and the answers it holds, with the person's newer typed answers from the phone's draft laid over them while the form can still be edited.
   * `fromPhone` says that a draft was used (the screen tells the person).
   */
  async form(assignmentId: string): Promise<Loaded<{ form: ReviewForm; fromPhone: boolean }>> {
    const loaded = await this.read((api) => fetchReviewForm(api, assignmentId));
    if (loaded.kind !== 'server') return loaded;
    const form = loaded.value;
    if (!form.canEdit) return { kind: 'server', value: { form, fromPhone: false } };
    const draft = await this.drafts()?.read(assignmentId);
    if (!draft) return { kind: 'server', value: { form, fromPhone: false } };
    return { kind: 'server', value: { form: { ...form, answers: { ...form.answers, ...draft.answers } }, fromPhone: true } };
  }

  /** Keeps what the person typed on the phone (the encrypted store); nothing is sent. */
  async keep(form: ReviewForm, answers: ReviewAnswers): Promise<void> {
    await this.drafts()?.save({ assignmentId: form.assignmentId, savedAt: this.d.clock.now().toISOString(), rowVersion: form.rowVersion, answers });
  }

  /** Saves the answers to the company (still a draft there). The new row version is answered so a second save does not conflict. */
  save(form: ReviewForm, answers: ReviewAnswers): Promise<Acted<number>> {
    return this.act(async (api) => {
      const version = await saveReviewAnswers(api, form.assignmentId, answers, form.rowVersion);
      await this.drafts()?.remove(form.assignmentId);
      return version;
    });
  }

  /** Sends the review: every mandatory answer is checked here first, then the answers are saved and the review submitted. Needs the server; the draft stays on the phone until it has the review. */
  async send(form: ReviewForm, answers: ReviewAnswers): Promise<SendOutcome> {
    const ids = missingAnswers(form.blocks, answers);
    if (ids.length > 0) return { kind: 'missing', ids };
    const out = await this.act(async (api) => {
      await saveReviewAnswers(api, form.assignmentId, answers, form.rowVersion);
      await submitReview(api, form.assignmentId);
    });
    if (out.kind !== 'done') return out;
    await this.drafts()?.remove(form.assignmentId);
    return { kind: 'sent' };
  }

  async discardDraft(assignmentId: string): Promise<void> {
    await this.drafts()?.remove(assignmentId);
  }

  decline(assignmentId: string, reason: string): Promise<Acted<void>> {
    return this.act(async (api) => {
      await declineReview(api, assignmentId, reason.trim());
      await this.drafts()?.remove(assignmentId);
    });
  }

  result(participantId: string): Promise<Loaded<MyReviewResult>> {
    return this.read((api) => fetchMyResult(api, participantId));
  }

  acknowledge(participantId: string, comment: string): Promise<Acted<void>> {
    return this.act((api) => acknowledgeResult(api, participantId, comment.trim()));
  }
}

export type { ReviewAnswerValue };
