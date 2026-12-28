// The texts of the project timesheets (slice S1.90), registered when a lazily loaded screen loads, so they are not part of the shell's scripts (R-213).
import en from '@erp/i18n/messages/timesheets.en.json';
import ur from '@erp/i18n/messages/timesheets.ur.json';
import { registerMessages } from '@erp/i18n';

registerMessages({ en, ur });
