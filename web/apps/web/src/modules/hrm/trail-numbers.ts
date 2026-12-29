// The employee numbers of the work-trail forms: the shared lookup, kept in the trails' own query key so that leaving the screen drops it (R-2332).
import type { TrailNumber } from '../../api/trails';
import { numbersIn, useEmployeeNumbers as useNumbers } from '../hr/employee-numbers';
import { TRAILS_KEY } from './trail-parts';

export { numbersIn };
export const useEmployeeNumbers = (company: string, text: string, ids: readonly string[], named: readonly TrailNumber[]) => useNumbers(company, text, ids, named, TRAILS_KEY);
