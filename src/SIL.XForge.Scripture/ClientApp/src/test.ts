// This file is required by karma.conf.js and loads recursively all the .spec and framework files
import 'zone.js/testing';

import { provideHttpClientTesting } from '@angular/common/http/testing';
import { NgModule, provideZoneChangeDetection } from '@angular/core';
import { getTestBed } from '@angular/core/testing';
import { BrowserDynamicTestingModule, platformBrowserDynamicTesting } from '@angular/platform-browser-dynamic/testing';

@NgModule({
  providers: [
    // Since Angular 21, TestBed uses zoneless change detection unless told otherwise. The app is still zone-based (see
    // main.ts), so run the tests the same way.
    provideZoneChangeDetection(),
    // Since Angular 21, HttpClient is provided in root, so a spec that doesn't set up HTTP itself would make real
    // requests (e.g. FeatureFlagStore fetching anonymous/featureFlags). Send them to the testing backend instead.
    // Specs that provide their own HTTP setup override this.
    // Trade-off: a spec that makes an unexpected request no longer fails with a NullInjectorError. The request just
    // stays pending unless the spec checks with HttpTestingController.verify(), so specs that care about which requests
    // are made must inject HttpTestingController and verify.
    provideHttpClientTesting()
  ]
})
class Angular21TestDefaultsModule {}

// First, initialize the Angular testing environment.
getTestBed().initTestEnvironment(
  [BrowserDynamicTestingModule, Angular21TestDefaultsModule],
  platformBrowserDynamicTesting()
);
