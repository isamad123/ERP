// The texts of the HR dashboard and the standard HR reports (slice S1.51b), registered when a lazily loaded screen loads (R-213).
// The names and descriptions of the reports and the report errors are server texts (module catalogue `reports.{en,ur}.json`) and are read with `server(key)`.
import en from '@erp/i18n/messages/hrReports.en.json';
import ur from '@erp/i18n/messages/hrReports.ur.json';
import { registerMessages } from '@erp/i18n';

registerMessages({ en, ur });
