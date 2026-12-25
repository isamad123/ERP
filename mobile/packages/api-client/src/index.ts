// The client layer's front door. A module is exported whole (`export *`): naming every member again cost about 35 KB of the app's Hermes bundle (S1.71c, R-1741). When two
// modules have a name in common the type check fails: name the winner here (the lines without `as`) and give the other one a name of its own (`as`). S1.76a fixes: the last five too.
export { progressGaps } from './tasks.ts';
export type { AnswerValue } from './performance.ts';
export type { Question } from './jobs.ts';
export * from './client.ts';
export * from './errors.ts';
export * from './fetchTransport.ts';
export * from './sync.ts';
export * from './uploads.ts';
export type * from './types.ts';
export * from './setup.ts';
export * from './policy.ts';
export * from './lock.ts';
export * from './wipe.ts';
export * from './outbox.ts';
export * from './store.ts';
export * from './syncStatus.ts';
export * from './evidence.ts';
export * from './coordinator.ts';
export * from './push.ts';
export * from './attendance.ts';
export * from './leave.ts';
export * from './base64.ts';
export * from './profile.ts';
export * from './documents.ts';
export * from './tasks.ts';
export * from './taskEvidence.ts';
export * from './pay.ts';
export * from './learning.ts';
export type { Enrolled as EnrolmentAnswer, Requirement as TrainingRequirement, SessionSummary as LearningSessionSummary } from './learning.ts';
export * from './performance.ts';
export { progressGaps as goalProgressGaps } from './performance.ts';
export type {
  Answers as ReviewAnswers, AnswerValue as ReviewAnswerValue, BlockKind as ReviewBlockKind, FormBlock as ReviewBlock, Goal as PerformanceGoal, MyResult as MyReviewResult, ProgressGap as GoalProgressGap,
} from './performance.ts';
export * from './jobs.ts';
export type { AnswerValue as JobAnswerValue, Question as JobQuestion } from './jobs.ts';
export * from './benefits.ts';
export type { Declaration as TaxDeclaration, DeclarationLine as TaxDeclarationLine } from './benefits.ts';
export * from './workspace.ts';
export { reasonOf } from './read.ts';
export * from './requests.ts';
export * from './news.ts';
export type { Question as SurveyQuestion } from './news.ts';
export * from './directory.ts';
export * from './exit.ts';
export * from './cases.ts';
export * from './assets.ts';
