// Hand-written client of the form designer and response services (slice S1.48b; FR-HRM-PRF-03, FR-HRM-ONB-12, GHR-02, GHR-06). The list of forms is the generated read (HR only);
// everything that changes a form or a response goes through these endpoints, which check the rules again and show a person only the sections of their own role. Texts in answers
// are server keys, shown through `useText().server(key)`. The score is a rating (personal data): an answer for a caller whose role does not open it has no `score`.
import { requestJson } from './client';

const enc = encodeURIComponent;

export type BlockKind = 'section' | 'text' | 'long_text' | 'choice' | 'multi_choice' | 'yes_no' | 'number' | 'rating' | 'competency';
export type Role = 'employee' | 'manager' | 'hr';
export type Labels = Record<string, string>;

export interface FormScale { code: string; name: Labels; min: number; max: number }
export interface FormOption { code: string; label: Labels }
export interface FormBlock {
  id: string; kind: BlockKind; label: Labels; help?: Labels; mandatory?: boolean; access?: Role[]; scale?: string | null; weight?: number | string | null;
  min?: number | string | null; max?: number | string | null; options?: FormOption[];
}
export interface FormSchema { scales: FormScale[]; blocks: FormBlock[] }

export interface FormRow { id: string; companyId: string; code: string; nameI18n: Labels; purpose: string; isActive: boolean; activeVersionId: string | null; rowVersion: number }
export interface FormVersionRow { id: string; version: number; status: 'draft' | 'active' | 'retired'; schema: FormSchema; rowVersion: number }
export interface FormDetail extends FormRow { versions: FormVersionRow[] }

/** A version as one role sees it (the preview, and `form` of a response). */
export interface FormView { id: string; formId: string; code: string; nameI18n: Labels; purpose: string; version: number; status: string; roles: Role[]; scales: FormScale[]; blocks: FormBlock[] }

export type AnswerValue = string | number | boolean | string[] | { rating?: number | null; comment?: string | null } | null;
export type Answers = Record<string, AnswerValue>;

export interface ResponseRow {
  id: string; status: 'draft' | 'submitted' | 'locked'; formVersionId: string; subjectEmploymentId: string; respondentEmploymentId: string | null;
  contextType: string; contextId: string; submittedAt: string | null; score?: number | null;
  /** Whose form it is (G30), and whether that is the reader. */
  employeeNo?: string | null; mine?: boolean;
}
export interface ResponseDetail extends ResponseRow {
  rowVersion: number; canEdit: boolean; answers: Answers; form: FormView;
  /** G30: the probation review this form belongs to, the questions HR may answer now in a form somebody else writes, and whether HR may begin one of its own instead (R-3703). */
  probationId?: string | null; hrQuestions?: string[]; mayBeginAnew?: boolean;
}

export const formsApi = {
  list: (companyId: string, signal?: AbortSignal) =>
    requestJson<{ items: FormRow[] }>('GET', `/api/hrm/form-definitions?companyId=${enc(companyId)}&limit=200`, { signal }).then((r) => r.items),
  create: (v: { companyId: string; code: string; nameI18n: Labels; purpose: string }) => requestJson<FormRow>('POST', '/api/hrm/forms', { body: v }),
  detail: (id: string, signal?: AbortSignal) => requestJson<FormDetail>('GET', `/api/hrm/forms/${id}/detail`, { signal }),
  retire: (id: string) => requestJson<FormRow>('POST', `/api/hrm/forms/${id}/retire`, { body: {} }),
  newVersion: (id: string) => requestJson<{ id: string; version: number }>('POST', `/api/hrm/forms/${id}/versions`, { body: {} }),
  saveSchema: (versionId: string, schema: FormSchema, rowVersion: number) =>
    requestJson<{ id: string; rowVersion: number }>('PUT', `/api/hrm/form-versions/${versionId}/schema`, { body: { schema, rowVersion } }),
  publish: (versionId: string) => requestJson<{ id: string; version: number }>('POST', `/api/hrm/form-versions/${versionId}/publish`, { body: {} }),
  preview: (versionId: string, roles: Role[], signal?: AbortSignal) =>
    requestJson<FormView>('GET', `/api/hrm/form-versions/${versionId}/preview?roles=${roles.map(enc).join(',')}`, { signal }),
  mine: (signal?: AbortSignal) => requestJson<{ items: ResponseRow[] }>('GET', '/api/hrm/form-responses/mine', { signal }).then((r) => r.items),
  response: (id: string, signal?: AbortSignal) => requestJson<ResponseDetail>('GET', `/api/hrm/form-responses/${id}/detail`, { signal }),
  saveAnswers: (id: string, answers: Answers, rowVersion: number) =>
    requestJson<{ id: string; status: string; rowVersion: number }>('PUT', `/api/hrm/form-responses/${id}/answers`, { body: { answers, rowVersion } }),
  submit: (id: string) => requestJson<{ id: string; status: string }>('POST', `/api/hrm/form-responses/${id}/submit`, { body: {} }),
};
