// The redesign on the phone (S1.79d, CR-195): one look for every screen from the shared parts and the generated theme. The home shows no salary figure.
import { StyleSheet } from 'react-native';
import { render, screen } from '@testing-library/react-native';
import { theme } from '@erp/mobile-theme';
import type { ThemeName } from '@erp/mobile-theme';
import type { Language } from '@erp/mobile-i18n';
import { SessionScreens } from '../auth/screens';
import type { SessionController } from '../auth/controller';
import { Button, FACE, LookProvider, Text, TextInput } from './ui';
import { payslipNoticeWidget } from './widgets';
import type { WidgetContext } from './widgets';

const wrap = async (ui: React.ReactElement, themeName: ThemeName = 'light', language: Language = 'en', primary: string | null = null) =>
  await render(<LookProvider language={language} themeName={themeName} primary={primary}>{ui}</LookProvider>);
const styleOf = (label: string) => StyleSheet.flatten(screen.getByLabelText(label).props.style) as Record<string, unknown>;

describe('the redesigned look (S1.79d)', () => {
  it('R-1851: red is solid only on the final step of a reject or delete; the step before it is outlined', async () => {
    await wrap(<><Button label="final" danger onPress={() => undefined} /><Button label="first" secondary danger onPress={() => undefined} /></>);
    expect(styleOf('final').backgroundColor).toBe(theme.colours.light.colorDangerSolid);
    expect(styleOf('first').backgroundColor).toBe(theme.colours.light.colorSurfaceRaised);
    expect(styleOf('first').borderColor).toBe(theme.colours.light.colorDanger);
  });

  it('FR-HRM-MOB-10: a company colour that passed the contrast check still fills the main button, in every theme', async () => {
    for (const themeName of ['light', 'dark', 'contrast'] as const) {
      const view = await wrap(<Button label="go" onPress={() => undefined} />, themeName, 'en', '#123456');
      expect(styleOf('go').backgroundColor).toBe('#123456');
      await view.unmount();
    }
  });

  it('MUX-06, MUX-07: the face follows the language, and an entry box takes the theme\'s colours', async () => {
    for (const language of ['en', 'ur'] as const) {
      const view = await wrap(<><Text testID="t">x</Text><TextInput accessibilityLabel="box" /></>, 'dark', language);
      expect(StyleSheet.flatten(screen.getByTestId('t').props.style).fontFamily).toBe(FACE[language]);
      expect(styleOf('box')).toMatchObject({ fontFamily: FACE[language], color: theme.colours.dark.colorText, backgroundColor: theme.colours.dark.colorSurfaceRaised });
      await view.unmount();
    }
  });

  it('MUX-05: the sign-in screens take the chosen theme, and their Urdu heading is in Nastaliq', async () => {
    const controller = { state: { name: 'enrol_on_web' }, subscribe: () => () => undefined } as unknown as SessionController;
    for (const themeName of ['light', 'dark', 'contrast'] as const) {
      const view = await render(<SessionScreens controller={controller} language="ur" themeName={themeName} />);
      const heading = StyleSheet.flatten(screen.getByRole('header').props.style);
      expect(heading).toMatchObject({ color: theme.colours[themeName].colorText, fontFamily: FACE.nastaliq });
      await view.unmount();
    }
  });

  it('S1.79d: the home never holds a salary figure: the payslip card keeps only that a payslip is there and for which period', async () => {
    const api = { json: async () => ({ body: [{ periodLabel: 'November 2026', gross: '250000.00', net: '198765.00' }] }) };
    const data = await payslipNoticeWidget.load({ api } as unknown as WidgetContext);
    expect(data).toEqual({ available: true, count: 1, latest: 'November 2026' });
  });
});
