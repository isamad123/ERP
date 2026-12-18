// Registers the internal-jobs function with the shell (slice S1.71b; S1.65c's contract). The Services menu's `jobs` destination (licence `hrm.recruitment`) opens it; it is hidden when
// recruitment is not licensed. The screens load when first opened (R-1490).
import { createElement } from 'react';
import type { OfflineFeature } from '../shell/offlineMatrix';
import type { ShellRuntime } from '../shell/runtime';
import { JobsController } from './controller';
import type { JobsScreen as JobsScreenType } from './screens';

/** What works without a connection (OFF-01): nothing. The postings, the application and the withdrawal are the company's server's; applying needs a connection. */
export const jobsOfflineFeatures: readonly OfflineFeature[] = [
  { code: 'jobs.browse', label: 'jb.matrix.browse', feature: 'hrm.recruitment', mode: 'online_only' },
  { code: 'jobs.apply', label: 'jb.matrix.apply', feature: 'hrm.recruitment', mode: 'online_only' },
];

export function registerJobs(runtime: ShellRuntime): JobsController {
  const controller = new JobsController(() => runtime.client);
  runtime.screens.register('jobs', () => {
    // eslint-disable-next-line @typescript-eslint/no-require-imports -- loaded when first opened
    const { JobsScreen } = require('./screens') as { JobsScreen: typeof JobsScreenType };
    return createElement(JobsScreen, { controller });
  });
  return controller;
}
