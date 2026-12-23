// Registers the person's own assets with the shell (slice S1.71c; S1.65c's contract). The screen loads when first opened; everything needs a connection.
import { createElement } from 'react';
import type { OfflineFeature } from '../shell/offlineMatrix';
import type { ShellRuntime } from '../shell/runtime';
import { AssetsController } from './controller';
import type { AssetsScreen as AssetsScreenType } from './screens';

export const assetsOfflineFeatures: readonly OfflineFeature[] = [{ code: 'assets', label: 'nav.assets', feature: 'hrm.relations', mode: 'online_only' }];

export function registerAssets(runtime: ShellRuntime): AssetsController {
  const controller = new AssetsController(() => runtime.client);
  runtime.screens.register('assets', () => {
    // eslint-disable-next-line @typescript-eslint/no-require-imports -- loaded when first opened
    const { AssetsScreen } = require('./screens') as { AssetsScreen: typeof AssetsScreenType };
    return createElement(AssetsScreen, { controller });
  });
  return controller;
}
