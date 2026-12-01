// The texts of the employee screens (slice S1.21a), registered when a lazily loaded screen loads, so they are not part of the shell's scripts (R-213).
import en from '@erp/i18n/messages/employees.en.json';
import ur from '@erp/i18n/messages/employees.ur.json';
import { registerMessages } from '@erp/i18n';

registerMessages({ en, ur });
