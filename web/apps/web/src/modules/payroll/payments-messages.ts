// The texts of the payment screens (slice S1.40a), registered when the lazily loaded screen loads, so they are not part of the shell's scripts (R-213).
import en from '@erp/i18n/messages/payments.en.json';
import ur from '@erp/i18n/messages/payments.ur.json';
import { registerMessages } from '@erp/i18n';

registerMessages({ en, ur });
