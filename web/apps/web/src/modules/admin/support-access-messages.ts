// The texts of the vendor support access screen (slice S1.63b), registered when the lazily loaded screen loads, so they are not part of the shell's scripts (R-213).
import en from '@erp/i18n/messages/supportAccess.en.json';
import ur from '@erp/i18n/messages/supportAccess.ur.json';
import { registerMessages } from '@erp/i18n';

registerMessages({ en, ur });
