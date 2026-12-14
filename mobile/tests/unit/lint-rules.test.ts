// Proves the lint rules of the mobile workspace refuse what the front-end rules forbid (S1.65a item 2): a rule that never fires protects nothing.
import { ESLint } from 'eslint';

async function messages(code: string, file = 'apps/app/src/Example.tsx') {
  const eslint = new ESLint({ cwd: process.cwd() });
  const [result] = await eslint.lintText(code, { filePath: file });
  return result?.messages.map((m) => m.ruleId) ?? [];
}

describe('mobile lint rules (S1.65a)', () => {
  it('refuses literal user text in JSX and in read attributes', async () => {
    expect(await messages('export const A = () => <Text accessibilityLabel="Save">Save</Text>;')).toContain('local/no-literal-text');
  });

  it('refuses raw colours, raw sizes and physical directions in a style', async () => {
    const code = "import { StyleSheet } from 'react-native'; export const s = StyleSheet.create({ a: { color: '#ff0000', padding: 12, marginLeft: 4, textAlign: 'left' } });";
    const ids = await messages(code);
    expect(ids.filter((id) => id === 'local/no-raw-style').length).toBeGreaterThanOrEqual(4);
  });

  it('accepts theme values and logical properties', async () => {
    const code = "import { StyleSheet } from 'react-native'; const theme = { x: 1 }; export const s = StyleSheet.create({ a: { padding: theme.x, marginStart: theme.x, textAlign: 'start', margin: 0 } });";
    expect(await messages(code)).not.toContain('local/no-raw-style');
  });

  it('refuses console output, the system clock, and plain storage packages', async () => {
    expect(await messages("console.log('x');", 'packages/api-client/src/x.ts')).toContain('no-restricted-syntax');
    expect(await messages('export const t = Date.now();', 'packages/api-client/src/x.ts')).toContain('no-restricted-syntax');
    expect(await messages("import s from '@react-native-async-storage/async-storage'; export default s;", 'packages/api-client/src/x.ts')).toContain('no-restricted-imports');
  });
});
