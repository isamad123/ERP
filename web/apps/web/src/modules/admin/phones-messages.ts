// The texts of the user console's Phones tab (slice S1.61a), registered when the lazily loaded tab loads, so they are not part of the shell's scripts (R-213, R-291).
import en from '@erp/i18n/messages/phones.en.json';
import ur from '@erp/i18n/messages/phones.ur.json';
import { registerMessages } from '@erp/i18n';

registerMessages({ en, ur });
