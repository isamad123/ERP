// The texts of the executive workspace (slice S1.69c), registered when the lazily loaded screen loads (R-213). The names and definitions of the indicators are server texts (module catalogue
// `reports.{en,ur}.json`, keys `reports.exec.*`) read with `server(key)`, so the explanation is the server's own.
import en from '@erp/i18n/messages/executive.en.json';
import ur from '@erp/i18n/messages/executive.ur.json';
import { registerMessages } from '@erp/i18n';

registerMessages({ en, ur });
