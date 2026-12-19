// S1.78c item 6: a `.catalog` file is an asset (metro.config.js); importing it gives its asset number, never its text.
declare module '*.catalog' {
  const asset: number;
  export default asset;
}
