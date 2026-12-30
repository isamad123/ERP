// A text that does not exist (R-3444): an error in every test and in development, one key on an otherwise whole page in the production build.
import { cleanup, render, screen } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { I18nRoot, useText, type MessageKey } from './index';

afterEach(() => { cleanup(); vi.restoreAllMocks(); });

function Page() {
  const { t } = useText();
  return <><p>{t('no.such.text' as MessageKey)}</p><p>{t('common.cancel' as MessageKey)}</p></>;
}

describe('R-3444 a text that does not exist', () => {
  it('stops the page in tests and in development', () => {
    vi.spyOn(console, 'error').mockImplementation(() => undefined);
    expect(() => render(<I18nRoot locale="en"><Page /></I18nRoot>)).toThrow(/no\.such\.text/);
  });

  it('leaves the rest of the page standing in the production build', () => {
    render(<I18nRoot locale="en" forgiving><Page /></I18nRoot>);
    expect(screen.getByText('no.such.text')).toBeTruthy();
    expect(screen.getByText('Cancel')).toBeTruthy();
  });
});
