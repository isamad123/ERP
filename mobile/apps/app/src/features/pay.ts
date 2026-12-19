// The person's own pay (S1.68d: payslips, year to date, salary history, loans, expenses, tax certificates) as a feature of the build (S1.78c item 8).
import { payOfflineFeatures, registerPay } from '../pay/register';
import type { AppFeature } from './types';

export const feature: AppFeature = {
  code: 'pay',
  register: (shell, p) => void registerPay(shell, { clock: p.clock, files: p.files }),
  offline: payOfflineFeatures,
};
