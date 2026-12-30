// The names of the parts of the data (S1.74d3, S1.74d4): `hrm.pay`, `cfg`. An area or reason of a later release may have no text yet: its code is shown.
import en from '@erp/i18n/messages/exports-admin.en.json';
import type { MessageKey } from '@erp/i18n';
import './exports-admin-messages';

const hasText = (key: string): key is MessageKey => key in en;
export const partText = (t: (key: MessageKey) => string, kind: 'area' | 'reason' | 'kind', code: string): string => { const key = `port.${kind}.${code}`; return hasText(key) ? t(key) : code; };
