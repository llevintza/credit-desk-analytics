import { bootstrapApplication } from '@angular/platform-browser';
import { appConfig } from './app/app.config';
import { App } from './app/app';
import { startUnlessFramed } from './app/core/frame-guard';
import { shouldBootstrapAfterHandoff } from './app/repo/boot-handoff';
import { consumeCallbackFragment } from './app/repo/github-access';

// ADR-0035: read the GitHub access check's fragment before the Angular router claims the URL.
if (shouldBootstrapAfterHandoff(consumeCallbackFragment())) {
  // #66: never start inside a frame (the Pages copy can't send frame-ancestors).
  startUnlessFramed(window, document, () => bootstrapApplication(App, appConfig)).catch((err) =>
    console.error(err),
  );
}
// else: navigating away to the repo / intake form / invitations; don't bootstrap the SPA in this tab.
