// Registers the learning function with the shell (slice S1.71b; S1.65c's contract: a slice registers its screens, its offline behaviour and its home card, never a new shell). The
// Services menu's `learning` destination (licence `hrm.learning`) opens it. The screens load when first opened (R-1490): the bundle's start-up work stays where it was.
import { createElement } from 'react';
import type { Clock } from '@erp/mobile-api-client';
import type { OfflineFeature } from '../shell/offlineMatrix';
import type { ShellRuntime } from '../shell/runtime';
import { LearningController } from './controller';
import type { LearningScreen as LearningScreenType } from './screens';

/** What works without a connection (MD-08, OFF-01): the last read of the person's training, enrolments, certificates and records; the catalogue, enrolling and withdrawing need the server. */
export const learningOfflineFeatures: readonly OfflineFeature[] = [
  { code: 'learning.read', label: 'ln.matrix.read', feature: 'hrm.learning', mode: 'read_only' },
  { code: 'learning.enrol', label: 'ln.matrix.enrol', feature: 'hrm.learning', mode: 'online_only' },
];

export function registerLearning(runtime: ShellRuntime, deps: { clock: Clock }): LearningController {
  const controller = new LearningController({ api: () => runtime.client, store: () => runtime.keyValues, clock: deps.clock });
  runtime.screens.register('learning', () => {
    // eslint-disable-next-line @typescript-eslint/no-require-imports -- loaded when first opened
    const { LearningScreen } = require('./screens') as { LearningScreen: typeof LearningScreenType };
    return createElement(LearningScreen, { controller });
  });
  return controller;
}
