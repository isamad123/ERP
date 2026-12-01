// The texts of the HR and payroll workspaces (slice S1.26b), registered when a lazily loaded screen loads, so they are not part of the shell's scripts (R-213).
import en from '@erp/i18n/messages/workspace.en.json';
import ur from '@erp/i18n/messages/workspace.ur.json';
import { registerMessages } from '@erp/i18n';

registerMessages({ en, ur });
