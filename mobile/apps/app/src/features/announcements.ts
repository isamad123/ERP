// The announcements function (S1.71a) as a feature of the build (S1.78c item 8).
import { newsOfflineFeatures, registerNews } from '../news/register';
import type { AppFeature } from './types';

export const feature: AppFeature = {
  code: 'announcements',
  register: (shell) => void registerNews(shell),
  offline: newsOfflineFeatures,
};
