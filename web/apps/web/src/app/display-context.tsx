// Display choices for the whole application (language, theme, density), with the localisation root. After sign-in the
// shell (S1.12b) sets the person's time zone and number style from /api/kernel/me (S1.12 rulings Q6, Q9); signed out,
// the defaults apply.
import { createContext, useContext, useMemo, useState, type ReactNode } from 'react';
import { I18nProvider } from 'react-aria-components';
import { DEFAULT_NUMBERS, I18nRoot, loadLocale, localeTag, type LabelOverrides, type NumberPreferences } from '@erp/i18n';
import { applyDisplay, readDisplay, uiLocale, writeDisplay, type Display } from './preferences';

export interface Formats {
  timeZone: string;
  numbers: NumberPreferences;
}

export const DEFAULT_FORMATS: Formats = { timeZone: 'Asia/Karachi', numbers: DEFAULT_NUMBERS };

/** The customer's label overrides per language (GET /api/kernel/labels, slice S1.12c Build item 15). */
export type OverridesByLanguage = Readonly<Record<string, LabelOverrides>>;
const NO_OVERRIDES: OverridesByLanguage = {};

/** An administrator's look at the screens in another language and direction (S1.74d2, FR-ADM-LOC-06): this tab only, kept nowhere. */
export interface ScreenPreview {
  language: Display['language'];
  direction: 'ltr' | 'rtl';
}

interface DisplayValue {
  /** What is shown: the person's own choices, with the language of a preview while there is one. */
  display: Display;
  ownLanguage: Display['language'];
  preview: ScreenPreview | null;
  setPreview: (preview: ScreenPreview | null) => void;
  setDisplay: (display: Display) => void;
  formats: Formats;
  setFormats: (formats: Formats) => void;
  setOverrides: (overrides: OverridesByLanguage) => void;
}

const DisplayContext = createContext<DisplayValue>({
  display: { language: 'en', theme: 'system', density: 'standard' }, setDisplay: () => undefined,
  ownLanguage: 'en', preview: null, setPreview: () => undefined,
  formats: DEFAULT_FORMATS, setFormats: () => undefined, setOverrides: () => undefined,
});

export function DisplayProvider({ children }: { children: ReactNode }) {
  const [own, setState] = useState(readDisplay);
  const [preview, setPreviewState] = useState<ScreenPreview | null>(null);
  const display = useMemo<Display>(() => (preview ? { ...own, language: preview.language } : own), [own, preview]);
  const [formats, setFormatState] = useState(DEFAULT_FORMATS);
  const [overrides, setOverrideState] = useState<OverridesByLanguage>(NO_OVERRIDES);
  const locale = uiLocale(display);
  const value = useMemo<DisplayValue>(() => ({
    display,
    // A language that is not in the shell (Urdu) is fetched first, so the screen changes in one step and keeps its state.
    // During a preview a new theme or density keeps it, and another language ends it; the previewed language is never saved as the person's own.
    setDisplay: (next: Display) => {
      const keeps = preview !== null && next.language === preview.language;
      const mine = keeps ? { ...next, language: own.language } : next;
      writeDisplay(mine);
      if (keeps) applyDisplay(next, uiLocale(next), preview.direction);
      const show = () => { setState(mine); if (!keeps) setPreviewState(null); };
      void loadLocale(uiLocale(next)).then(show, show);
    },
    ownLanguage: own.language,
    preview,
    setPreview: (next: ScreenPreview | null) => {
      const seen = next ? { ...own, language: next.language } : own;
      void loadLocale(uiLocale(seen)).then(() => { applyDisplay(seen, uiLocale(seen), next?.direction); setPreviewState(next); }, () => undefined);
    },
    formats,
    setFormats: (next: Formats) => setFormatState((current) =>
      current.timeZone === next.timeZone && current.numbers.digits === next.numbers.digits && current.numbers.grouping === next.numbers.grouping ? current : next),
    // Unchanged overrides (an empty set again at every sign-out check) keep the same state, so nothing re-renders.
    setOverrides: (next: OverridesByLanguage) => setOverrideState((current) => (JSON.stringify(current) === JSON.stringify(next) ? current : next)),
  }), [display, formats, own, preview]);
  return (
    <DisplayContext.Provider value={value}>
      <I18nRoot locale={locale} timeZone={formats.timeZone} numbers={formats.numbers} overrides={locale === 'pseudo' ? undefined : overrides[locale]} forgiving={import.meta.env.MODE === 'production'}>
        <I18nProvider locale={localeTag(locale, formats.numbers)}>{children}</I18nProvider>
      </I18nRoot>
    </DisplayContext.Provider>
  );
}

export function useDisplay() {
  return useContext(DisplayContext);
}
