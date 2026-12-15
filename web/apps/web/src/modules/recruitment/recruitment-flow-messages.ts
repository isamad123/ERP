// The texts of the recruitment pipeline screens (slice S1.66b), registered when a lazily loaded screen loads, so they are not part of the shell's scripts (R-213).
import en from '@erp/i18n/messages/recruitmentFlow.en.json';
import ur from '@erp/i18n/messages/recruitmentFlow.ur.json';
import { registerMessages } from '@erp/i18n';

registerMessages({ en, ur });
