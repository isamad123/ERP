// The app's root (slice S1.65b, S1.65c): builds the session controller and the offline keeper with the phone's ports, shows the session screens (setup, sign-in, lock, wipe) and,
// once the session is ready, the shell with its navigation, home cards, sync status and settings. The controller stays the one way in and out of a session.
import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { AppState, Linking, useColorScheme } from 'react-native';
import Constants from 'expo-constants';
import * as Crypto from 'expo-crypto';
import { getLocales } from 'expo-localization';
import * as Notifications from 'expo-notifications';
import * as SQLite from 'expo-sqlite';
import * as LocalAuthentication from 'expo-local-authentication';
import type { Language } from '@erp/mobile-i18n';
import { translate } from '@erp/mobile-i18n';
import type { ThemeName } from '@erp/mobile-theme';
import { SessionController } from './auth/controller';
import { gcmCipher } from './auth/crypto';
import { DATABASE_NAME, networkPorts, phonePlatform, secureKeyStore } from './auth/platform';
import { SessionScreens, useScreen } from './auth/screens';
import { SessionVault } from './auth/vault';
import { DatabaseKeeper } from './offline/keeper';
import { openEncrypted } from './offline/sqlite';
import { linkOfResponse, preparePush, requestToken } from './push/platform';
import { SpikeScreen } from './SpikeScreen';
import { systemClock } from './clock';
import { readBranding } from './shell/branding';
import { readHelpUrl } from './shell/links';
import { ShellRuntime } from './shell/runtime';
import { attendanceOfflineFeatures, registerAttendance } from './attendance/register';
import { phoneLocation } from './attendance/location';
import { leaveOfflineFeatures, registerLeave } from './leave/register';
import { CaptureHost } from './files/camera';
import { phoneFiles } from './files/phone';
import { documentsOfflineFeatures, makeProof, registerDocuments } from './documents/register';
import { profileOfflineFeatures, registerProfile } from './profile/register';
import { registerTasks, tasksOfflineFeatures } from './tasks/register';
import { payOfflineFeatures, registerPay } from './pay/register';
import { learningOfflineFeatures, registerLearning } from './learning/register';
import { performanceOfflineFeatures, registerPerformance } from './performance/register';
import { jobsOfflineFeatures, registerJobs } from './jobs/register';
import { benefitsOfflineFeatures, registerBenefits } from './benefits/register';
import { Shell } from './shell/Shell';
import { LookProvider } from './shell/ui';
import { loadTexts } from './texts';
import { phoneCatalogues } from './texts-phone';

const PREF_LANGUAGE = 'erp.pref.language';
const PREF_APPEARANCE = 'erp.pref.appearance';
type Appearance = 'system' | 'light' | 'dark' | 'contrast';

const schedule = (ms: number, run: () => void) => {
  const handle = setTimeout(run, ms);
  return () => clearTimeout(handle);
};

function deviceLanguage(): Language {
  return getLocales()[0]?.languageCode === 'ur' ? 'ur' : 'en';
}

/**
 * S1.78c item 6 (CR-171): the texts are asset files, not part of the bundle. English and the phone's language are read before the first screen; nothing is shown until
 * then (a few milliseconds of the splash). A package whose English file cannot be read still starts, so the person is never stuck on the splash.
 */
export function App() {
  const [textsRead, setTextsRead] = useState(false);
  useEffect(() => {
    void loadTexts(phoneCatalogues, deviceLanguage())
      .catch(() => undefined)
      .then(() => setTextsRead(true));
  }, []);
  return textsRead ? <AppBody /> : null;
}

function AppBody() {
  const [language, setLanguageState] = useState<Language>(deviceLanguage);
  const languageRef = useRef<Language>(language);
  useEffect(() => {
    languageRef.current = language;
  }, [language]);
  const [appearance, setAppearanceState] = useState<Appearance>('system');
  const [spike, setSpike] = useState(false);
  const [link, setLink] = useState<string | null>(null);
  const system = useColorScheme();
  const extra = (Constants.expoConfig?.extra ?? {}) as { endpointLookupHost?: string; distribution?: string };
  const version = Constants.expoConfig?.version ?? '0.0.0';

  const { controller, runtime, vault } = useMemo(() => {
    const keeper = new DatabaseKeeper(
      {
        keys: secureKeyStore,
        randomBytes: (n) => Crypto.getRandomBytes(n),
        open: openEncrypted,
        deleteFiles: async () => {
          await SQLite.deleteDatabaseAsync(DATABASE_NAME).catch(() => undefined);
        },
      },
      DATABASE_NAME,
    );
    const platform = phonePlatform(version, { unsynced: () => keeper.unsynced(), erase: () => keeper.erase() });
    const vault = new SessionVault(secureKeyStore, gcmCipher((n) => Crypto.getRandomBytes(n)), (n) => Crypto.getRandomBytes(n), () => translate(deviceLanguage(), 'lock.title'));
    const session = new SessionController({
      store: secureKeyStore,
      vault,
      platform,
      network: networkPorts(extra.endpointLookupHost ? extra.endpointLookupHost : null),
      clock: systemClock,
      schedule,
    });
    const shell = new ShellRuntime({ controller: session, keeper, clock: systemClock, newKey: () => Crypto.randomUUID(), requestPushToken: requestToken, syncEveryMs: 5 * 60_000, schedule });
    // S1.68a: the attendance function registers its screen with the shell; the notice is asked in the person's chosen language.
    const proof = makeProof(shell, phoneFiles);
    registerAttendance(shell, { location: phoneLocation, clock: systemClock, language: () => languageRef.current, proof });
    // S1.68b: the leave function registers its screens (balances, requests, apply) and the approver's decision page.
    registerLeave(shell, { clock: systemClock, newId: () => Crypto.randomUUID(), proof });
    // S1.70a: the field tasks function registers its screens (list, calendar, one task, handover) and its offline behaviour; S1.70b gives it the camera, the file chooser and the foreground location.
    registerTasks(shell, { clock: systemClock, location: phoneLocation, files: phoneFiles, language: () => languageRef.current, newRef: () => Crypto.randomUUID(), proof });
    // S1.68c: the profile (with the payment accounts, the change requests and the photo) and the documents and letters; the files are picked or taken through the phone's own chooser and camera.
    registerProfile(shell, { clock: systemClock, newId: () => Crypto.randomUUID(), files: phoneFiles });
    registerDocuments(shell, { clock: systemClock, files: phoneFiles, language: () => languageRef.current, proof });
    // S1.68d: the person's own pay (payslips, year to date, salary history, loans, expenses, tax certificates) behind a fresh proof, with no screenshot and amounts that hide.
    registerPay(shell, { clock: systemClock, files: phoneFiles });
    // S1.71b: learning, performance (goals, reviews, the person's own result), internal jobs, and the benefits and tax declaration; screens load when first opened.
    registerLearning(shell, { clock: systemClock });
    registerPerformance(shell, { clock: systemClock });
    registerJobs(shell);
    registerBenefits(shell);
    return { controller: session, runtime: shell, vault };
  }, [version, extra.endpointLookupHost]);

  // saved choices (language, appearance): not secrets, kept in the secure store like the rest of the phone's small values
  useEffect(() => {
    void (async () => {
      const l = await secureKeyStore.get(PREF_LANGUAGE);
      if (l === 'en' || l === 'ur') {
        await loadTexts(phoneCatalogues, l).catch(() => undefined); // the saved language's texts are read before it is shown (S1.78c)
        setLanguageState(l);
      }
      const a = await secureKeyStore.get(PREF_APPEARANCE);
      if (a === 'system' || a === 'light' || a === 'dark' || a === 'contrast') setAppearanceState(a);
    })();
  }, []);
  const setLanguage = useCallback((l: Language) => {
    void secureKeyStore.set(PREF_LANGUAGE, l);
    void loadTexts(phoneCatalogues, l)
      .catch(() => undefined)
      .then(() => setLanguageState(l)); // the new language's texts are read first (S1.78c); a file that cannot be read leaves English texts in the chosen layout
  }, []);
  const setAppearance = useCallback((a: Appearance) => {
    setAppearanceState(a);
    void secureKeyStore.set(PREF_APPEARANCE, a);
  }, []);

  useEffect(() => {
    void controller.start();
    const subscription = AppState.addEventListener('change', (state) => {
      if (state === 'active') controller.foreground();
      else controller.background();
    });
    const timer = setInterval(() => controller.foreground(), 30_000); // the inactivity lock also applies while the app stays on screen
    return () => {
      subscription.remove();
      clearInterval(timer);
    };
  }, [controller]);

  // A tapped alert carries only a link; it waits here until the shell is ready, then opens once after the checks (MUX-10).
  useEffect(() => {
    void Notifications.getLastNotificationResponseAsync().then((r) => setLink(linkOfResponse(r))).catch(() => undefined); // the alert that started the app, once
    const sub = Notifications.addNotificationResponseReceivedListener((r) => setLink(linkOfResponse(r)));
    return () => sub.remove();
  }, []);
  useEffect(() => {
    void preparePush(language);
  }, [language]);

  const screen = useScreen(controller);
  const themeName: ThemeName = appearance === 'system' ? (system === 'dark' ? 'dark' : 'light') : appearance;
  const [branding, setBranding] = useState<ReturnType<typeof readBranding>>({ name: null, primary: null, logoPath: null });
  const [helpUrl, setHelpUrl] = useState<string | null>(null);
  const [biometricAvailable, setBiometricAvailable] = useState(false);
  const ready = screen.name === 'ready';

  useEffect(() => {
    if (!ready) {
      void runtime.stop();
      return;
    }
    void (async () => {
      await runtime.start(screen.policy);
      const raw = runtime.rawPolicyAnswer;
      setBranding(readBranding(raw, themeName));
      setHelpUrl(readHelpUrl(raw));
      setBiometricAvailable((await LocalAuthentication.hasHardwareAsync()) && (await LocalAuthentication.isEnrolledAsync()));
      void runtime.registerPush(false); // an address is sent only if the person already allowed notifications; nothing is asked here
    })();
    // The shell starts once per ready screen; a change of theme only re-checks the company colour below.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [ready, controller, runtime]);

  useEffect(() => {
    if (ready) setBranding(readBranding(runtime.rawPolicyAnswer, themeName));
  }, [themeName, ready, runtime]);

  if (spike) {
    return <SpikeScreen onClose={() => setSpike(false)} />;
  }
  return (
    <LookProvider language={language} themeName={themeName} primary={branding.primary}>
      {screen.name === 'ready' ? (
        <Shell
          runtime={runtime}
          policy={screen.policy}
          features={[...attendanceOfflineFeatures, ...tasksOfflineFeatures, ...leaveOfflineFeatures, ...profileOfflineFeatures, ...documentsOfflineFeatures, ...payOfflineFeatures, ...learningOfflineFeatures, ...performanceOfflineFeatures, ...jobsOfflineFeatures, ...benefitsOfflineFeatures]}
          link={link}
          onLinkOpened={() => setLink(null)}
          now={() => systemClock.now()}
          updatePrompt={screen.updatePrompt}
          updateText={extra.distribution === 'private' ? 'shell.update_private' : 'shell.update_store'}
          appName={branding.name}
          settings={{
            host: screen.host,
            appVersion: version,
            biometricOn: vault.biometric,
            biometricAvailable,
            appearance,
            setAppearance,
            setLanguage,
            chooseBiometric: (enable) => void controller.chooseBiometric(enable),
            managed: controller.isManaged,
            changeHost: () => void controller.changeHost(),
            helpUrl,
            openUrl: (url) => void Linking.openURL(url),
          }}
        />
      ) : (
        <SessionScreens controller={controller} language={language} onTechnologyCheck={() => setSpike(true)} />
      )}
      <CaptureHost />
    </LookProvider>
  );
}
