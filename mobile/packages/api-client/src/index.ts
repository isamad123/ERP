// The client layer's front door. A module is exported whole (`export *`): naming every member again cost about 35 KB of the app's Hermes bundle (S1.71c, R-1741). Only a module whose
// names meet another module's lists its members, with the other name for the one that would clash; the type check fails when two modules meet.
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
export {
  checkEnrolment, fetchCatalogue, fetchMyCertifications, fetchMyLearning, fetchMyRequirements, LearningCache, learningChip, learningReasonCode, readCatalogue, readCertifications, readMyLearning, readRequirements,
  requestEnrolment, withdrawEnrolment,
} from './learning.ts';
export type {
  CatalogueCourse, Certification, Enrolled as EnrolmentAnswer, EnrolmentCheck, LearningKept, LearningRecord, MyEnrolment, MyLearning, Requirement as TrainingRequirement,
  SessionSummary as LearningSessionSummary,
} from './learning.ts';
export {
  acknowledgeResult, declineReview, fetchMyCycles, fetchMyGoals, fetchMyResult, fetchMyReviews, fetchReviewForm, goalChip, missingAnswers, performanceReasonCode, progressBody, progressGaps as goalProgressGaps,
  readReviewForm, recordProgress, reviewChip, ReviewDrafts, saveReviewAnswers, submitReview,
} from './performance.ts';
export type {
  Answers as ReviewAnswers, AnswerValue as ReviewAnswerValue, BlockKind as ReviewBlockKind, FormBlock as ReviewBlock, Goal as PerformanceGoal, GoalProgressInput, MyCycle, MyResult as MyReviewResult,
  ProgressGap as GoalProgressGap, ReviewDraft, ReviewForm, ReviewTask,
} from './performance.ts';
export { applicationChip, applyGaps, applyToPosting, fetchMyApplications, fetchPosting, fetchPostings, jobsReasonCode, plainLines, readPostingDetail, withdrawApplication } from './jobs.ts';
export type { AnswerValue as JobAnswerValue, ApplyGap, ApplyInput, MyApplication, PostingDetail, PostingPage, PostingRow, Question as JobQuestion } from './jobs.ts';
export { claimChip, declarationChip, exactMoneyJson, fetchMyBenefits, fetchMyDeclarations, readDeclarations, readMyBenefits, submitDeclaration } from './benefits.ts';
export type { BenefitClaim, BenefitEnrolment, Declaration as TaxDeclaration, DeclarationLine as TaxDeclarationLine, MyBenefits, MyDeclarations } from './benefits.ts';
export * from './workspace.ts';
export { reasonOf } from './read.ts';
export * from './requests.ts';
export {
  acknowledgeAnnouncement, acknowledgePublication, AnnouncementCache, fetchAnnouncements, fetchMyPolls, fetchMyPublications, fetchMySurveys, respondSurvey, vote,
} from './news.ts';
export type { Announcement, Choice, Poll, Publication, Question as SurveyQuestion, Survey } from './news.ts';
export * from './directory.ts';
export * from './exit.ts';
export * from './cases.ts';
export * from './assets.ts';
