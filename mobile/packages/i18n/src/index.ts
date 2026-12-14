import { messages } from './generated/messages.g.ts';

export type Language = 'en' | 'ur';
export type MessageKey = keyof (typeof messages)['en'];

/**
 * Looks a text up. A key missing in the chosen language falls back to English, never to the key. `{name}` placeholders are replaced; plural and
 * select forms arrive with the shared ICU formatter in part c (the completeness gate already compares them).
 */
export function translate(language: Language, key: MessageKey, values: Record<string, string | number> = {}): string {
  const text = (messages[language] as Record<string, string>)[key] ?? (messages.en as Record<string, string>)[key] ?? '';
  return text.replace(/\{(\w+)\}/g, (whole, name: string) => (name in values ? String(values[name]) : whole));
}

/** Right-to-left languages mirror the layout. */
export const isRtl = (language: Language): boolean => language === 'ur';

/** Whether a text exists for this key (server error codes are shown only when the app has a text for them). */
export function hasMessage(key: string): key is MessageKey {
  return Object.prototype.hasOwnProperty.call(messages.en, key);
}
