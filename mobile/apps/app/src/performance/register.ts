// Registers the performance function with the shell (slice S1.71b; S1.65c's contract: a slice registers its screens, its offline behaviour and its home card, never a new shell). The
// Services menu's `performance` destination (licence `hrm.performance`) opens it. The screens load when first opened (R-1490).
import { createElement } from 'react';
import type { Clock } from '@erp/mobile-api-client';
import type { OfflineFeature } from '../shell/offlineMatrix';
import type { ShellRuntime } from '../shell/runtime';
import { PerformanceController } from './controller';
import type { PerformanceScreen as PerformanceScreenType } from './screens';

/**
 * What works without a connection (MD-08, OFF-01): a review's typed answers are kept on the phone as a draft; goals, reviews, results, sending and progress updates need the company's
 * server (it holds the rules, the anonymity and the release of results).
 */
export const performanceOfflineFeatures: readonly OfflineFeature[] = [
  { code: 'performance.draft', label: 'prf.matrix.draft', feature: 'hrm.performance', mode: 'full' },
  { code: 'performance.read', label: 'prf.matrix.read', feature: 'hrm.performance', mode: 'online_only' },
  { code: 'performance.send', label: 'prf.matrix.send', feature: 'hrm.performance', mode: 'online_only' },
];

export function registerPerformance(runtime: ShellRuntime, deps: { clock: Clock }): PerformanceController {
  const controller = new PerformanceController({ api: () => runtime.client, store: () => runtime.keyValues, clock: deps.clock });
  runtime.screens.register('performance', () => {
    // eslint-disable-next-line @typescript-eslint/no-require-imports -- loaded when first opened
    const { PerformanceScreen } = require('./screens') as { PerformanceScreen: typeof PerformanceScreenType };
    return createElement(PerformanceScreen, { controller });
  });
  return controller;
}
