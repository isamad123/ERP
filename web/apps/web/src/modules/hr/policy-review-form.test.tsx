// The probation policy names the form of the review (G30; FR-HRM-ONB-12): the published probation forms of the company by name, none, the code as text when the list cannot be read, and in Urdu.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import type { ParamSchema } from '../../api/policies';
import { json, problem, serve, shell, show } from '../hrm/leave-test-kit';
import { ParameterForm } from './policy-form';

const SCHEMA: ParamSchema = { type: 'object', additionalProperties: false, required: [], properties: { reviewForm: { type: 'string', minLength: 1, maxLength: 60, title: 'hrm.policy.param.probation.review_form' } } };
const form = (o: Record<string, unknown>) => ({ id: 'f', companyId: 'c1', code: 'PROB', nameI18n: { en: 'Probation form', ur: 'آزمائشی فارم' }, purpose: 'probation_review', isActive: true, activeVersionId: 'v1', rowVersion: 1, ...o });

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('G30 FR-HRM-ONB-12 the review form of the probation policy', () => {
  it('offers the published probation forms of the company by name, and "no form"', async () => {
    serve(() => json({ items: [form({}), form({ code: 'OLD', nameI18n: { en: 'Retired form' }, isActive: false }), form({ code: 'DRAFT', nameI18n: { en: 'Draft form' }, activeVersionId: null }), form({ code: 'APP', nameI18n: { en: 'Appraisal' }, purpose: 'appraisal' })] }));
    const onChange = vi.fn();
    show(<ParameterForm schema={SCHEMA} value={{}} companyId="c1" onChange={onChange} />, shell([]));
    const field = await screen.findByRole('button', { name: /Review form/ });
    await vi.waitFor(() => expect((field as HTMLButtonElement).disabled).toBe(false));
    await userEvent.click(field);
    expect((await screen.findAllByRole('option')).map((o) => o.textContent)).toEqual(['No form: outcome and comments only', 'Probation form (PROB)']);
    await userEvent.click(screen.getByRole('option', { name: 'Probation form (PROB)' }));
    expect(onChange).toHaveBeenCalledWith({ reviewForm: 'PROB' });
  });

  it('keeps the code as a text field when the forms cannot be read', async () => {
    serve(() => problem('errors.access.forbidden', 403));
    show(<ParameterForm schema={SCHEMA} value={{ reviewForm: 'PROB' }} companyId="c1" onChange={vi.fn()} />, shell([]));
    expect((await screen.findByRole('textbox', { name: /Review form/ })).getAttribute('value')).toBe('PROB');
  });
});
