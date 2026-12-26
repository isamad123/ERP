// The screens of setup, sign-in and the session (slice S1.65b). They render the controller's state and call its actions; they hold no rule of their own.
// Sensitive fields: passwords and codes are secure text entries, never kept after the call, and never offered to the clipboard (MSEC-11); screens that show
// company data set the secure-window flag (the controller does, MSEC-10).
import { useCallback, useEffect, useRef, useState } from 'react';
import type { ReactNode } from 'react';
import { ActivityIndicator, Alert, ScrollView, StyleSheet, View } from 'react-native';
import { CameraView, useCameraPermissions } from 'expo-camera';
import type { CameraView as CameraViewType } from 'expo-camera';
import { textKeyOf } from '@erp/mobile-api-client';
import { hasMessage, translate } from '@erp/mobile-i18n';
import type { Language, MessageKey } from '@erp/mobile-i18n';
import { theme } from '@erp/mobile-theme';
import type { ThemeName } from '@erp/mobile-theme';
import { Button, FACE, LookProvider, Text, TextInput, colours, useLook } from '../shell/ui';
import type { Screen, SessionController } from './controller';
import { dropCacheFile } from '../files/camera';
import { readQrFromJpeg } from './qr';

export function useScreen(controller: SessionController): Screen {
  const [screen, setScreen] = useState<Screen>(controller.state);
  useEffect(() => controller.subscribe(setScreen), [controller]);
  return screen;
}

/** A server or client error code as text: a known key is shown, anything else as the plain "something went wrong" (never a raw code). */
export function errorText(language: Language, code: string | undefined, values: Record<string, string | number> = {}): string | null {
  if (!code) return null;
  const key = textKeyOf(code);
  return translate(language, hasMessage(key) ? key : 'errors.client.unexpected', values);
}

interface Props {
  controller: SessionController;
  language: Language;
  onTechnologyCheck?: () => void;
}

/** The session screens take the person's theme like the rest of the app (S1.79d). */
export function SessionScreens({ themeName = 'light', ...props }: Props & { themeName?: ThemeName }) {
  return (
    <LookProvider language={props.language} themeName={themeName} primary={null}>
      <SessionSteps {...props} />
    </LookProvider>
  );
}

function SessionSteps({ controller, language, onTechnologyCheck }: Props) {
  const screen = useScreen(controller);
  const t = useCallback((key: MessageKey, values?: Record<string, string | number>) => translate(language, key, values), [language]);
  const err = (code: string | undefined, values?: Record<string, string | number>) => errorText(language, code, values);

  switch (screen.name) {
    case 'starting':
      return <Page><ActivityIndicator accessibilityLabel={t('common.pending')} /></Page>;
    case 'setup':
      return <SetupScreen screen={screen} controller={controller} t={t} err={err} onTechnologyCheck={onTechnologyCheck} />;
    case 'sign_in':
      return <SignInScreen screen={screen} controller={controller} t={t} err={err} />;
    case 'mfa':
      return <MfaScreen screen={screen} controller={controller} t={t} err={err} />;
    case 'password_change':
      return <PasswordChangeScreen screen={screen} controller={controller} t={t} err={err} />;
    case 'enrol_on_web':
      return (
        <Page title={t('enrol.title')}>
          <Body>{t('enrol.body')}</Body>
          <Button label={t('enrol.open')} onPress={() => void controller.openWeb()} />
          <Button label={t('enrol.back')} secondary onPress={() => controller.backToSignIn()} />
        </Page>
      );
    case 'biometric':
      return (
        <Page title={t('bio.title')}>
          <Body>{screen.required ? t('bio.body_required') : t('bio.body_optional')}</Body>
          <ErrorLine text={err(screen.error)} />
          <Button label={t('bio.enable')} onPress={() => void controller.chooseBiometric(true)} />
          {screen.required ? null : <Button label={t('bio.later')} secondary onPress={() => void controller.chooseBiometric(false)} />}
        </Page>
      );
    case 'approval':
      return (
        <Page title={t('approval.title')}>
          <Body>{t('approval.body')}</Body>
          <ErrorLine text={err(screen.error)} />
          <Button label={t('approval.check')} onPress={() => void controller.checkApproval(screen.attempt)} />
          <Button label={t('ready.sign_out')} secondary onPress={() => confirmSignOut(controller, t)} />
        </Page>
      );
    case 'update':
      return (
        <Page title={t('update.title')}>
          <Body>{screen.mode === 'refused' && screen.minVersion ? t('update.body_refused', { version: screen.minVersion }) : t('update.body_force')}</Body>
        </Page>
      );
    case 'locked':
      return <LockScreen screen={screen} controller={controller} t={t} err={err} />;
    case 'offline_locked':
      return (
        <Page title={t('offline.title')}>
          <Body>{t('offline.body')}</Body>
          <ErrorLine text={err(screen.error)} />
          <Button label={t('offline.retry')} onPress={() => void controller.start()} />
        </Page>
      );
    case 'wiped':
      return (
        <Page title={t('wiped.title')}>
          <Body>{t('wiped.body')}</Body>
          {screen.discarded > 0 ? <Body>{t('wiped.unsynced', { count: screen.discarded })}</Body> : null}
          {screen.failed.length > 0 ? <ErrorLine text={t('wiped.failed')} /> : null}
          <Button label={t('wiped.ok')} onPress={() => void controller.acknowledgeWipe()} />
        </Page>
      );
    case 'signed_out':
      return (
        <Page title={t('signedout.title')}>
          <ErrorLine text={err(screen.reason)} />
          <Button label={t('signedout.again')} onPress={() => void controller.start()} />
        </Page>
      );
    case 'ready':
      return (
        <Page title={t('ready.title')}>
          {screen.updatePrompt ? <Body>{t('update.prompt')}</Body> : null}
          <Body>{t('ready.body')}</Body>
          <Body>{t('ready.server', { host: screen.host })}</Body>
          <Button label={t('ready.sign_out')} onPress={() => confirmSignOut(controller, t)} />
        </Page>
      );
  }
}

type T = (key: MessageKey, values?: Record<string, string | number>) => string;
type Err = (code: string | undefined, values?: Record<string, string | number>) => string | null;

/** Signing out erases what is on the phone, also what was never sent; behind the lock nobody can count it, so the person is always asked first (OFF-12; R-1802). */
export function confirmSignOut(controller: { signOut(): Promise<unknown> }, t: T): void {
  Alert.alert(t('lock.sign_out'), t('lock.sign_out.warning'), [
    { text: t('lock.sign_out.confirm'), style: 'destructive', onPress: () => void controller.signOut() },
    { text: t('lock.sign_out.cancel'), style: 'cancel' },
  ]);
}

function SetupScreen({ screen, controller, t, err, onTechnologyCheck }: { screen: Extract<Screen, { name: 'setup' }>; controller: SessionController; t: T; err: Err; onTechnologyCheck?: () => void }) {
  const [value, setValue] = useState('');
  const [scanning, setScanning] = useState(false);
  if (scanning) {
    return <QrScanner t={t} onText={(text) => { setScanning(false); void controller.submitQr(text); }} onCancel={() => setScanning(false)} />;
  }
  return (
    <Page title={t('setup.title')}>
      {screen.managedLocked ? <Body>{t('setup.managed')}</Body> : <Body>{t('setup.intro')}</Body>}
      {screen.managedUnusable ? <ErrorLine text={t('setup.managed_unusable')} /> : null}
      {screen.managedLocked ? null : (
        <>
          <Field label={t('setup.label')} value={value} onChange={setValue} autoComplete="off" />
          <ErrorLine text={err(screen.error, { seconds: screen.retryAfter ?? 60 })} />
          <Button label={t('setup.continue')} busy={screen.busy} onPress={() => void controller.submitSetup(value)} />
          <Button label={t('setup.scan')} secondary onPress={() => setScanning(true)} />
        </>
      )}
      {onTechnologyCheck ? <Button label={t('setup.check')} secondary onPress={onTechnologyCheck} /> : null}
    </Page>
  );
}

function QrScanner({ t, onText, onCancel }: { t: T; onText: (text: string) => void; onCancel: () => void }) {
  const camera = useRef<CameraViewType>(null);
  const [permission, request] = useCameraPermissions();
  const [none, setNone] = useState(false);
  useEffect(() => {
    if (permission && !permission.granted && permission.canAskAgain) void request();
  }, [permission, request]);
  const take = async () => {
    const photo = await camera.current?.takePictureAsync({ base64: true, quality: 0.5, skipProcessing: true, shutterSound: false });
    if (photo) dropCacheFile(photo.uri); // the picture the camera wrote to the cache goes as soon as it is read (S1.76b, R-2310)
    const text = photo?.base64 ? readQrFromJpeg(photo.base64) : null;
    if (text === null) setNone(true);
    else onText(text);
  };
  return (
    <Page title={t('setup.scan')}>
      <Body>{t('setup.scan_hint')}</Body>
      {permission?.granted ? <CameraView ref={camera} style={styles.camera} facing="back" pictureSize="1280x720" /> : null}
      {none ? <ErrorLine text={t('setup.scan_none')} /> : null}
      <Button label={t('setup.scan_take')} onPress={() => void take()} />
      <Button label={t('setup.scan_cancel')} secondary onPress={onCancel} />
    </Page>
  );
}

function SignInScreen({ screen, controller, t, err }: { screen: Extract<Screen, { name: 'sign_in' }>; controller: SessionController; t: T; err: Err }) {
  const [login, setLogin] = useState('');
  const [password, setPassword] = useState('');
  const submit = () => {
    const p = password;
    setPassword(''); // the password is not kept on the screen after it was sent
    void controller.signIn(login, p);
  };
  const changeServer = () =>
    Alert.alert(t('signin.change_server'), t('signin.change_confirm'), [
      { text: t('setup.scan_cancel'), style: 'cancel' },
      { text: t('setup.continue'), style: 'destructive', onPress: () => void controller.changeHost() },
    ]);
  return (
    <Page title={t('signin.title')}>
      <Body>{t('signin.server', { host: screen.host })}</Body>
      <Field label={t('signin.login')} value={login} onChange={setLogin} autoComplete="username" />
      <Field label={t('signin.password')} value={password} onChange={setPassword} secure autoComplete="password" />
      <ErrorLine text={err(screen.error, { seconds: screen.retryAfter ?? 60 })} />
      <Button label={t('signin.submit')} busy={screen.busy} onPress={submit} />
      <Button label={t('signin.forgot')} secondary onPress={() => void controller.forgotPassword()} />
      {screen.managedLocked ? null : <Button label={t('signin.change_server')} secondary onPress={changeServer} />}
    </Page>
  );
}

function MfaScreen({ screen, controller, t, err }: { screen: Extract<Screen, { name: 'mfa' }>; controller: SessionController; t: T; err: Err }) {
  const [value, setValue] = useState('');
  const [recovery, setRecovery] = useState(false);
  return (
    <Page title={t('mfa.title')}>
      <Body>{t('mfa.intro')}</Body>
      <Field label={recovery ? t('mfa.recovery') : t('mfa.code')} value={value} onChange={setValue} secure={recovery} autoComplete={recovery ? 'off' : 'one-time-code'} numeric={!recovery} />
      {screen.emailSent ? <Body>{t('mfa.email_sent')}</Body> : null}
      <ErrorLine text={err(screen.error, { seconds: 60 })} />
      <Button label={t('mfa.submit')} busy={screen.busy} onPress={() => { const v = value; setValue(''); void controller.verifyMfa(v, recovery); }} />
      {screen.methods.includes('email') ? <Button label={t('mfa.email_send')} secondary onPress={() => void controller.sendEmailCode()} /> : null}
      <Button label={recovery ? t('mfa.use_code') : t('mfa.use_recovery')} secondary onPress={() => { setValue(''); setRecovery(!recovery); }} />
    </Page>
  );
}

function PasswordChangeScreen({ screen, controller, t, err }: { screen: Extract<Screen, { name: 'password_change' }>; controller: SessionController; t: T; err: Err }) {
  const [value, setValue] = useState('');
  return (
    <Page title={t('pwchange.title')}>
      <Body>{t('pwchange.intro')}</Body>
      <Field label={t('pwchange.new')} value={value} onChange={setValue} secure autoComplete="new-password" />
      <ErrorLine text={err(screen.error)} />
      <Button label={t('pwchange.submit')} busy={screen.busy} onPress={() => { const v = value; setValue(''); void controller.changeRequiredPassword(v); }} />
    </Page>
  );
}

function LockScreen({ screen, controller, t, err }: { screen: Extract<Screen, { name: 'locked' }>; controller: SessionController; t: T; err: Err }) {
  const [password, setPassword] = useState('');
  useEffect(() => {
    if (screen.method === 'biometric' && !screen.error && !screen.busy) void controller.unlockWithBiometric();
    // only when the lock screen first shows
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);
  return (
    <Page title={t('lock.title')}>
      {screen.method === 'biometric' ? (
        <Button label={t('lock.biometric')} onPress={() => void controller.unlockWithBiometric()} />
      ) : (
        <>
          <Body>{t('lock.password_intro')}</Body>
          <Field label={t('signin.password')} value={password} onChange={setPassword} secure autoComplete="password" />
          <Button label={t('lock.submit')} busy={screen.busy} onPress={() => { const p = password; setPassword(''); void controller.unlockWithPassword(p); }} />
        </>
      )}
      <ErrorLine text={err(screen.error)} />
      <Button label={t('lock.sign_out')} secondary onPress={() => confirmSignOut(controller, t)} />
    </Page>
  );
}

// ------------------------------------------------------------------ building blocks (tokens only, logical properties only)
function Page({ title, children }: { title?: string; children: ReactNode }) {
  const { themeName, language } = useLook();
  const c = colours(themeName);
  return (
    <ScrollView contentContainerStyle={[styles.page, { backgroundColor: c.colorBg }]} keyboardShouldPersistTaps="handled">
      {title ? <Text accessibilityRole="header" style={[styles.title, language === 'ur' && styles.nastaliq, { color: c.colorText }]}>{title}</Text> : null}
      {children}
    </ScrollView>
  );
}

function Body({ children }: { children: ReactNode }) {
  const c = colours(useLook().themeName);
  return <Text style={[styles.body, { color: c.colorText }]}>{children}</Text>;
}

function ErrorLine({ text }: { text: string | null }) {
  const c = colours(useLook().themeName);
  return text ? <Text accessibilityRole="alert" accessibilityLiveRegion="polite" style={[styles.error, { color: c.colorDanger }]}>{text}</Text> : null;
}

function Field({ label, value, onChange, secure, autoComplete, numeric }: { label: string; value: string; onChange: (v: string) => void; secure?: boolean; autoComplete: 'off' | 'username' | 'password' | 'new-password' | 'one-time-code'; numeric?: boolean }) {
  const c = colours(useLook().themeName);
  return (
    <View style={styles.field}>
      <Text style={[styles.label, { color: c.colorText }]}>{label}</Text>
      <TextInput
        accessibilityLabel={label}
        value={value}
        onChangeText={onChange}
        secureTextEntry={secure}
        autoComplete={autoComplete}
        autoCapitalize="none"
        autoCorrect={false}
        contextMenuHidden={secure}
        importantForAutofill={secure ? 'yes' : 'auto'}
        keyboardType={numeric ? 'number-pad' : 'default'}
        style={styles.input}
      />
    </View>
  );
}

const styles = StyleSheet.create({
  page: { padding: theme.scale.space4, gap: theme.scale.space3, flexGrow: 1 },
  title: { fontSize: theme.scale.fontSize2xl, fontWeight: '700' },
  nastaliq: { fontFamily: FACE.nastaliq, fontWeight: '400', lineHeight: theme.scale.fontSize2xl * 2.3 }, // Nastaliq hangs below the line
  body: { fontSize: theme.scale.fontSizeLg },
  error: { fontSize: theme.scale.fontSizeLg },
  field: { gap: theme.scale.space1 },
  label: { fontSize: theme.scale.fontSizeMd, fontWeight: '600' },
  input: { minHeight: theme.scale.space7, paddingInlineStart: theme.scale.space2, paddingInlineEnd: theme.scale.space2, borderWidth: theme.scale.borderWidth, borderRadius: theme.scale.radiusControl, fontSize: theme.scale.fontSizeLg },
  camera: { height: theme.scale.space8 * 3 },
});
