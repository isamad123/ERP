// Registers the benefits and tax-declaration functions with the shell (slice S1.71b; S1.65c's contract). The Services menu's `benefits` and `tax` destinations (licence `hrm.payroll`,
// trusted function `payslip`, as pay) open one screen. The screens load when first opened (R-1490).
import { createElement } from 'react';
import type { OfflineFeature } from '../shell/offlineMatrix';
import type { ShellRuntime } from '../shell/runtime';
import { BenefitsController } from './controller';
import type { BenefitsScreen as BenefitsScreenType } from './screens';

/** What works without a connection (MD-08, OFF-01): nothing; the data is pay-class and is never kept on the phone. Submitting a declaration needs the server. */
export const benefitsOfflineFeatures: readonly OfflineFeature[] = [
  { code: 'benefits.read', label: 'bn.matrix.read', feature: 'hrm.payroll', mode: 'online_only' },
  { code: 'tax.submit', label: 'bn.matrix.submit', feature: 'hrm.payroll', mode: 'online_only' },
];

export function registerBenefits(runtime: ShellRuntime): BenefitsController {
  const controller = new BenefitsController(() => runtime.client);
  for (const code of ['benefits', 'tax'] as const) {
    runtime.screens.register(code, () => {
      // eslint-disable-next-line @typescript-eslint/no-require-imports -- loaded when first opened
      const { BenefitsScreen } = require('./screens') as { BenefitsScreen: typeof BenefitsScreenType };
      return createElement(BenefitsScreen, { controller, initial: code });
    });
  }
  return controller;
}
