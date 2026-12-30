// The learning controller of the app (slice S1.71b Build item 7; FR-HRM-MOB-120, LND-10, OFF-01). It reads the person's assigned training, enrolments, records and certifications, the
// catalogue and the server's enrolment check, and sends an enrolment request or a withdrawal. It decides nothing the server decides (prerequisites, seats, the waitlist, the budget and
// the approval route are S1.50a's answers). Reading works without a connection from the last answer kept in the encrypted store; enrolling and withdrawing need the server.
import { LearningCache, OfflineError, checkEnrolment, fetchCatalogue, fetchMyCertifications, fetchMyLearning, fetchMyRequirements, requestEnrolment, sendFeedback, withdrawEnrolment } from '@erp/mobile-api-client';
import type { ApiClient, CatalogueCourse, Certification, Clock, EnrolmentAnswer, EnrolmentCheck, KeyValueStore, MyLearning, TrainingRequirement } from '@erp/mobile-api-client';
import { Guarded, refusalCode } from '../work/base';
import type { Acted, Loaded } from '../work/base';

export interface LearningDeps {
  api(): ApiClient | null;
  store(): KeyValueStore | null;
  clock: Clock;
}

export interface LearningView {
  mine: MyLearning;
  requirements: TrainingRequirement[];
  certifications: Certification[];
}

/** What a screen shows: the server's answer, or the last one kept on the phone with the time it was read. */
export type LearningLoad = { kind: 'server'; value: LearningView } | { kind: 'kept'; value: LearningView; savedAt: string } | { kind: 'offline' } | { kind: 'error'; code: string };

export class LearningController extends Guarded {
  constructor(private readonly d: LearningDeps) {
    super(d.api);
  }

  private cache(): LearningCache | null {
    const store = this.d.store();
    return store ? new LearningCache(store) : null;
  }

  /** The three reads together. A connection that fails mid-way shows what was kept; a revoked or refused person keeps nothing. */
  async load(): Promise<LearningLoad> {
    const api = this.d.api();
    if (!api) return this.kept();
    try {
      const [mine, requirements, certifications] = await Promise.all([fetchMyLearning(api), fetchMyRequirements(api), fetchMyCertifications(api)]);
      await this.cache()?.save({ savedAt: this.d.clock.now().toISOString(), mine, requirements, certifications });
      return { kind: 'server', value: { mine, requirements, certifications } };
    } catch (error) {
      if (error instanceof OfflineError) return this.kept();
      if (Guarded.isDenied(error)) await this.cache()?.clear();
      return { kind: 'error', code: refusalCode(error) };
    }
  }

  private async kept(): Promise<LearningLoad> {
    const kept = await this.cache()?.read();
    return kept ? { kind: 'kept', value: { mine: kept.mine, requirements: kept.requirements, certifications: kept.certifications }, savedAt: kept.savedAt } : { kind: 'offline' };
  }

  catalogue(search = ''): Promise<Loaded<CatalogueCourse[]>> {
    return this.read((api) => fetchCatalogue(api, search));
  }

  /** The server's check for the person (prerequisites, seats, budget): shown before the request is sent. */
  check(sessionId: string): Promise<Loaded<EnrolmentCheck>> {
    return this.read((api) => checkEnrolment(api, sessionId));
  }

  enrol(sessionId: string): Promise<Acted<EnrolmentAnswer>> {
    return this.act((api) => requestEnrolment(api, sessionId));
  }

  feedback(enrolmentId: string, rating: number, comment: string): Promise<Acted<void>> {
    return this.act((api) => sendFeedback(api, enrolmentId, rating, comment.trim()));
  }

  withdraw(enrolmentId: string): Promise<Acted<void>> {
    return this.act((api) => withdrawEnrolment(api, enrolmentId));
  }
}
