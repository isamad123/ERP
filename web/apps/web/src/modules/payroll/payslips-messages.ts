// The texts of the payslip and payroll report screens (slice S1.40b), registered when a lazily loaded screen loads, so they are not part of the shell's scripts (R-213).
import en from '@erp/i18n/messages/payslips.en.json';
import ur from '@erp/i18n/messages/payslips.ur.json';
import { registerMessages } from '@erp/i18n';

registerMessages({ en, ur });
