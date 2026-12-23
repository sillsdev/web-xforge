import { fakeAsync, TestBed, tick } from '@angular/core/testing';
import { User } from 'realtime-server/lib/esm/common/models/user';
import { createTestUser } from 'realtime-server/lib/esm/common/models/user-test-data';
import { createTestProjectProfile } from 'realtime-server/lib/esm/scriptureforge/models/sf-project-test-data';
import { of, Subject } from 'rxjs';
import { anything, mock, when } from 'ts-mockito';
import { SFProjectProfileDoc } from '../app/core/models/sf-project-profile-doc';
import { SFProjectService } from '../app/core/sf-project.service';
import { AuthService } from './auth.service';
import { UserDoc } from './models/user-doc';
import { configureTestingModule } from './test-utils';
import { SFUserProjectsService } from './user-projects.service';
import { UserService } from './user.service';

const mockedAuthService = mock(AuthService);
const mockedProjectService = mock(SFProjectService);
const mockedUserService = mock(UserService);

describe('SFUserProjectsService', () => {
  configureTestingModule(() => ({
    providers: [
      { provide: AuthService, useMock: mockedAuthService },
      { provide: SFProjectService, useMock: mockedProjectService },
      { provide: UserService, useMock: mockedUserService }
    ]
  }));

  it('lists the projects the user is on', fakeAsync(() => {
    const env = new TestEnvironment(['project01', 'project02']);
    expect(env.listedProjectIds).toBeUndefined();
    env.finishFetching('project01');
    env.finishFetching('project02');
    expect(env.listedProjectIds).toEqual(['project01', 'project02']);
  }));

  it('stops listing a project when the user is removed from it', fakeAsync(() => {
    const env = new TestEnvironment(['project01', 'project02']);
    env.finishFetching('project01');
    env.finishFetching('project02');

    env.setUserProjects(['project02']);
    expect(env.listedProjectIds).toEqual(['project02']);
    expect(env.disposedProjectIds).toEqual(['project01']);
  }));

  it('does not list a project the user is removed from while the projects are being fetched', fakeAsync(() => {
    const env = new TestEnvironment(['project01', 'project02']);

    env.setUserProjects(['project02']);
    env.finishFetching('project01');
    env.finishFetching('project02');
    expect(env.listedProjectIds).toEqual(['project02']);
    expect(env.disposedProjectIds).toEqual(['project01']);
  }));

  it('lists no projects when the user is removed from their only project while it is being fetched', fakeAsync(() => {
    const env = new TestEnvironment(['project01']);

    env.setUserProjects([]);
    env.finishFetching('project01');
    expect(env.listedProjectIds).toEqual([]);
  }));

  it('lists a project the user is added to while other projects are being fetched', fakeAsync(() => {
    const env = new TestEnvironment(['project01']);

    env.setUserProjects(['project01', 'project02']);
    env.finishFetching('project02');
    env.finishFetching('project01');
    expect(env.listedProjectIds).toEqual(['project01', 'project02']);
    expect(env.disposedProjectIds).toEqual([]);
  }));
});

class TestEnvironment {
  readonly service: SFUserProjectsService;
  readonly disposedProjectIds: string[] = [];

  private readonly userRemoteChanges$ = new Subject<void>();
  private readonly userDoc: { data: User; remoteChanges$: Subject<void> };
  private readonly projectFetches = new Map<string, Subject<void>>();

  constructor(projectIds: string[]) {
    this.userDoc = { data: this.createUser(projectIds), remoteChanges$: this.userRemoteChanges$ };
    when(mockedAuthService.loggedInState$).thenReturn(
      of({ loggedIn: true, newlyLoggedIn: false, anonymousUser: false })
    );
    when(mockedUserService.getCurrentUser()).thenResolve(this.userDoc as unknown as UserDoc);
    when(mockedProjectService.getProfile(anything())).thenCall((id: string) => this.fetchProject(id));

    this.service = TestBed.inject(SFUserProjectsService);
    tick();
  }

  get listedProjectIds(): string[] | undefined {
    return this.service.projectDocs?.map(doc => doc.id).sort();
  }

  /** Simulates the server changing which projects the user is on. */
  setUserProjects(projectIds: string[]): void {
    this.userDoc.data = this.createUser(projectIds);
    this.userRemoteChanges$.next();
    tick();
  }

  finishFetching(projectId: string): void {
    this.projectFetches.get(projectId)!.next();
    tick();
  }

  private createUser(projectIds: string[]): User {
    return createTestUser({ sites: { sf: { projects: projectIds } } });
  }

  private fetchProject(id: string): Promise<SFProjectProfileDoc> {
    if (!this.projectFetches.has(id)) this.projectFetches.set(id, new Subject<void>());
    const projectDoc = {
      id: id,
      data: createTestProjectProfile({ shortName: id }),
      dispose: () => {
        this.disposedProjectIds.push(id);
        return Promise.resolve();
      }
    } as unknown as SFProjectProfileDoc;
    return new Promise(resolve => this.projectFetches.get(id)!.subscribe(() => resolve(projectDoc)));
  }
}
