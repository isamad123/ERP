// The texts of the required training screens (slice S1.50b), registered when a lazily loaded screen loads, so they are not part of the shell's scripts (R-213).
import en from '@erp/i18n/messages/training.en.json';
import ur from '@erp/i18n/messages/training.ur.json';
import { registerMessages } from '@erp/i18n';

registerMessages({ en, ur });
