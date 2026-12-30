// The texts of the box "needs an authenticator app" (G28), registered when a page of the user console loads, so they are not part of the shell's scripts (R-213, R-291).
import en from '@erp/i18n/messages/users-authenticator.en.json';
import ur from '@erp/i18n/messages/users-authenticator.ur.json';
import { registerMessages } from '@erp/i18n';

registerMessages({ en, ur });
