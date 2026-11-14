import { bootstrapApplication } from '@angular/platform-browser';
import { appConfig } from './app/app.config';
import { App } from './app/app';
import { startUnlessFramed } from './app/core/frame-guard';
import { consumeCallbackFragment } from './app/repo/github-access';

// ADR-0035: read the GitHub access check's fragment before the Angular router claims the URL.
if (consumeCallbackFragment()) {
  // Navigating away to the repo / intake form / invitations; don't bootstrap the SPA in this tab.
} else {
  // #66: never start inside a frame (the Pages copy can't send frame-ancestors).
  startUnlessFramed(window, document, () => bootstrapApplication(App, appConfig)).catch((err) => console.error(err));
}
