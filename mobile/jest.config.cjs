// One Jest run for the whole workspace (S1.65a item 2): the React Native preset for component tests, a node environment for the client layer.
module.exports = {
  projects: [
    {
      displayName: 'client-layer',
      testEnvironment: 'node',
      testMatch: ['<rootDir>/packages/*/src/**/*.test.ts', '<rootDir>/tests/unit/**/*.test.ts'],
      transform: { '^.+\\.tsx?$': ['babel-jest', { presets: ['babel-preset-expo'] }] },
      moduleFileExtensions: ['ts', 'tsx', 'js', 'json'],
    },
    {
      displayName: 'components',
      preset: 'jest-expo',
      testMatch: ['<rootDir>/apps/app/src/**/*.test.tsx', '<rootDir>/apps/app/src/**/*.test.ts'],
      transformIgnorePatterns: ['node_modules/(?!((jest-)?react-native|@react-native(-community)?|expo(nent)?|@expo(nent)?/.*|@expo-google-fonts/.*|react-navigation|@react-navigation/.*|@erp/.*))'],
    },
  ],
};
