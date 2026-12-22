// The texts of the Page design screen (slice S1.74c), registered when the lazily loaded screen loads (R-213).
import en from '@erp/i18n/messages/pagedesign.en.json';
import ur from '@erp/i18n/messages/pagedesign.ur.json';
import { registerMessages } from '@erp/i18n';

registerMessages({ en, ur });

export const LETTERHEAD_NAME = { en: en['design.name'], ur: ur['design.name'] };
