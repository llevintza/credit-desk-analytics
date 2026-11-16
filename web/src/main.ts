import { bootstrapApplication } from '@angular/platform-browser';
import { appConfig } from './app/app.config';
import { App } from './app/app';
import { startUnlessFramed } from './app/core/frame-guard';
import { bootUnlessHandedOff } from './app/repo/boot-handoff';
import { consumeCallbackFragment } from './app/repo/github-access';

// ADR-0035: read the GitHub access check's fragment before the Angular router claims the URL; a consumed answer
// navigates this tab away, so it doesn't bootstrap. #66: never start inside a frame (the Pages copy can't send
// frame-ancestors).
bootUnlessHandedOff(consumeCallbackFragment, () =>
  startUnlessFramed(window, document, () => bootstrapApplication(App, appConfig)).catch((err) => console.error(err)),
);
