// The menu texts are a lazy catalogue of the module chunk (S1.78b); in the application it is registered before any screen draws, so a
// component test of one screen registers it too.
import { registerMessages } from './packages/i18n/src';
import menuEn from './packages/i18n/messages/menu.en.json';
import menuUr from './packages/i18n/messages/menu.ur.json';

registerMessages({ en: menuEn, ur: menuUr });
