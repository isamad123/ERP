// Registers the requests function with the shell (slice S1.71a; S1.65c's contract). The screens load when first opened. A helpdesk ticket link (`/helpdesk/<id>`) opens the ticket.
import { createElement } from 'react';
import { offers } from '@erp/mobile-api-client';
import { makeProof } from '../files/makeProof';
import type { FilePort } from '../files/port';
import type { OfflineFeature } from '../shell/offlineMatrix';
import type { ShellRuntime } from '../shell/runtime';
import { RequestsController } from './controller';
import type { RequestsScreen as RequestsScreenType } from './screens';
import type { AskedScreen as AskedScreenType } from '../shell/questions';

export const requestsOfflineFeatures: readonly OfflineFeature[] = [
  { code: 'requests.new', label: 'req.matrix.new', feature: 'hrm.core', mode: 'queue' },
  { code: 'requests.read', label: 'req.matrix.read', feature: 'hrm.core', mode: 'online_only' },
];

export function registerRequests(runtime: ShellRuntime, files?: FilePort): RequestsController {
  const controller = new RequestsController({ api: () => runtime.client, store: () => runtime.keyValues, outbox: () => runtime.outboxOrNull, changed: () => runtime.actionsChanged() });
  const proof = files ? makeProof(runtime, files) : undefined;
  runtime.screens.register('requests', (id) => {
    // eslint-disable-next-line @typescript-eslint/no-require-imports -- loaded when first opened
    const { RequestsScreen } = require('./screens') as { RequestsScreen: typeof RequestsScreenType };
    return createElement(RequestsScreen, { controller, proof, initial: id, helpdesk: offers(runtime.policyView, 'hrm.relations'), onAsked: () => runtime.open('/sent-requests'), key: id ?? 'all' });
  });
  // S1.71d: the person's requests that wait for an answer to an approver's question (the notice's link and the home card open it).
  runtime.screens.register('requests.sent', (id) => {
    // eslint-disable-next-line @typescript-eslint/no-require-imports -- loaded when first opened
    const { AskedScreen } = require('../shell/questions') as { AskedScreen: typeof AskedScreenType };
    return createElement(AskedScreen, { api: () => runtime.client, id, key: id ?? 'all' });
  });
  return controller;
}
