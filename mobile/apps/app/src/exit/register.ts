// Registers the exit function with the shell (slice S1.71c; S1.65c's contract). The screens load when first opened; nothing of an exit works, waits or is kept without a connection.
import { createElement } from 'react';
import type { ProofController } from '../files/proof';
import type { OfflineFeature } from '../shell/offlineMatrix';
import type { ShellRuntime } from '../shell/runtime';
import { ExitController } from './controller';
import type { ExitScreen as ExitScreenType } from './screens';

export const exitOfflineFeatures: readonly OfflineFeature[] = [{ code: 'exit', label: 'nav.exit', feature: 'hrm.core', mode: 'online_only' }];

export function registerExit(runtime: ShellRuntime, proof: ProofController): ExitController {
  const controller = new ExitController(() => runtime.client);
  runtime.screens.register('exit', (id) => {
    // eslint-disable-next-line @typescript-eslint/no-require-imports -- loaded when first opened
    const { ExitScreen } = require('./screens') as { ExitScreen: typeof ExitScreenType };
    return createElement(ExitScreen, { controller, proof, asked: id ?? null, onLetters: () => runtime.open('/me/letters') });
  });
  return controller;
}
