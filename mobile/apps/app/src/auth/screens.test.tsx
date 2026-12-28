import type * as React from 'react';
import { Alert } from 'react-native';
import { fireEvent, render, screen } from '@testing-library/react-native';
import { translate } from '@erp/mobile-i18n';
import type { Screen, SessionController } from './controller';
import { SessionScreens } from './screens';

const mockCamera = { granted: false, dropped: [] as string[] };
jest.mock('expo-camera', () => {
  const react = jest.requireActual<typeof React>('react');
  const CameraView = react.forwardRef((_: object, ref) => {
    react.useImperativeHandle(ref, () => ({ takePictureAsync: async () => ({ uri: 'file:///cache/Camera/setup-code.jpg', base64: 'bm90IGEgY29kZQ==' }) }));
    return null;
  });
  return { CameraView, useCameraPermissions: () => [mockCamera.granted ? { granted: true, canAskAgain: true } : null, async () => null] };
});
jest.mock('expo-file-system', () => {
  function File(this: { delete(): void }, uri: string) { this.delete = () => { mockCamera.dropped.push(uri); }; }
  return { File, Paths: {} };
});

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

  it('FR-HRM-MSEC-03, MSEC-12 (S1.76b, R-2310): the photograph of a setup code leaves the phone as soon as it is read, also when it holds no code', async () => {
    mockCamera.granted = true;
    const { controller } = showing({ name: 'setup' } as Screen);
    await render(<SessionScreens controller={controller} language="en" />);
    await fireEvent.press(screen.getByRole('button', { name: translate('en', 'setup.scan') }));
    await fireEvent.press(screen.getByRole('button', { name: translate('en', 'setup.scan_take') }));
    expect(await screen.findByText(translate('en', 'setup.scan_none'))).toBeTruthy();
    expect(mockCamera.dropped).toEqual(['file:///cache/Camera/setup-code.jpg']);
    expect(screen.queryByRole('button', { name: translate('en', 'setup.check') })).toBeNull(); // and no technology check in a released app
  });

  it('FR-HRM-OFF-12: going back from the web enrolment signs nobody out and asks nothing', async () => {
    const alert = jest.spyOn(Alert, 'alert').mockImplementation(() => undefined);
    const { calls, controller } = showing({ name: 'enrol_on_web', host: 'acme.example' });
    await render(<SessionScreens controller={controller} language="en" />);
    await fireEvent.press(screen.getByRole('button', { name: translate('en', 'enrol.back') }));
    expect(calls).toEqual(['back']);
    expect(alert).not.toHaveBeenCalled();
  });
});
