// The texts of the company fund and tax election screens (slice S1.54d), registered when the lazily loaded screens load, so they are not part of the shell's scripts (R-213).
import en from '@erp/i18n/messages/funds.en.json';
import ur from '@erp/i18n/messages/funds.ur.json';
import { registerMessages } from '@erp/i18n';

registerMessages({ en, ur });
