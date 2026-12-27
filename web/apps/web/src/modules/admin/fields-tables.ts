// The lists of the product by their code (`hrm.employments`), as the pages about field security name them. Only the names of the files are read; the files themselves are not loaded.
export const TABLES = Object.keys(import.meta.glob('../../../../../generated/metadata/*.json')).map((path) => /([^/]+)\.json$/.exec(path)?.[1] ?? '').filter(Boolean).sort();
