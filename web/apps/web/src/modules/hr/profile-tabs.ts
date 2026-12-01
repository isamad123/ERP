// The places for tabs that later slices add to the employee profile (slice S1.21a, ruling Q2): documents and letters (S1.24), the checklist progress card (S1.25), self-service and others. A slice registers
// its tab here, from its own lazily loaded module, with the permission that shows it; the profile draws registered tabs after its own, in the order of registration. No tab is registered by S1.21.
import type { ReactNode } from 'react';

export interface ProfileContext { employmentId: string; personId: string; companyId: string }
export interface ProfileTabDef {
  id: string;
  /** The tab's title, already in the person's language (the registering module owns the text). */
  title: () => string;
  /** The permission that shows the tab; the server still decides what it holds. */
  permission: string;
  render: (context: ProfileContext) => ReactNode;
}

const registered: ProfileTabDef[] = [];

export function registerProfileTab(tab: ProfileTabDef): void {
  const at = registered.findIndex((t) => t.id === tab.id);
  if (at >= 0) registered[at] = tab;
  else registered.push(tab);
}

export const profileTabs = (): readonly ProfileTabDef[] => registered;
