import { Alert } from 'react-native';
import { translate } from '@erp/mobile-i18n';
import { ANSWER_MS, askErase } from './askErase';

type Button = { style?: string; onPress?: () => void };

describe('the question before unsent work of another person is erased (S1.76a R-1980; FR-HRM-OFF-12)', () => {
  const alert = jest.spyOn(Alert, 'alert').mockImplementation(() => undefined);
  const ask = (language: 'en' | 'ur' = 'en') => {
    const timers: { ms: number; run: () => void; off: boolean }[] = [];
    const answer = askErase(language, (ms, run) => { const t = { ms, run, off: false }; timers.push(t); return () => { t.off = true; }; });
    const [title, message, buttons, options] = alert.mock.calls.at(-1) as unknown as [string, string, Button[], { cancelable: boolean }];
    return { answer, timers, title, message, buttons, options };
  };

  it.each(['en', 'ur'] as const)('says in %s what would be lost and cannot be waved away', (language) => {
    const q = ask(language);
    expect(q.message).toBe(translate(language, 'signin.unsent_of_other'));
    expect(q.options).toEqual({ cancelable: false });
    expect(q.buttons.map((b) => b.style)).toEqual(['destructive', 'cancel']);
  });

  it('answers what the person chose and stops waiting', async () => {
    for (const [at, yes] of [[0, true], [1, false]] as const) {
      const q = ask();
      q.buttons[at]?.onPress?.();
      expect(await q.answer).toBe(yes);
      expect(q.timers.map((t) => t.off)).toEqual([true]);
    }
  });

  it('unanswered means no, also when "Continue" is pressed later', async () => {
    const q = ask();
    expect(q.timers[0]?.ms).toBe(ANSWER_MS);
    q.timers[0]?.run();
    q.buttons[0]?.onPress?.();
    expect(await q.answer).toBe(false);
  });
});
