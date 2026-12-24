// The decoder half of jpeg-js on its own (S1.71c, R-1741): the package's front door also loads its encoder, which the app never uses.
declare module 'jpeg-js/lib/decoder' {
  import type { decode } from 'jpeg-js';

  const decoder: typeof decode;
  export default decoder;
}
