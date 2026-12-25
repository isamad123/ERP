// The question before another person's session erases work that was never sent (S1.76a, R-1980; FR-HRM-OFF-12): the person it belongs to may be a colleague who only has to sign in once more.
import { Alert } from 'react-native';
import { translate } from '@erp/mobile-i18n';
import type { Language } from '@erp/mobile-i18n';

/** Unanswered this long, the answer is no: nothing is erased, and a phone left on the table with the question on it lets nobody into the new session. */
export const ANSWER_MS = 2 * 60_000;

export function askErase(language: Language, schedule: (ms: number, run: () => void) => () => void): Promise<boolean> {
  return new Promise((resolve) => {
    const cancel = schedule(ANSWER_MS, () => resolve(false));
    const answer = (yes: boolean) => () => {
      cancel();
      resolve(yes);
    };
    Alert.alert(translate(language, 'signin.title'), translate(language, 'signin.unsent_of_other'), [
      { text: translate(language, 'setup.continue'), style: 'destructive', onPress: answer(true) },
      { text: translate(language, 'lock.sign_out.cancel'), style: 'cancel', onPress: answer(false) },
    ], { cancelable: false });
  });
}
