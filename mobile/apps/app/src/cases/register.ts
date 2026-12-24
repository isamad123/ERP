// Registers the person's own grievances with the shell (slice S1.71c; S1.65c's contract). The screen loads when first opened; it takes no id (a link never opens a case on the phone) and gets no
// store and no outbox (R-1744).
import { createElement } from 'react';
import type { OfflineFeature } from '../shell/offlineMatrix';
import type { ShellRuntime } from '../shell/runtime';
import { CasesController } from './controller';
import type { CasesScreen as CasesScreenType } from './screens';

export const casesOfflineFeatures: readonly OfflineFeature[] = [{ code: 'cases', label: 'nav.cases', feature: 'hrm.relations', mode: 'online_only' }];

export function registerCases(runtime: ShellRuntime): CasesController {
  const controller = new CasesController(() => runtime.client);
  runtime.screens.register('cases', () => {
    // eslint-disable-next-line @typescript-eslint/no-require-imports -- loaded when first opened
    const { CasesScreen } = require('./screens') as { CasesScreen: typeof CasesScreenType };
    return createElement(CasesScreen, { controller });
  });
  return controller;
}
