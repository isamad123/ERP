// S1.66b web tests (FR-HRM-REC-05, REC-06, REC-07): the wall-clock time of an interview becomes the right instant in the company's time zone, and both languages
// carry the same keys for the new screens.
import { describe, expect, it } from 'vitest';
import en from '@erp/i18n/messages/recruitmentFlow.en.json';
import ur from '@erp/i18n/messages/recruitmentFlow.ur.json';
import { zonedToIso } from './recruitment-flow';

describe('FR-HRM-REC-06 interview time', () => {
  it('FR-HRM-REC-06_reads_the_company_wall_clock_in_its_zone', () => {
    expect(zonedToIso('2027-03-01', '10:30', 'Asia/Karachi')).toBe('2027-03-01T05:30:00.000Z');
    expect(zonedToIso('2027-03-01', '00:15', 'Asia/Karachi')).toBe('2027-02-28T19:15:00.000Z');
  });
  it('FR-HRM-REC-06_refuses_a_malformed_date_or_time', () => {
    expect(zonedToIso('01/03/2027', '10:30', 'Asia/Karachi')).toBeNull();
    expect(zonedToIso('2027-03-01', 'ten', 'Asia/Karachi')).toBeNull();
  });
});

describe('FR-HRM-REC-05 catalogues', () => {
  it('FR-HRM-REC-05_english_and_urdu_have_the_same_keys', () => {
    expect(Object.keys(ur).sort()).toEqual(Object.keys(en).sort());
  });
});
