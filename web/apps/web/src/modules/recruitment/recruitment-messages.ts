// The texts of the careers page and the recruitment screens (slice S1.66a), registered when a lazily loaded page loads, so they are not part of the shell's scripts (R-213).
import en from '@erp/i18n/messages/recruitment.en.json';
import ur from '@erp/i18n/messages/recruitment.ur.json';
import { registerMessages } from '@erp/i18n';

registerMessages({ en, ur });
