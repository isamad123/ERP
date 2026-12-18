// The internal-jobs controller of the app (slice S1.71b Build item 9; FR-HRM-MOB-110, -111, REC-15, OFF-01). It reads the company's internal postings and the person's own applications,
// checks the form before sending and sends an application or a withdrawal. It decides nothing the server decides: who may see a posting (their own company only), the screening
// questions, the privacy notice and the consent. Applying needs a connection (OFF-01). The application takes the person's own record as the profile and sends no resume file.
import { applyGaps, applyToPosting, fetchMyApplications, fetchPosting, fetchPostings, withdrawApplication } from '@erp/mobile-api-client';
import type { ApplyGap, ApplyInput, MyApplication, PostingDetail, PostingPage } from '@erp/mobile-api-client';
import { Guarded } from '../work/base';
import type { Acted, Loaded } from '../work/base';

export type ApplyOutcome = { kind: 'gaps'; gaps: ApplyGap[] } | Acted<{ applicationId: string }>;

export class JobsController extends Guarded {
  postings(page = 1): Promise<Loaded<PostingPage>> {
    return this.read((api) => fetchPostings(api, page));
  }

  posting(id: string): Promise<Loaded<PostingDetail>> {
    return this.read((api) => fetchPosting(api, id));
  }

  applications(): Promise<Loaded<MyApplication[]>> {
    return this.read((api) => fetchMyApplications(api));
  }

  /** The consent and every required answer are checked here before anything is sent; the server checks them again. */
  async apply(posting: PostingDetail, input: ApplyInput): Promise<ApplyOutcome> {
    const gaps = applyGaps(posting, input);
    if (gaps.length > 0) return { kind: 'gaps', gaps };
    return this.act((api) => applyToPosting(api, posting.id, posting, input));
  }

  withdraw(applicationId: string): Promise<Acted<void>> {
    return this.act((api) => withdrawApplication(api, applicationId));
  }
}
