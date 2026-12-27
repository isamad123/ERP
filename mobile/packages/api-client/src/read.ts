// The small readers the functions of slice S1.71a share: an answer is data from the server, read member by member, and anything missing or of the wrong kind is absent, never guessed.
import type { ApiClient } from './client.ts';
export const str = (v: unknown): string | null => (typeof v === 'string' && v.length > 0 ? v : null);
export const num = (v: unknown): number | null => (typeof v === 'number' && Number.isFinite(v) ? v : null);
export const yes = (v: unknown): boolean => v === true;
export const obj = (v: unknown): Record<string, unknown> => (typeof v === 'object' && v !== null && !Array.isArray(v) ? (v as Record<string, unknown>) : {});
export const list = (v: unknown): Record<string, unknown>[] => (Array.isArray(v) ? v.filter((x): x is Record<string, unknown> => typeof x === 'object' && x !== null) : []);
export const names = (v: unknown): Record<string, string> => Object.fromEntries(Object.entries(obj(v)).filter((e): e is [string, string] => typeof e[1] === 'string'));

/** The last part of an error code when it is one the screens have words for, else `generic`. */
export function reasonOf(code: string | null, known: readonly string[]): string {
  const last = (code ?? '').split('.').pop() ?? '';
  return known.includes(last) ? last : 'generic';
}

// ------------------------------------------------------------------ an approver's question and the requester's answer (slice S1.71d, R-2644; FR-KRN-WFL-07). Online only: nothing is queued or kept.
export interface QuestionEntry {
  answer: boolean;
  text: string;
  at: string;
}

/** The questions and answers of a request's history, oldest first as the server sends them; nothing else of the history is read. */
export function readQuestions(history: unknown): QuestionEntry[] {
  return list(history).flatMap((h) => {
    const answer = h.event === 'info_answered';
    const text = answer || h.event === 'info_requested' ? str(obj(h.details)[answer ? 'answer' : 'question']) : null;
    return text ? [{ answer, text, at: str(h.at) ?? '' }] : [];
  });
}

export async function askQuestion(api: ApiClient, taskId: string, question: string): Promise<void> {
  await api.json('POST', `/api/wf/tasks/${encodeURIComponent(taskId)}/ask`, { question: question.trim() });
}

export interface AskedRequest {
  id: string;
  title: Record<string, string>;
  questions: { text: string; at: string }[];
}

/** The person's own requests with a question that waits. A server that does not know `openQuestion` answers all open requests; those without a question are left out here. */
export async function fetchAskedRequests(api: ApiClient): Promise<AskedRequest[]> {
  return list((await api.json('GET', '/api/wf/my-requests?openQuestion=true')).body)
    .map((r) => ({ id: str(r.id) ?? '', title: names(r.title), questions: list(r.questions).map((q) => ({ text: str(q.question) ?? '', at: str(q.askedAt) ?? '' })) }))
    .filter((r) => r.questions.length > 0);
}

export async function answerQuestion(api: ApiClient, instanceId: string, answer: string): Promise<void> {
  await api.json('POST', `/api/wf/instances/${encodeURIComponent(instanceId)}/answer`, { answer });
}

/** Read after a reply was lost: is the answer in the request's history? */
export async function fetchQuestions(api: ApiClient, instanceId: string): Promise<QuestionEntry[]> {
  return readQuestions(obj((await api.json('GET', `/api/wf/instances/${encodeURIComponent(instanceId)}`)).body).history);
}
