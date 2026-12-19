// The attendance function (S1.68a) as a feature of the build (S1.78c item 8).
import { attendanceOfflineFeatures, registerAttendance } from '../attendance/register';
import type { AppFeature } from './types';

export const feature: AppFeature = {
  code: 'attendance',
  // the notice is asked in the person's chosen language
  register: (shell, p) => void registerAttendance(shell, { location: p.location, clock: p.clock, language: p.language, proof: p.proof }),
  offline: attendanceOfflineFeatures,
};
