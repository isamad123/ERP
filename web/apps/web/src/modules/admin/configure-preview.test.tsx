// Any screen in a chosen language and direction (S1.74d2; FR-ADM-LOC-06): seen in this tab only, never saved as the person's own, and ended by the banner or by another language.
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { cleanup, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { useText } from '@erp/i18n';
import { DisplayProvider, useDisplay } from '../../app/display-context';
import { ShellValueProvider } from '../../shell/context';
import PreviewTab, { directionFor } from './configure-preview';
import PreviewBanner from './configure-preview-banner';
import { shell } from './access-test-support';

const root = document.documentElement;
beforeEach(() => { localStorage.clear(); root.lang = 'en'; root.dir = 'ltr'; });
afterEach(cleanup);

function AnyScreen() {
  const { t } = useText();
  const { display, setDisplay } = useDisplay();
  return <><p data-testid="text">{t('common.cancel')}</p><button onClick={() => setDisplay({ ...display, theme: 'dark' })}>dark</button><button onClick={() => setDisplay({ ...display, language: 'en' })}>english</button></>;
}

const open = () => render(<DisplayProvider><ShellValueProvider value={shell([])}><PreviewBanner /><AnyScreen /><PreviewTab /></ShellValueProvider></DisplayProvider>);
const stored = () => (JSON.parse(localStorage.getItem('erp.display') ?? '{}') as { language?: string }).language;

describe('FR-ADM-LOC-06 preview in a chosen language and direction', () => {
  it('shows every screen in the language, with a banner in the person\'s own, and saves nothing', async () => {
    open();
    const user = userEvent.setup();
    const english = screen.getByTestId('text').textContent;
    expect(screen.queryByRole('region', { name: 'Preview' })).toBeNull();
    await user.click(screen.getByRole('button', { name: 'Start the preview' }));
    const banner = await screen.findByRole('region', { name: 'Preview' });
    expect(banner.textContent).toContain('Preview: Urdu, Right to left. Only you see this.');
    expect([root.lang, root.dir]).toEqual(['ur', 'rtl']);
    expect(screen.getByTestId('text').textContent).not.toBe(english);
    expect(stored()).toBeUndefined();

    // Another theme during the preview keeps it, and does not make Urdu the person's own language.
    await user.click(screen.getByRole('button', { name: 'dark' }));
    await waitFor(() => expect(root.getAttribute('data-theme')).toBe('dark'));
    expect([root.lang, stored()]).toEqual(['ur', 'en']);

    await user.click(within(screen.getByRole('region', { name: 'Preview' })).getByRole('button', { name: 'End the preview' }));
    await waitFor(() => expect([root.lang, root.dir]).toEqual(['en', 'ltr']));
    expect(screen.getByTestId('text').textContent).toBe(english);
  });

  it('ends when the person chooses a language of their own', async () => {
    open();
    const user = userEvent.setup();
    await user.click(screen.getByRole('button', { name: 'Start the preview' }));
    await screen.findByRole('region', { name: 'Preview' });
    await user.click(screen.getByRole('button', { name: 'english' }));
    await waitFor(() => expect(screen.queryByRole('region', { name: 'Preview' })).toBeNull());
    expect([root.lang, root.dir, stored()]).toEqual(['en', 'ltr', 'en']);
  });

  it('takes the direction of the language unless one is chosen', () => {
    expect([directionFor('ur', 'auto'), directionFor('en', 'auto'), directionFor('en', 'rtl'), directionFor('ur', 'ltr')]).toEqual(['rtl', 'ltr', 'rtl', 'ltr']);
  });
});
