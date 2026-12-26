// S1.76b (FR-HRM-MSEC-08, R-1801): what the sign-in page says when the address has had too many failed sign-ins, before any of the customer's texts are loaded.
import { afterEach, describe, expect, it } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import { I18nRoot } from '@erp/i18n';
import { ApiProblem } from '../api/client';
import { ProblemBanner } from './auth-layout';

afterEach(cleanup);

describe('FR-HRM-MSEC-08 the sign-in page after too many attempts', () => {
  it.each([
    [429, 'errors.api.rate_limited', 'Too many attempts. Wait a minute and try again.'],
    [503, 'errors.http.503', 'The server is busy. Please try again in a few seconds.'],
    [500, 'errors.http.500', 'Something went wrong. Try again, and if it keeps happening, contact support.'],
  ])('a %i says it in plain words', async (status, key, text) => {
    render(<I18nRoot locale="en"><ProblemBanner error={new ApiProblem(status, key, [], {}, null)} /></I18nRoot>);
    expect(await screen.findByText(text)).toBeTruthy();
  });
});
