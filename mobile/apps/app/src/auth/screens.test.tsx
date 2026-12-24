import { Alert } from 'react-native';
import { fireEvent, render, screen } from '@testing-library/react-native';
import { translate } from '@erp/mobile-i18n';
import type { Screen, SessionController } from './controller';
import { SessionScreens } from './screens';

jest.mock('expo-camera', () => ({ CameraView: () => null, useCameraPermissions: () => [null, async () => null] }));

/** A controller that only shows one screen and counts what the buttons ask of it. */
function showing(state: Screen) {
  const calls: string[] = [];
  const controller = { state, subscribe: () => () => undefined, signOut: async () => { calls.push('signOut'); }, backToSignIn: () => { calls.push('back'); } } as unknown as SessionController;
  return { calls, controller };
}

describe('session screens (R-1802)', () => {
  afterEach(() => jest.restoreAllMocks());

  for (const language of ['en', 'ur'] as const) {
    it(`FR-HRM-OFF-12: ${language}: signing out on the lock screen says first that unsent work goes too, and does nothing until the person agrees`, async () => {
      const alert = jest.spyOn(Alert, 'alert').mockImplementation(() => undefined);
      const { calls, controller } = showing({ name: 'locked', method: 'password' });
      await render(<SessionScreens controller={controller} language={language} />);
      await fireEvent.press(screen.getByRole('button', { name: translate(language, 'lock.sign_out') }));
      expect(calls).toEqual([]);
      const [, body, buttons] = alert.mock.calls[0]!;
      expect(body).toBe(translate(language, 'lock.sign_out.warning'));
      buttons?.find((b) => b.style === 'cancel')?.onPress?.();
      expect(calls).toEqual([]);
      buttons?.find((b) => b.style === 'destructive')?.onPress?.();
      expect(calls).toEqual(['signOut']);
    });
  }

  it('FR-HRM-OFF-12: going back from the web enrolment signs nobody out and asks nothing', async () => {
    const alert = jest.spyOn(Alert, 'alert').mockImplementation(() => undefined);
    const { calls, controller } = showing({ name: 'enrol_on_web', host: 'acme.example' });
    await render(<SessionScreens controller={controller} language="en" />);
    await fireEvent.press(screen.getByRole('button', { name: translate('en', 'enrol.back') }));
    expect(calls).toEqual(['back']);
    expect(alert).not.toHaveBeenCalled();
  });
});
