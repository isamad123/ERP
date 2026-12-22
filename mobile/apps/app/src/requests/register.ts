// Registers the requests function with the shell (slice S1.71a; S1.65c's contract). The screens load when first opened. A helpdesk ticket link (`/helpdesk/<id>`) opens the ticket.
import { createElement } from 'react';
import { offers } from '@erp/mobile-api-client';
import type { OfflineFeature } from '../shell/offlineMatrix';
import type { ShellRuntime } from '../shell/runtime';
import { RequestsController } from './controller';
import type { RequestsScreen as RequestsScreenType } from './screens';

export const requestsOfflineFeatures: readonly OfflineFeature[] = [
  { code: 'requests.new', label: 'req.matrix.new', feature: 'hrm.core', mode: 'queue' },
  { code: 'requests.read', label: 'req.matrix.read', feature: 'hrm.core', mode: 'online_only' },
];

export function registerRequests(runtime: ShellRuntime): RequestsController {
  const controller = new RequestsController({ api: () => runtime.client, store: () => runtime.keyValues, outbox: () => runtime.outboxOrNull, changed: () => runtime.actionsChanged() });
  runtime.screens.register('requests', (id) => {
    // eslint-disable-next-line @typescript-eslint/no-require-imports -- loaded when first opened
    const { RequestsScreen } = require('./screens') as { RequestsScreen: typeof RequestsScreenType };
    return createElement(RequestsScreen, { controller, initial: id, helpdesk: offers(runtime.policyView, 'hrm.relations'), key: id ?? 'all' });
  });
  return controller;
}
