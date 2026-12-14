// Lint rules of the mobile workspace (slice S1.65a item 2): the same philosophy as web/eslint.config.js: TypeScript strict rules, accessibility,
// no literal user-facing text, tokens only, logical properties only, no data in plain storage, the injected clock.
import js from '@eslint/js';
import tseslint from 'typescript-eslint';
import jsxA11y from 'eslint-plugin-jsx-a11y';
import reactHooks from 'eslint-plugin-react-hooks';
import globals from 'globals';
import local from './tools/eslint-rules/index.js';

export default tseslint.config(
  { ignores: ['**/node_modules/**', '**/dist/**', 'apps/app/android/**', 'apps/app/ios/**', '**/*.g.ts', '**/generated/**', 'tests/previous/**', 'coverage/**'] },
  js.configs.recommended,
  ...tseslint.configs.strict,
  {
    files: ['**/*.{ts,tsx}'],
    languageOptions: { globals: { ...globals.node } },
    plugins: { 'jsx-a11y': jsxA11y, 'react-hooks': reactHooks, local },
    rules: {
      'react-hooks/rules-of-hooks': 'error',
      'react-hooks/exhaustive-deps': 'error',
      'local/no-literal-text': 'error',
      'local/no-raw-style': 'error',
      '@typescript-eslint/consistent-type-imports': 'error',
      'no-restricted-imports': ['error', {
        patterns: [{ group: ['@react-native-async-storage/*', 'react-native-mmkv', 'i18next', 'react-i18next', 'native-base', 'react-native-paper', '@gorhom/*'], message: 'Plain storage may not hold tokens or personal data (MSEC-02); only the approved libraries may be used (ADR-mobile-stack, D-09).' }],
      }],
      'no-restricted-syntax': ['error',
        { selector: "CallExpression[callee.object.name='Date'][callee.property.name='now']", message: 'Use the injected clock.' },
        { selector: "NewExpression[callee.name='Date'][arguments.length=0]", message: 'Use the injected clock.' },
        { selector: "CallExpression[callee.object.name='console']", message: 'No console output: a log line must never carry a token or a personal value (MSEC-10).' },
      ],
    },
  },
  {
    // Tests, scripts and tools may hold literal text, read the clock and print.
    files: ['**/*.test.{ts,tsx}', '**/tests/**', '**/scripts/**', 'tools/**', '*.config.{js,ts}', '**/*.config.{js,ts,cjs}'],
    languageOptions: { globals: { ...globals.node } },
    rules: { 'local/no-literal-text': 'off', 'no-restricted-syntax': 'off', '@typescript-eslint/no-non-null-assertion': 'off', '@typescript-eslint/no-explicit-any': 'off', 'local/no-raw-style': 'off' },
  },
  { files: ['**/*.{js,mjs,cjs}'], languageOptions: { globals: { ...globals.node } }, rules: { '@typescript-eslint/no-require-imports': 'off' } },
);
