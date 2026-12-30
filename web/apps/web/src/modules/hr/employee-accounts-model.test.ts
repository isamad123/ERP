// What a form about payment accounts sends (slice G4, R-3626; FR-HRM-EMP-06): one account takes the rest on every day, so the account that had it moves in the same request.
import { describe, expect, it } from 'vitest';
import { changesOf, emptyForm, problemsOf, restNext, restNow, restPlanned, standing, type Account, type AccountForm } from './employee-accounts-model';

const DAY = '2027-01-10';
const main: Account = { id: 'm', paymentMode: 'bank_transfer', bankId: 'k1', accountTitle: 'Ali', iban: '****1', accountNumber: '****2', splitKind: 'remainder', splitValue: null, priority: 1, validFrom: '2026-01-01', validTo: null, rowVersion: 4 };
const small: Account = { id: 's', paymentMode: 'bank_transfer', bankId: 'k2', accountTitle: 'Ali S', iban: '****3', accountNumber: null, splitKind: 'percent', splitValue: 25, priority: 2, validFrom: '2026-01-01', validTo: null, rowVersion: 7 };
const past: Account = { ...main, id: 'old', validFrom: '2025-01-01', validTo: '2026-01-01', rowVersion: 2 };
const form = (patch: Partial<AccountForm> = {}, target: Account | null = null): AccountForm => ({ ...emptyForm(DAY, target), ...patch });
const typed = { bankId: 'k9', accountTitle: ' Ali Khan ', iban: ' PK1 ' };

describe('FR-HRM-EMP-06 the changes of one request', () => {
  it('a second account by percentage or amount leaves the first one alone and is numbered by the server', () => {
    expect(changesOf(form({ ...typed, share: 'percent', value: '30' }), null, [main, past])).toEqual([
      { action: 'add', validFrom: DAY, paymentMode: 'bank_transfer', bankId: 'k9', accountTitle: 'Ali Khan', iban: 'PK1', splitKind: 'percent', splitValue: '30' }]);
    expect(changesOf(form({ ...typed, share: 'amount', value: '12,500.50', order: '3' }), null, [main])[0]).toMatchObject({ splitKind: 'amount', splitValue: '12500.50', priority: 3 });
  });

  it('a new account for the whole pay stops the old one that day, or leaves it a share, in the same request', () => {
    const f = form(typed);
    expect(restNow(f, null, [past, main])?.id).toBe('m'); // not the one that ended long ago
    expect(changesOf(f, null, [past, main])[1]).toEqual({ action: 'end', id: 'm', rowVersion: 4, validTo: DAY });
    expect(changesOf({ ...f, other: 'percent', otherValue: '10' }, null, [main])[1]).toEqual({ action: 'change', id: 'm', rowVersion: 4, effectiveFrom: DAY, splitKind: 'percent', splitValue: '10' });
    expect(changesOf(form(typed), null, [])).toHaveLength(1);
  });

  it('an account that has not started before that day takes the new details itself: it cannot stop on its first day', () => {
    const fresh = { ...main, validFrom: DAY };
    expect(changesOf(form(typed), null, [fresh])).toEqual([
      { action: 'change', id: 'm', rowVersion: 4, effectiveFrom: DAY, paymentMode: 'bank_transfer', bankId: 'k9', accountTitle: 'Ali Khan', iban: 'PK1', clearAccountNumber: true }]);
  });

  it('when an account gives up the rest, the chosen other one takes it', () => {
    const f = form({ share: 'amount', value: '100', rest: 's' }, main);
    expect(restNext(f, main, [main, small]).map((a) => a.id)).toEqual(['s']);
    expect(problemsOf({ ...f, rest: '' }, main, [main, small])).toEqual({ rest: 'required' });
    expect(changesOf(f, main, [main, small]).map((c) => [c.id, c.splitKind])).toEqual([['m', 'amount'], ['s', 'remainder']]);
    // The other way round: the small one takes the rest and the main one has to say what it gets.
    expect(changesOf(form({ share: 'remainder', other: 'amount', otherValue: '50' }, small), small, [main, small]).map((c) => [c.id, c.splitKind])).toEqual([['s', 'remainder'], ['m', 'amount']]);
  });

  it('R-3716 an account planned for later keeps its day: a new one gets the rest until then, one that stands is told', () => {
    const until = { ...main, validTo: '2027-02-01' };
    const planned = { ...main, id: 'p', validFrom: '2027-02-01', rowVersion: 1 };
    const f = form(typed);
    expect([restNow(f, null, [planned, until])?.id, restPlanned(f, null, [planned, until])?.id]).toEqual(['m', 'p']);
    expect(changesOf(f, null, [until, planned])).toEqual([
      expect.objectContaining({ action: 'add', validFrom: DAY, validTo: '2027-02-01' }), { action: 'end', id: 'm', rowVersion: 4, validTo: DAY }]);
    expect(restNow(f, null, [planned])).toBeNull(); // it has not started: it is not stopped before its first day
    expect(changesOf(f, null, [planned])).toEqual([expect.objectContaining({ action: 'add', validTo: '2027-02-01' })]);
    // From the day it starts, or for a share only, nothing is in the way.
    expect(restPlanned(form({ ...typed, from: '2027-02-01' }), null, [until, planned])).toBeNull();
    expect(restPlanned(form({ ...typed, share: 'percent', value: '5' }), null, [until, planned])).toBeNull();
    expect(problemsOf(form({ share: 'remainder' }, small), small, [until, small, planned])).toEqual({ share: 'planned' });
  });

  it('R-3714 what was not touched is what stands now, what was typed stays', () => {
    const was = emptyForm(DAY, main);
    const now = emptyForm(DAY, { ...main, accountTitle: 'Ali K', splitKind: 'percent', splitValue: 40 });
    expect(standing({ ...was, iban: 'PK2' }, was, now)).toMatchObject({ iban: 'PK2', accountTitle: 'Ali K', share: 'percent', value: '40' });
    expect(standing({ ...was, accountTitle: 'Mine' }, was, now).accountTitle).toBe('Mine');
  });

  it('keeps the stored number, and one typed number replaces both stored ones', () => {
    const kept = changesOf(form({}, main), main, [main])[0]!;
    expect(kept).toMatchObject({ accountTitle: 'Ali', bankId: 'k1', splitKind: 'remainder' });
    expect(Object.keys(kept).filter((k) => /iban|number/i.test(k))).toEqual([]);
    expect(changesOf(form({ iban: 'PK2' }, main), main, [main])[0]).toMatchObject({ iban: 'PK2', clearAccountNumber: true });
    expect(changesOf(form({ accountNumber: '99' }, main), main, [main])[0]).toMatchObject({ accountNumber: '99', clearIban: true });
    expect(changesOf(form({ paymentMode: 'cash' }, main), main, [main])[0]).toEqual({ action: 'change', id: 'm', rowVersion: 4, effectiveFrom: DAY, paymentMode: 'cash', splitKind: 'remainder' });
  });

  it('sees what is missing or no number, and nothing more', () => {
    expect(problemsOf(form({}), null, [])).toEqual({ bankId: 'required', accountTitle: 'required', iban: 'required' });
    expect(problemsOf(form({ paymentMode: 'mobile_wallet', accountTitle: 'A', accountNumber: '0300' }), null, [])).toEqual({ bankId: 'required' }); // a wallet needs its provider
    expect(problemsOf(form({ paymentMode: 'cash' }), null, [])).toEqual({});
    expect(problemsOf(form({ paymentMode: 'cash', share: 'percent', value: '101', order: 'x', from: '' }), null, [])).toEqual({ value: 'percent', order: 'number', from: 'required' });
    for (const value of ['0', '1,5', 'ten', '1.23456']) expect(problemsOf(form({ paymentMode: 'cash', share: 'amount', value }), null, [])).toEqual({ value: 'number' });
    expect(problemsOf(form({ ...typed, other: 'percent' }), null, [main])).toEqual({ otherValue: 'required' });
    expect(problemsOf(form({}, main), main, [main])).toEqual({});
    expect(problemsOf(form({ bankId: 'k9' }, main), main, [main])).toEqual({ iban: 'required' }); // another bank is another account
  });

  it('starts on the first possible day, or with the account when that is later', () => {
    expect(emptyForm(DAY, main)).toMatchObject({ from: DAY, share: 'remainder', value: '' });
    expect(emptyForm(DAY, { ...small, validFrom: '2027-03-01' })).toMatchObject({ from: '2027-03-01', share: 'percent', value: '25' });
  });
});
