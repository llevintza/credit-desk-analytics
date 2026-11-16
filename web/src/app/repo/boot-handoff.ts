/**
 * ADR-0035: once the GitHub access callback fragment is consumed the tab navigates away, so it must not bootstrap
 * the SPA. Lives here, not in `main.ts`, so both arms are unit-tested and `main.ts` stays branch-free.
 */
export function bootUnlessHandedOff(consumeFragment: () => boolean, start: () => void): void {
  if (!consumeFragment()) start();
}
