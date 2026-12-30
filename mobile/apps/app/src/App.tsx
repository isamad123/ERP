// The app's root (slice S1.65b, S1.65c): builds the session controller and the offline keeper with the phone's ports, shows the session screens (setup, sign-in, lock, wipe) and,
// once the session is ready, the shell with its navigation, home cards, sync status and settings. The controller stays the one way in and out of a session.
import { createElement, useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { AppState, Linking, useColorScheme } from 'react-native';
import Constants from 'expo-constants';
import * as Crypto from 'expo-crypto';
import { getLocales } from 'expo-localization';
import * as Notifications from 'expo-notifications';
import * as LocalAuthentication from 'expo-local-authentication';
import type { Language } from '@erp/mobile-i18n';
import { translate } from '@erp/mobile-i18n';
import type { ThemeName } from '@erp/mobile-theme';
import { SessionController } from './auth/controller';
import { gcmCipher } from './auth/crypto';
import { DATABASE_NAME, networkPorts, phonePlatform, secureKeyStore } from './auth/platform';
import { SessionScreens, useScreen } from './auth/screens';
import { SessionVault } from './auth/vault';
import { askErase } from './offline/askErase';
import { DatabaseKeeper } from './offline/keeper';
import { dropDatabase, openEncrypted } from './offline/sqlite';
import { endsTrail, eraseTrail, trailWaits } from './offline/trail';
import { linkOfResponse, preparePush, requestToken } from './push/platform';
import { systemClock } from './clock';
import { readBranding } from './shell/branding';
import { readHelpUrl } from './shell/links';
import { ShellRuntime } from './shell/runtime';
import { NoticesScreen } from './shell/notices';
import { phoneLocation } from './attendance/location';
import { CaptureHost } from './files/camera';
import { phoneFiles } from './files/phone';
import { makeProof } from './files/makeProof';
import { FEATURES, OFFLINE, TechnologyCheck } from './features/chosen.g';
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
        deleteFiles: () => dropDatabase(DATABASE_NAME),
      },
      DATABASE_NAME,
    );
    const platform = phonePlatform(version, {
      unsynced: async () => (await keeper.unsynced()) + trailWaits(),
      erase: () => eraseTrail().finally(() => keeper.erase()), // both, whatever happens to the first; a step that failed runs again at the next start
      mayErase: async () => (!(await keeper.holdsUnsent()) && trailWaits() === 0) || askErase(languageRef.current, schedule),
    });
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
    const proof = makeProof(shell, phoneFiles);
    // Each function registers its screens and offline behaviour with the shell (S1.68a attendance, S1.68b leave, S1.70 field tasks, S1.68c profile and documents,
    // S1.68d pay, S1.71b learning, performance, internal jobs, benefits and tax). Which functions this build carries is the generated list (S1.78c item 8,
    // scripts/features.mjs): every one in the store build; a private build may name fewer, and the others are not in its bundle at all.
    const ports = { clock: systemClock, location: phoneLocation, files: phoneFiles, language: () => languageRef.current, newId: () => Crypto.randomUUID(), proof };
    for (const feature of FEATURES) feature.register(shell, ports);
    // Part G12: the notices belong to the shell itself (no licence feature beyond the base), so no function registers them.
    shell.screens.register('home.notices', (id) => createElement(NoticesScreen, { api: () => shell.apiForSettings(), open: (link: string) => shell.open(link), id }));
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
    runtime.onForget(() => setLink(null)); // an alert of the person before never opens for the next one (R-1802)
  }, [runtime]);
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
  // S1.81e: a trail is never recorded without a session of the app.
  const over = endsTrail(screen.name);
  useEffect(() => {
    if (over) runtime.sessionOver();
  }, [over, runtime]);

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

  if (spike && TechnologyCheck) {
    return <TechnologyCheck onClose={() => setSpike(false)} />;
  }
  return (
    <LookProvider language={language} themeName={themeName} primary={branding.primary}>
      {screen.name === 'ready' ? (
        <Shell
          runtime={runtime}
          policy={screen.policy}
          features={OFFLINE}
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
        <SessionScreens controller={controller} language={language} themeName={themeName} onTechnologyCheck={TechnologyCheck ? () => setSpike(true) : undefined} />
      )}
      <CaptureHost />
    </LookProvider>
  );
}
