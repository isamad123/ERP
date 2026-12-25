// What publishing a draft changes against the version in force (S1.74d2; FR-ADM-NAV-04, FR-ADM-NAV-07, R-2082). The server makes the
// summary and stores the same one with the change; the screens only show it.
import { requestJson } from './client';
import type { Names } from './workflow';

export interface VersionChange { path: string; before: string | null; after: string | null }
export interface VersionChangeSummary { against: number | null; changes: VersionChange[]; more: boolean }

const PLACES = { route: '/api/wf/versions/', template: '/api/doc/templates/versions/', policy: '/api/hrm/policy-versions/' } as const;
export type PublishedKind = keyof typeof PLACES;

export const versionChanges = (kind: PublishedKind, versionId: string) => requestJson<VersionChangeSummary>('GET', `${PLACES[kind]}${encodeURIComponent(versionId)}/changes`);

// What uses an object, before it is changed or retired (FR-ADM-NAV-06, R-2192): uses the person may not read are counted without a name.
export interface DependencyUse { usedBy: string; count: number; names: Names[] }

const OWNERS = { role: '/api/iam/roles/', group: '/api/iam/user-groups/', field: '/api/cfg/custom-fields/', list: '/api/cfg/option-lists/', template: '/api/doc/templates/', policy: '/api/hrm/policies/' } as const;
export type UsedKind = keyof typeof OWNERS;

export const usesOf = (kind: UsedKind, id: string) => requestJson<DependencyUse[]>('GET', `${OWNERS[kind]}${encodeURIComponent(id)}/uses`);
