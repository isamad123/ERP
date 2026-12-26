// What a release bundle leaves out of its libraries (S1.71c R-1741, S1.76a R-1971, S1.81e R-2261): modules a library's front door brings along and nothing in the app ever asks for. They are
// empty in a release; a debug build keeps them. Read by metro.config.js; `scripts/left-out-check.mjs` (part of `pnpm budget --features`, so of CI) reads every module of the finished bundle and
// fails when one of them names a component left out here, and tests/unit/release-bundle.test.ts does the same for the app's own sources.

/** React Native components behind `react-native`'s front door: the name the front door gives, and the module it asks for. */
const REACT_NATIVE = {
  Button: './Libraries/Components/Button',
  DrawerLayoutAndroid: './Libraries/Components/DrawerAndroid/DrawerLayoutAndroid',
  FlatList: './Libraries/Lists/FlatList',
  KeyboardAvoidingView: './Libraries/Components/Keyboard/KeyboardAvoidingView',
  PushNotificationIOS: './Libraries/PushNotificationIOS/PushNotificationIOS',
  SectionList: './Libraries/Lists/SectionList',
  Touchable: './Libraries/Components/Touchable/Touchable',
  TouchableHighlight: './Libraries/Components/Touchable/TouchableHighlight',
  TouchableNativeFeedback: './Libraries/Components/Touchable/TouchableNativeFeedback',
  TouchableOpacity: './Libraries/Components/Touchable/TouchableOpacity',
  TouchableWithoutFeedback: './Libraries/Components/Touchable/TouchableWithoutFeedback',
  VirtualizedList: './Libraries/Lists/VirtualizedList',
  VirtualizedSectionList: './Libraries/Lists/VirtualizedSectionList',
};

/** [the module that asks, what it asks for] */
const RULES = [
  [null, 'expo/devtools'], // expo-sqlite's database inspector asks for it only while `__DEV__` (R-1741)
  [/[\\/]expo-sqlite[\\/]build[\\/]index\.js$/, './hooks'], // the React provider: the app opens its encrypted database itself (R-1971)
  ...Object.values(REACT_NATIVE).map((name) => [/[\\/]react-native[\\/]index\.js$/, name]),
  // `Animated.FlatList` and `Animated.SectionList`, and the lists behind them. What Modal needs of this library (the context resetter) stays.
  [/[\\/]react-native[\\/]Libraries[\\/]Animated[\\/]components[\\/]AnimatedFlatList\.js$/, '../../Lists/FlatList'],
  [/[\\/]react-native[\\/]Libraries[\\/]Animated[\\/]components[\\/]AnimatedSectionList\.js$/, '../../Lists/SectionList'],
  [/[\\/]@react-native[\\/]virtualized-lists[\\/]index\.js$/, './Lists/VirtualizedList'],
  [/[\\/]@react-native[\\/]virtualized-lists[\\/]index\.js$/, './Lists/VirtualizedSectionList'],
];

const leftOut = (origin, name) => RULES.some(([from, what]) => what === name && (from === null || from.test(origin)));

module.exports = { REACT_NATIVE, leftOut };
