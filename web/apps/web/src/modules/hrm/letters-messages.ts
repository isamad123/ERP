// The texts of the letter screens (slice S1.24b), registered when a lazily loaded screen loads, so they are not part of the shell's scripts (R-213).
import en from '@erp/i18n/messages/letters.en.json';
import ur from '@erp/i18n/messages/letters.ur.json';
import { registerMessages } from '@erp/i18n';

registerMessages({ en, ur });
