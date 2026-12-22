// Registers the staff directory with the shell (slice S1.71a; S1.65c's contract). The screen loads when first opened.
import { createElement } from 'react';
import type { OfflineFeature } from '../shell/offlineMatrix';
import type { ShellRuntime } from '../shell/runtime';
import { DirectoryController } from './controller';
import type { DirectoryScreen as DirectoryScreenType } from './screens';

export const directoryOfflineFeatures: readonly OfflineFeature[] = [{ code: 'directory.read', label: 'dr.matrix.read', feature: 'hrm.relations', mode: 'read_only' }];

export function registerDirectory(runtime: ShellRuntime): DirectoryController {
  const controller = new DirectoryController({ api: () => runtime.client, store: () => runtime.keyValues });
  runtime.screens.register('directory', () => {
    // eslint-disable-next-line @typescript-eslint/no-require-imports -- loaded when first opened
    const { DirectoryScreen } = require('./screens') as { DirectoryScreen: typeof DirectoryScreenType };
    return createElement(DirectoryScreen, { controller });
  });
  return controller;
}
