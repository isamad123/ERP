import { act, cleanup, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { I18nRoot } from '@erp/i18n';
import { useState } from 'react';
import { afterEach, expect, test } from 'vitest';
import { ComboBoxField, type Option } from './Fields';

afterEach(cleanup);

const LAILA: Option = { id: 'p1', label: 'Laila Seed', detail: 'E-7' };

function Page({ told }: { told: (option: Option | null) => void }) {
  const [value, setValue] = useState<Option | null>(null);
  return (
    <>
      <ComboBoxField label="Person" search={find} value={value} onChange={(option) => { told(option); setValue(option); }} />
      <button type="button">Elsewhere</button>
      <p>{value ? `chosen ${value.id}` : 'nobody'}</p>
    </>
  );
}
/** A server that finds somebody by part of the name and not by the name as it is written. */
const find = async (text: string) => (text === 'Lai' ? [LAILA] : []);

test('R-3271 the choice stays when the field is left, also when the search for the written name finds nobody', async () => {
  const told: (Option | null)[] = [];
  render(<I18nRoot locale="en"><Page told={(o) => told.push(o)} /></I18nRoot>);
  const box = screen.getByRole('combobox', { name: 'Person' });
  await userEvent.type(box, 'Lai');
  await userEvent.click(await screen.findByRole('option', { name: /Laila Seed/ }));
  await waitFor(() => expect(box).toHaveProperty('value', 'Laila Seed'));
  await act(() => new Promise((done) => { setTimeout(done, 400); })); // the search for the written name has answered: nobody
  await userEvent.click(screen.getByRole('button', { name: 'Elsewhere' }));
  expect(screen.getByText('chosen p1')).toBeTruthy();
  expect(told).toEqual([LAILA]);
  // Emptying the box takes the choice away, as before.
  await userEvent.clear(box);
  await waitFor(() => expect(screen.getByText('nobody')).toBeTruthy());
});

test('R-3791 a box opened before its first search has answered says that it is searching, never that nothing matches', async () => {
  let answer: (found: Option[]) => void = () => undefined;
  const slow = () => new Promise<Option[]>((done) => { answer = done; });
  render(<I18nRoot locale="en"><ComboBoxField label="Person" search={slow} value={null} /></I18nRoot>);
  await userEvent.click(screen.getByRole('button'));
  expect(screen.queryByText('No matches')).toBeNull();
  expect(screen.getByText('Searching…')).toBeTruthy();
  await act(() => new Promise((done) => { setTimeout(done, 20); })); // the first search does not wait for typing
  await act(async () => { answer([LAILA]); });
  expect(await screen.findByRole('option', { name: /Laila Seed/ })).toBeTruthy();
});

test('R-3791 Enter pressed before the list of the new letters is there chooses nobody from the list before', async () => {
  const told: (Option | null)[] = [];
  const everybody: Option[] = [{ id: 'p0', label: 'Ahmed Seed' }, LAILA];
  const search = async (text: string) => everybody.filter((o) => o.label.toLowerCase().includes(text.toLowerCase()));
  render(<I18nRoot locale="en"><ComboBoxField label="Person" search={search} value={null} onChange={(o) => told.push(o)} /></I18nRoot>);
  const box = screen.getByRole('combobox', { name: 'Person' });
  await userEvent.click(screen.getByRole('button'));
  await screen.findByRole('option', { name: /Ahmed Seed/ });
  await userEvent.type(box, 'Lai{ArrowDown}{Enter}');
  expect(told.filter((o) => o !== null)).toEqual([]);
});
