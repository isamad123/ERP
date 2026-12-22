// Registers announcements, polls, surveys and policies with the shell (slice S1.71a; S1.65c's contract). `announcements.polls`, `.surveys` and `.policies` are the targets of the links a
// notice carries. Polls, surveys and announcements belong to the employee-relations licence; policies to HR.
import { createElement } from 'react';
import { offers } from '@erp/mobile-api-client';
import type { OfflineFeature } from '../shell/offlineMatrix';
import type { ShellRuntime } from '../shell/runtime';
import { NewsController } from './controller';
import type { NewsScreen as NewsScreenType, NewsTab } from './screens';

export const newsOfflineFeatures: readonly OfflineFeature[] = [
  { code: 'announcements.read', label: 'nw.matrix.read', feature: 'hrm.relations', mode: 'read_only' },
  { code: 'announcements.act', label: 'nw.matrix.act', feature: 'hrm.core', mode: 'online_only' },
];

export function registerNews(runtime: ShellRuntime): NewsController {
  const controller = new NewsController({ api: () => runtime.client, store: () => runtime.keyValues });
  const screens: readonly [string, NewsTab][] = [['announcements', 'news'], ['announcements.polls', 'polls'], ['announcements.surveys', 'surveys'], ['announcements.policies', 'policies']];
  for (const [code, tab] of screens) {
    runtime.screens.register(code, (id) => {
      // eslint-disable-next-line @typescript-eslint/no-require-imports -- loaded when first opened
      const { NewsScreen } = require('./screens') as { NewsScreen: typeof NewsScreenType };
      return createElement(NewsScreen, { controller, engagement: offers(runtime.policyView, 'hrm.relations'), initialTab: tab, initial: id, key: `${code}.${id ?? ''}` });
    });
  }
  return controller;
}
