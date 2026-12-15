// The texts of the location screens (slice S1.64c: map, evidence, acceptable use, purpose register, notices, the employee's own locations), registered when a lazily
// loaded screen loads, so they are not part of the shell's scripts (R-213).
import en from '@erp/i18n/messages/location.en.json';
import ur from '@erp/i18n/messages/location.ur.json';
import { registerMessages } from '@erp/i18n';

registerMessages({ en, ur });
