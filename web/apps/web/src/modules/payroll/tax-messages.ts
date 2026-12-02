// The texts of the income tax screens (slice S1.36b), registered when a lazily loaded tax screen loads, so they are not part of the shell's scripts (R-213).
import en from '@erp/i18n/messages/tax.en.json';
import ur from '@erp/i18n/messages/tax.ur.json';
import { registerMessages } from '@erp/i18n';

registerMessages({ en, ur });
