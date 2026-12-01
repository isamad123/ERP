// The texts of the compliance screens (slice S1.46a), registered when the lazily loaded screen loads, so they are not part of the shell's scripts (R-213).
import en from '@erp/i18n/messages/compliance.en.json';
import ur from '@erp/i18n/messages/compliance.ur.json';
import { registerMessages } from '@erp/i18n';

registerMessages({ en, ur });
