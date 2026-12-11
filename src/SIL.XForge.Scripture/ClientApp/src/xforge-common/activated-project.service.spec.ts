import { Component } from '@angular/core';
import { fakeAsync, flush, TestBed, tick } from '@angular/core/testing';
import { provideRouter, Route, Router } from '@angular/router';
import { createTestProjectProfile } from 'realtime-server/lib/esm/scriptureforge/models/sf-project-test-data';
import { Subscription } from 'rxjs';
import { anything, instance, mock, when } from 'ts-mockito';
import { SFProjectProfileDoc } from '../app/core/models/sf-project-profile-doc';
import { SF_TYPE_REGISTRY } from '../app/core/models/sf-type-registry';
import { SFProjectService } from '../app/core/sf-project.service';
import { CacheService } from '../app/shared/cache-service/cache.service';
import {
  ActivatedProjectService,
  ActiveProjectIdService,
  TestActiveProjectIdService
} from './activated-project.service';
import { MemoryRealtimeDocAdapter } from './memory-realtime-remote-store';
import { noopDestroyRef } from './realtime.service';
import { provideTestRealtime } from './test-realtime-providers';
import { TestRealtimeService } from './test-realtime.service';
import { configureTestingModule } from './test-utils';

@Component({
  template: '<div></div>'
})
class MockComponent {}

const ROUTES: Route[] = [{ path: 'projects/:projectId', component: MockComponent }];
let env: TestEnvironment;

describe('ActiveProjectIdService', () => {
  configureTestingModule(() => ({
    providers: [provideRouter(ROUTES)]
  }));

  beforeEach(() => (env = new TestEnvironment()));
  afterEach(() => env.dispose());

  it('should emit the project ID from the route parameters', fakeAsync(() => {
    const projectId = 'project01';
    env.router.navigate(['projects', projectId]);
    tick();
    expect(env.currentProjectId).toBe(projectId);
  }));

  it('should not emit new project ID when query parameter sharing is set', fakeAsync(() => {
    const projectId = 'project01';
    env.router.navigate(['projects', projectId]);
    tick();
    expect(env.currentProjectId).toBe(projectId);
    env.router.navigate(['projects', 'project02'], { queryParams: { sharing: 'true' } });
    tick();
    expect(env.currentProjectId).toBe('project01');
  }));
});

describe('ActivatedProjectService', () => {
  it('changes$ emits when the project doc data changes without an op', fakeAsync(() => {
    const env = new ActivatedProjectTestEnvironment('Old name');
    const emittedNames: (string | undefined)[] = [];
    const subscription: Subscription = env.service.changes$.subscribe(doc => emittedNames.push(doc?.data?.name));
    flush();
    expect(emittedNames[emittedNames.length - 1])
      .withContext('setup')
      .toEqual('Old name');

    // SUT
    env.recreateProjectData('New name');
    flush();

    expect(env.projectDoc.data?.name).toEqual('New name');
    expect(emittedNames[emittedNames.length - 1]).toEqual('New name');
    subscription.unsubscribe();
  }));
});

/** Sets up an ActivatedProjectService whose active project is a project profile doc in a test realtime service. */
class ActivatedProjectTestEnvironment {
  readonly projectId = 'project01';
  readonly realtimeService: TestRealtimeService;
  readonly projectDoc: SFProjectProfileDoc;
  readonly service: ActivatedProjectService;

  constructor(projectName: string) {
    TestBed.configureTestingModule({ providers: [provideTestRealtime(SF_TYPE_REGISTRY)] });
    this.realtimeService = TestBed.inject(TestRealtimeService);
    this.realtimeService.addSnapshot<any>(SFProjectProfileDoc.COLLECTION, {
      id: this.projectId,
      v: 1,
      data: createTestProjectProfile({ name: projectName })
    });
    this.projectDoc = this.realtimeService.get(SFProjectProfileDoc.COLLECTION, this.projectId);
    const mockedProjectService: SFProjectService = mock(SFProjectService);
    when(mockedProjectService.getProfile(anything())).thenCall(id =>
      this.realtimeService.subscribe(SFProjectProfileDoc.COLLECTION, id)
    );
    const mockedCacheService: CacheService = mock(CacheService);
    when(mockedCacheService.cache(anything())).thenResolve();
    this.service = new ActivatedProjectService(
      instance(mockedProjectService),
      instance(mockedCacheService),
      new TestActiveProjectIdService(this.projectId),
      noopDestroyRef
    );
  }

  /** Recreates the project doc's data with a new name, as reported by its adapter's create$. */
  recreateProjectData(projectName: string): void {
    (this.projectDoc.adapter as MemoryRealtimeDocAdapter).recreate(createTestProjectProfile({ name: projectName }));
  }
}

class TestEnvironment {
  readonly router: Router;
  readonly service: ActiveProjectIdService;
  currentProjectId?: string;

  private subscription: Subscription;

  constructor() {
    this.router = TestBed.inject(Router);
    this.service = TestBed.inject(ActiveProjectIdService);

    this.subscription = this.service.projectId$.subscribe(projectId => (this.currentProjectId = projectId));
  }

  dispose(): void {
    this.subscription.unsubscribe();
  }
}
