// Style rules of the mobile app (slice S1.65a; CLAUDE.md front-end rules carried over to React Native): no raw colours, no raw sizes, only logical
// (start/end) properties. Values come from the theme generated from the design tokens (`@erp/mobile-theme`).
const PHYSICAL = new Set(['left', 'right', 'marginLeft', 'marginRight', 'paddingLeft', 'paddingRight', 'borderLeftWidth', 'borderRightWidth', 'borderLeftColor', 'borderRightColor',
  'borderTopLeftRadius', 'borderTopRightRadius', 'borderBottomLeftRadius', 'borderBottomRightRadius']);
const SIZES = new Set(['width', 'height', 'minWidth', 'minHeight', 'maxWidth', 'maxHeight', 'margin', 'marginTop', 'marginBottom', 'marginStart', 'marginEnd', 'marginHorizontal', 'marginVertical',
  'padding', 'paddingTop', 'paddingBottom', 'paddingStart', 'paddingEnd', 'paddingHorizontal', 'paddingVertical', 'fontSize', 'lineHeight', 'borderRadius', 'borderWidth', 'gap', 'rowGap', 'columnGap',
  'top', 'bottom', 'start', 'end', 'zIndex', 'elevation', 'fontWeight', 'letterSpacing']);
const COLOUR_KEY = /color$/i;
const COLOUR_VALUE = /^(#[0-9a-f]{3,8}|rgba?\(|hsla?\()/i;

export default {
  meta: {
    type: 'problem',
    docs: { description: 'styles use theme tokens and logical properties only' },
    messages: {
      physical: '"{{name}}" is a physical direction; use the logical start/end property (right-to-left safe).',
      alignment: 'textAlign "{{value}}" is physical; use "start" or "end".',
      colour: 'Raw colour in "{{name}}"; take it from the theme (design tokens).',
      size: 'Raw size in "{{name}}"; take it from the theme (design tokens). Only 0 is allowed.',
    },
    schema: [],
  },
  create(context) {
    return {
      Property(node) {
        const name = node.key.type === 'Identifier' ? node.key.name : node.key.type === 'Literal' ? String(node.key.value) : null;
        if (!name || node.value.type !== 'Literal') {
          if (name && PHYSICAL.has(name) && inStyle(node)) context.report({ node, messageId: 'physical', data: { name } });
          return;
        }
        if (!inStyle(node)) return;
        const value = node.value.value;
        if (PHYSICAL.has(name)) context.report({ node, messageId: 'physical', data: { name } });
        else if (name === 'textAlign' && (value === 'left' || value === 'right')) context.report({ node, messageId: 'alignment', data: { value } });
        else if (COLOUR_KEY.test(name) && typeof value === 'string' && COLOUR_VALUE.test(value)) context.report({ node, messageId: 'colour', data: { name } });
        else if (SIZES.has(name) && typeof value === 'number' && value !== 0) context.report({ node, messageId: 'size', data: { name } });
      },
    };
  },
};

/** A property of an object that is (or sits in) a style: an argument of StyleSheet.create, or an object under a `style` attribute or key. */
function inStyle(property) {
  for (let n = property.parent; n; n = n.parent) {
    if (n.type === 'CallExpression' && n.callee.type === 'MemberExpression' && n.callee.object.name === 'StyleSheet') return true;
    if (n.type === 'JSXAttribute' && n.name.name === 'style') return true;
    if (n.type === 'Property' && n.key.type === 'Identifier' && /style$/i.test(n.key.name)) return true;
  }
  return false;
}
