/**
 * ADR-0035: after a GitHub access callback fragment is consumed the tab navigates away, so this
 * tab must not bootstrap the SPA. Extracted from `main.ts` so both arms are unit-tested.
 */
export function shouldBootstrapAfterHandoff(fragmentConsumed: boolean): boolean {
  return !fragmentConsumed;
}
