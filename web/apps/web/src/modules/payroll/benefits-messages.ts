// The texts of the benefit and allowance screens (slice S1.44a), registered when the lazily loaded screens load, so they are not part of the shell's scripts (R-213).
import en from '@erp/i18n/messages/benefits.en.json';
import ur from '@erp/i18n/messages/benefits.ur.json';
import { registerMessages } from '@erp/i18n';

registerMessages({ en, ur });
