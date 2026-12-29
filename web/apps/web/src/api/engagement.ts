// Hand-written client of announcements, polls, surveys and the staff directory for their web screens (slice S1.72f); the server rules are slice S1.72c (contract "Announcements, polls, surveys and
// directory API" in docs/registers/contracts.md). The server decides who is asked, what may be read and when a result is large enough to show. Nothing is kept in browser storage.
import { requestJson } from './client';

const BASE = '/api/hrm/engagement';
const company = (companyId: string) => (companyId ? `?companyId=${encodeURIComponent(companyId)}` : '');
const id = (value: string) => encodeURIComponent(value);

export interface RuleConditions { conditions?: Array<{ attribute: string; operator: string; values: unknown[]; subUnits?: boolean; field?: string | null }> }

export interface Announcement {
  id: string; companyId: string; title: string; body: string; status: 'draft' | 'published' | 'withdrawn'; requiresAck: boolean; critical: boolean;
  audienceRule: RuleConditions; publishAt: string | null; expiresAt: string | null; publishedAt: string | null; rowVersion: number; reached?: number | null; acknowledged?: number | null;
}
export interface MyAnnouncement { id: string; title: string; body: string; critical: boolean; requiresAck: boolean; publishedAt: string | null; expiresAt: string | null; acknowledgedAt: string | null }
export interface Tracking { announcementId: string; reached: number; acknowledged: number; percent: string; notAcknowledged: Array<{ employmentId: string; employeeNo: string; reminders: number; lastRemindedOn: string | null }> }
export interface AnnouncementWrite {
  companyId: string; title: string; body: string; audienceRule: RuleConditions; requiresAck: boolean; critical: boolean; publishAt: string | null; expiresAt: string | null;
}

export interface Choice { code: string; text: string }
export interface Poll {
  id: string; companyId: string; question: string; status: 'draft' | 'open' | 'closed'; multiple: boolean; anonymous: boolean; closesOn: string; openedAt: string | null;
  options: Choice[]; audienceRule: RuleConditions; rowVersion: number;
}
export interface MyPoll { poll: Poll; voted: boolean }
export interface PollResults {
  pollId: string; anonymous: boolean; shown: boolean; reason: string | null; asked: number; responses: number | null; responseRate: string | null;
  options: Array<{ code: string; text: string; count: number; percent: string }>;
}
export interface PollWrite { companyId: string; question: string; options: Choice[]; multiple: boolean; anonymous: boolean; audienceRule: RuleConditions; closesOn: string }

export const SURVEY_KINDS = ['pulse', 'engagement', 'exit'] as const;
export const QUESTION_TYPES = ['rating', 'choice', 'text'] as const;
export const BREAKDOWNS = ['unit', 'location', 'grade', 'employee_type'] as const;
export interface Question { code: string; text: string; type: (typeof QUESTION_TYPES)[number]; options?: Choice[] }
export interface Survey {
  id: string; companyId: string; kind: string; title: string; status: 'draft' | 'open' | 'closed'; anonymous: boolean; opensOn: string; closesOn: string;
  openedAt: string | null; questions: Question[]; segmentRule: RuleConditions; breakdownBy: string | null; rowVersion: number;
}
export interface SurveyRow { survey: Survey; asked: number; completed: number }
export interface MySurvey { survey: Survey; completed: boolean }
export interface QuestionResult {
  code: string; text: string; type: string; answered: number; average?: string | null; distribution?: Array<{ rating: number; count: number }>;
  options?: Array<{ code: string; text: string; count: number; percent: string }>; comments?: string[] | null;
}
export interface SurveyCell { key: string; label: { code: string; name: Record<string, string> } | null; responses: number; results: QuestionResult[] }
export interface SurveyResults {
  surveyId: string; shown: boolean; reason: string | null; asked: number; responses: number | null; responseRate: string | null; minimumGroup?: number;
  results?: QuestionResult[]; by?: string | null; breakdown?: SurveyCell[] | null; breakdownNote?: string | null;
}
export interface SurveyWrite {
  companyId: string; kind: string; title: string; questions: Question[]; segmentRule: RuleConditions; anonymous: true; opensOn: string; closesOn: string; breakdownBy: string | null;
}

export interface Colleague {
  employmentId: string; name: string | null; nameLocal: string | null; title: string | null; unit: { id: string; code: string; name: Record<string, string> } | null;
  workPhone: string | null; workEmail: string | null;
}
export interface Directory { companyId: string | null; enabled: boolean; more: boolean; people: Colleague[] }

export const engagementApi = {
  directory: (companyId: string, search: string, signal?: AbortSignal) => {
    const query = [companyId ? `companyId=${encodeURIComponent(companyId)}` : '', search ? `search=${encodeURIComponent(search)}` : ''].filter(Boolean).join('&');
    return requestJson<Directory>('GET', `/api/hrm/directory${query ? `?${query}` : ''}`, { ...(signal ? { signal } : {}) });
  },
  announcements: (companyId: string, signal?: AbortSignal) => requestJson<Announcement[]>('GET', `${BASE}/announcements${company(companyId)}`, { ...(signal ? { signal } : {}) }),
  createAnnouncement: (body: AnnouncementWrite) => requestJson<Announcement>('POST', `${BASE}/announcements`, { body }),
  updateAnnouncement: (announcement: string, body: AnnouncementWrite) => requestJson<Announcement>('PUT', `${BASE}/announcements/${id(announcement)}`, { body }),
  publish: (announcement: string) => requestJson<Announcement>('POST', `${BASE}/announcements/${id(announcement)}/publish`),
  withdraw: (announcement: string) => requestJson<Announcement>('POST', `${BASE}/announcements/${id(announcement)}/withdraw`),
  tracking: (announcement: string, signal?: AbortSignal) => requestJson<Tracking>('GET', `${BASE}/announcements/${id(announcement)}/tracking`, { ...(signal ? { signal } : {}) }),
  myAnnouncements: (signal?: AbortSignal) => requestJson<MyAnnouncement[]>('GET', `${BASE}/my/announcements`, { ...(signal ? { signal } : {}) }),
  acknowledge: (announcement: string) => requestJson<{ announcementId: string }>('POST', `${BASE}/my/announcements/${id(announcement)}/acknowledge`),

  polls: (companyId: string, signal?: AbortSignal) => requestJson<Poll[]>('GET', `${BASE}/polls${company(companyId)}`, { ...(signal ? { signal } : {}) }),
  createPoll: (body: PollWrite) => requestJson<Poll>('POST', `${BASE}/polls`, { body }),
  updatePoll: (poll: string, body: PollWrite & { rowVersion: number }) => requestJson<Poll>('PUT', `${BASE}/polls/${id(poll)}`, { body }),
  deletePoll: (poll: string, rowVersion: number) => requestJson<{ id: string }>('DELETE', `${BASE}/polls/${id(poll)}?rowVersion=${rowVersion}`),
  openPoll: (poll: string, rowVersion: number) => requestJson<Poll>('POST', `${BASE}/polls/${id(poll)}/open?rowVersion=${rowVersion}`),
  closePoll: (poll: string) => requestJson<Poll>('POST', `${BASE}/polls/${id(poll)}/close`),
  pollResults: (poll: string, signal?: AbortSignal) => requestJson<PollResults>('GET', `${BASE}/polls/${id(poll)}/results`, { ...(signal ? { signal } : {}) }),
  myPolls: (signal?: AbortSignal) => requestJson<MyPoll[]>('GET', `${BASE}/my/polls`, { ...(signal ? { signal } : {}) }),
  vote: (poll: string, choices: string[]) => requestJson<{ voted: boolean }>('POST', `${BASE}/my/polls/${id(poll)}/vote`, { body: { choices } }),

  surveys: (companyId: string, signal?: AbortSignal) => requestJson<SurveyRow[]>('GET', `${BASE}/surveys${company(companyId)}`, { ...(signal ? { signal } : {}) }),
  createSurvey: (body: SurveyWrite) => requestJson<Survey>('POST', `${BASE}/surveys`, { body }),
  updateSurvey: (survey: string, body: SurveyWrite & { rowVersion: number }) => requestJson<Survey>('PUT', `${BASE}/surveys/${id(survey)}`, { body }),
  deleteSurvey: (survey: string, rowVersion: number) => requestJson<{ id: string }>('DELETE', `${BASE}/surveys/${id(survey)}?rowVersion=${rowVersion}`),
  openSurvey: (survey: string, rowVersion: number) => requestJson<Survey>('POST', `${BASE}/surveys/${id(survey)}/open?rowVersion=${rowVersion}`),
  closeSurvey: (survey: string) => requestJson<Survey>('POST', `${BASE}/surveys/${id(survey)}/close`),
  surveyResults: (survey: string, by: string | null, signal?: AbortSignal) =>
    requestJson<SurveyResults>('GET', `${BASE}/surveys/${id(survey)}/results${by ? `?by=${encodeURIComponent(by)}` : ''}`, { ...(signal ? { signal } : {}) }),
  mySurveys: (signal?: AbortSignal) => requestJson<MySurvey[]>('GET', `${BASE}/my/surveys`, { ...(signal ? { signal } : {}) }),
  respond: (survey: string, answers: Record<string, number | string>) => requestJson<{ completed: boolean }>('POST', `${BASE}/my/surveys/${id(survey)}/respond`, { body: { answers } }),
};
