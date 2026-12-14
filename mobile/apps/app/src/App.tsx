// The app's root (slice S1.65b): builds the session controller with the phone's ports and shows its screens. The home shell, navigation and the offline
// store arrive with S1.65c and replace the "ready" screen; the controller stays the one way in and out of a session.
import { useEffect, useMemo, useState } from 'react';
import { AppState, View } from 'react-native';
import Constants from 'expo-constants';
import * as Crypto from 'expo-crypto';
import { getLocales } from 'expo-localization';
import type { Language } from '@erp/mobile-i18n';
import { translate } from '@erp/mobile-i18n';
import { SessionController } from './auth/controller';
import { gcmCipher } from './auth/crypto';
import { networkPorts, phonePlatform, secureKeyStore } from './auth/platform';
import { SessionScreens } from './auth/screens';
import { SessionVault } from './auth/vault';
import { SpikeScreen } from './SpikeScreen';
import { systemClock } from './clock';


function language(): Language {
  return getLocales()[0]?.languageCode === 'ur' ? 'ur' : 'en';
}

export function App() {
  const lang = useMemo(language, []);
  const [spike, setSpike] = useState(false);
  const controller = useMemo(() => {
    const extra = (Constants.expoConfig?.extra ?? {}) as { endpointLookupHost?: string };
    const platform = phonePlatform(Constants.expoConfig?.version ?? '0.0.0');
    const vault = new SessionVault(secureKeyStore, gcmCipher((n) => Crypto.getRandomBytes(n)), (n) => Crypto.getRandomBytes(n), () => translate(lang, 'lock.title'));
    return new SessionController({
      store: secureKeyStore,
      vault,
      platform,
      network: networkPorts(extra.endpointLookupHost ? extra.endpointLookupHost : null),
      clock: systemClock,
      schedule: (ms, run) => {
        const handle = setTimeout(run, ms);
        return () => clearTimeout(handle);
      },
    });
  }, [lang]);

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

  if (spike) {
    return <SpikeScreen onClose={() => setSpike(false)} />;
  }
  return (
    <View style={{ flex: 1 }} onTouchStart={() => controller.interaction()}>
      <SessionScreens controller={controller} language={lang} onTechnologyCheck={() => setSpike(true)} />
    </View>
  );
}
