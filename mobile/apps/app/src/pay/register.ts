// Registers the pay function with the shell (slice S1.68d; S1.65c's contract: a slice registers its screens, its offline behaviour and its home card, never a new shell). The Services menu's
// `payslips` destination (licence `hrm.payroll`, trusted function `payslip`) opens it. The screens load when first opened (R-1119, R-1216): the bundle's start-up work stays where it was.
import { createElement } from 'react';
import type { Clock } from '@erp/mobile-api-client';
import type { FilePort } from '../files/port';
import type { OfflineFeature } from '../shell/offlineMatrix';
import type { ShellRuntime } from '../shell/runtime';
import { PayController } from './controller';
import type { PayScreen as PayScreenType } from './screens';

/**
 * What works without a connection (MD-08, MD-27, OFF-01): nothing of pay by default. Only where the company set `hrm.mobile.cache_payroll_minutes` is the last summary shown for those
 * minutes; a payslip or certificate file always needs the server (and a fresh proof).
 */
export const payOfflineFeatures: readonly OfflineFeature[] = [
  { code: 'pay.summary', label: 'py.matrix.summary', feature: 'hrm.payroll', mode: 'online_only' },
  { code: 'pay.files', label: 'py.matrix.files', feature: 'hrm.payroll', mode: 'online_only' },
];

export function registerPay(runtime: ShellRuntime, deps: { clock: Clock; files: FilePort }): PayController {
  const controller = new PayController({ api: () => runtime.client, store: () => runtime.keyValues, clock: deps.clock, files: deps.files });
  runtime.screens.register('payslips', (id) => {
    // eslint-disable-next-line @typescript-eslint/no-require-imports -- loaded when first opened
    const { PayScreen } = require('./screens') as { PayScreen: typeof PayScreenType };
    return createElement(PayScreen, { controller, clock: deps.clock, initial: id });
  });
  return controller;
}
