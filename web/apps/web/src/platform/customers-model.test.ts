// Slice S1.17b: the pure rules of the console's customer screens.
import { describe, expect, it } from 'vitest';
import { changeBody, cleanFilters, EMPTY_CHANGE, EMPTY_WIZARD, hostsOf, parseLimits, provisionBody, sameFilters, sizeOf, stepProblems, type WizardDraft } from './customers-model';
import { customerQuery } from './api';

describe('FR-ADM-PLT-01 customer filters', () => {
  it('drops empty and "any" entries and trims text', () => {
    expect(cleanFilters({ q: '  acme ', status: 'any', edition: '', module: 'hrm', desc: false, sort: 'name' })).toEqual({ q: 'acme', module: 'hrm', sort: 'name' });
  });

  it('compares filter sets without regard to order or empty entries', () => {
    expect(sameFilters({ q: 'a', status: 'active' }, { status: 'active', q: 'a', health: 'any' })).toBe(true);
    expect(sameFilters({ q: 'a' }, { q: 'b' })).toBe(false);
  });

  it('builds the list address from filters and paging', () => {
    expect(customerQuery({ q: 'acme', licence: 'warning', desc: true }, { limit: 50, offset: 0 })).toBe('q=acme&licence=warning&desc=true&limit=50&offset=0');
  });

  it('shows storage in the largest unit that keeps a number below 1024', () => {
    expect(sizeOf(null)).toBeNull();
    expect(sizeOf(512)).toEqual({ value: 512, unit: 'B' });
    expect(sizeOf(1536)).toEqual({ value: 1.5, unit: 'KB' });
    expect(sizeOf(5 * 1024 ** 3)).toEqual({ value: 5, unit: 'GB' });
  });
});

const valid: WizardDraft = {
  ...EMPTY_WIZARD, code: 'acme', name: 'Acme', legalName: 'Acme (Private) Limited', cluster: 'pk-main', regionCode: 'pk-1', hosts: 'acme.example.com, hr.acme.example.com',
  adminEmail: 'owner@acme.example.com', adminName: 'Owner', signed: JSON.stringify({ payload: { tenant: 'acme' }, key_id: 'k', signature: 'AAAA' }),
};

describe('FR-ADM-PLT-02 the wizard checks each step before it moves on', () => {
  it('accepts a complete draft on every step', () => {
    for (const step of ['details', 'cluster', 'edition', 'domain', 'admin', 'review'] as const) expect(stepProblems(step, valid)).toEqual([]);
  });

  it('names what is wrong with the details', () => {
    expect(stepProblems('details', { ...valid, code: 'Acme!', name: ' ', countryCode: 'P', currencyCode: 'PKRR', sizeProfile: 'huge' })).toEqual(['code', 'name', 'countryCode', 'currencyCode', 'sizeProfile']);
    expect(stepProblems('details', { ...valid, code: 'a' })).toEqual(['code']);
  });

  it('needs a cluster, valid host names and an e-mail address', () => {
    expect(stepProblems('cluster', { ...valid, cluster: '' })).toEqual(['cluster']);
    expect(stepProblems('domain', { ...valid, hosts: '' })).toEqual(['hosts']);
    expect(stepProblems('domain', { ...valid, hosts: 'acme.example.com not a host' })).toEqual(['hosts']);
    expect(stepProblems('admin', { ...valid, adminEmail: 'owner@', adminName: '' })).toEqual(['adminEmail', 'adminName']);
  });

  it('accepts the signed entitlement only for this customer code', () => {
    expect(stepProblems('review', { ...valid, signed: '' })).toEqual(['signed']);
    expect(stepProblems('review', { ...valid, signed: 'not json' })).toEqual(['signed']);
    expect(stepProblems('review', { ...valid, signed: JSON.stringify({ payload: { tenant: 'other' }, signature: 'x' }) })).toEqual(['signed']);
    expect(stepProblems('review', { ...valid, signed: JSON.stringify({ payload: { tenant: 'acme' } }) })).toEqual(['signed']);
  });

  it('sends the draft as the server takes it', () => {
    const body = provisionBody({ ...valid, countryCode: 'pk', currencyCode: 'pkr' });
    expect(body).toMatchObject({ code: 'acme', countryCode: 'PK', currencyCode: 'PKR', cluster: 'pk-main', regionCode: 'pk-1', hosts: ['acme.example.com', 'hr.acme.example.com'], adminEmail: 'owner@acme.example.com' });
    expect(hostsOf(' A.example.com,\nb.example.com  ')).toEqual(['a.example.com', 'b.example.com']);
  });
});

describe('FR-ADM-PLT-03 an entitlement change keeps what is not written', () => {
  it('reads limits as key=number', () => {
    expect(parseLimits('users.named=40, storage.gb = 20')).toEqual({ 'users.named': 40, 'storage.gb': 20 });
    expect(parseLimits('')).toEqual({});
    expect(parseLimits('users.named=forty')).toBeNull();
    expect(parseLimits('users.named=-1')).toBeNull();
  });

  it('sends only the filled boxes', () => {
    expect(changeBody({ ...EMPTY_CHANGE, reason: ' more seats ', effectiveFrom: '2027-01-01', limits: 'users.named=40', modules: 'hrm, payroll' })).toEqual({
      reason: 'more seats', effectiveFrom: '2027-01-01', limits: { 'users.named': 40 }, modules: ['hrm', 'payroll'],
    });
    expect(changeBody({ ...EMPTY_CHANGE, reason: 'r', clearExpiry: true, expiresAt: '2030-01-01', clearMaintenance: true })).toEqual({ reason: 'r', clearExpiry: true, clearMaintenance: true });
    expect(changeBody({ ...EMPTY_CHANGE, limits: 'bad' })).toBeNull();
  });
});
