// The texts of the announcement, poll and survey screens (slice S1.72f), registered when a lazily loaded screen loads, so they are not part of the shell's scripts (R-213).
import en from '@erp/i18n/messages/engagement.en.json';
import ur from '@erp/i18n/messages/engagement.ur.json';
import { registerMessages } from '@erp/i18n';

registerMessages({ en, ur });
