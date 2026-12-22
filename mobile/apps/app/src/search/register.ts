// Registers global search with the shell (slice S1.71a; S1.65c's contract). Recent searches are in the encrypted store, so sign-out and wipe erase them.
import { createElement } from 'react';
import type { OfflineFeature } from '../shell/offlineMatrix';
import type { ShellRuntime } from '../shell/runtime';
import { SearchController } from './controller';
import type { SearchScreen as SearchScreenType } from './screens';

export const searchOfflineFeatures: readonly OfflineFeature[] = [{ code: 'search', label: 'fnd.matrix', feature: 'hrm.core', mode: 'online_only' }];

export function registerSearch(runtime: ShellRuntime): SearchController {
  const controller = new SearchController({ api: () => runtime.client, store: () => runtime.keyValues, open: (link) => runtime.open(link) });
  runtime.screens.register('search', () => {
    // eslint-disable-next-line @typescript-eslint/no-require-imports -- loaded when first opened
    const { SearchScreen } = require('./screens') as { SearchScreen: typeof SearchScreenType };
    return createElement(SearchScreen, { controller });
  });
  return controller;
}
