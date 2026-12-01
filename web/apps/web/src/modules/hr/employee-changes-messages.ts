// The texts of the employee timeline, change, transfer, rehire, duplicate and user-link screens (slice S1.21b), registered when a lazily loaded screen loads, so they are not part of the shell's scripts (R-213, R-291).
import en from '@erp/i18n/messages/employeeChanges.en.json';
import ur from '@erp/i18n/messages/employeeChanges.ur.json';
import { registerMessages } from '@erp/i18n';

registerMessages({ en, ur });
