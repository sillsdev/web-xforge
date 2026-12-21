// This file is required by karma.conf.js and loads recursively all the .spec and framework files
import 'zone.js/testing';

import { provideHttpClientTesting } from '@angular/common/http/testing';
import { NgModule, provideZoneChangeDetection } from '@angular/core';
import { getTestBed } from '@angular/core/testing';
import { BrowserDynamicTestingModule, platformBrowserDynamicTesting } from '@angular/platform-browser-dynamic/testing';

@NgModule({
  providers: [
    // TestBed is zoneless by default. Run the tests with zone-based change detection, like the app (see main.ts).
    provideZoneChangeDetection(),
    // HttpClient is provided in root, so a spec that doesn't set up HTTP itself would make real requests (e.g.
    // FeatureFlagStore fetching anonymous/featureFlags). Send them to the testing backend instead.
    // Pitfall: an unexpected request doesn't fail the spec, but just stays pending. Specs that care about which
    // requests are made must check with HttpTestingController.verify().
    provideHttpClientTesting()
  ]
})
class Angular21TestDefaultsModule {}

// First, initialize the Angular testing environment.
getTestBed().initTestEnvironment(
  [BrowserDynamicTestingModule, Angular21TestDefaultsModule],
  platformBrowserDynamicTesting()
);
