import { HttpErrorResponse, HttpStatusCode } from '@angular/common/http';
import { ComponentFixture, fakeAsync, TestBed, tick } from '@angular/core/testing';
import { MAT_DIALOG_DATA, MatDialogRef } from '@angular/material/dialog';
import { SFProject } from 'realtime-server/lib/esm/scriptureforge/models/sf-project';
import { SFProjectRole } from 'realtime-server/lib/esm/scriptureforge/models/sf-project-role';
import { createTestProject } from 'realtime-server/lib/esm/scriptureforge/models/sf-project-test-data';
import { BehaviorSubject } from 'rxjs';
import { anything, mock, verify, when } from 'ts-mockito';
import { AuthService } from 'xforge-common/auth.service';
import { OnlineStatusService } from 'xforge-common/online-status.service';
import { provideTestOnlineStatus } from 'xforge-common/test-online-status-providers';
import { TestOnlineStatusService } from 'xforge-common/test-online-status.service';
import { configureTestingModule, getTestTranslocoModule } from 'xforge-common/test-utils';
import { SFUserProjectsService } from 'xforge-common/user-projects.service';
import { ParatextProject } from '../../../../core/models/paratext-project';
import { SelectableProject } from '../../../../core/models/selectable-project';
import { SFProjectDoc } from '../../../../core/models/sf-project-doc';
import { SFProjectProfileDoc } from '../../../../core/models/sf-project-profile-doc';
import { ParatextService } from '../../../../core/paratext.service';
import { PermissionsService } from '../../../../core/permissions.service';
import { SFProjectService } from '../../../../core/sf-project.service';
import { EditorTabAddResourceDialogComponent } from './editor-tab-add-resource-dialog.component';

const mockAuthService = mock(AuthService);
const mockSFProjectService = mock(SFProjectService);
const mockParatextService = mock(ParatextService);
const mockMatDialogRef = mock(MatDialogRef);
const mockPermissionsService = mock(PermissionsService);
const mockUserProjectsService = mock(SFUserProjectsService);

describe('EditorTabAddResourceDialogComponent', () => {
  configureTestingModule(() => ({
    imports: [getTestTranslocoModule()],
    providers: [
      provideTestOnlineStatus(),
      { provide: AuthService, useMock: mockAuthService },
      { provide: SFProjectService, useMock: mockSFProjectService },
      { provide: ParatextService, useMock: mockParatextService },
      { provide: PermissionsService, useMock: mockPermissionsService },
      { provide: MatDialogRef, useMock: mockMatDialogRef },
      { provide: SFUserProjectsService, useMock: mockUserProjectsService },
      { provide: OnlineStatusService, useClass: TestOnlineStatusService },
      { provide: MAT_DIALOG_DATA, useValue: {} }
    ]
  }));

  beforeEach(() => {
    when(mockUserProjectsService.projectDocs$).thenReturn(new BehaviorSubject<SFProjectProfileDoc[]>([]));
  });

  afterEach(() => {
    expect(true).toBe(true); // Suppress 'no expectations' warning
  });

  it('should call getProjectsAndResources when ngOnInit is called', fakeAsync(() => {
    const env = new TestEnvironment();
    spyOn<any>(env.component, 'getProjectsAndResources');
    env.component.ngOnInit();
    tick();
    verify(mockParatextService.getProjects()).once();
    verify(mockParatextService.getResources()).once();
    expect(env.component['getProjectsAndResources']).toHaveBeenCalled();
  }));

  describe('getProjectsAndResources', () => {
    it('should set projects and resources and clear error flags', fakeAsync(() => {
      const env = new TestEnvironment();
      tick();
      env.component.projectLoadingFailed = true;
      tick();
      env.component.resourceLoadingFailed = true;
      tick();
      env.component['getProjectsAndResources']();
      tick();
      verify(mockParatextService.getProjects()).twice();
      verify(mockParatextService.getResources()).twice();
      expect(env.component.projects).toEqual(env.projects);
      expect(env.component.resources).toEqual(env.resources);
      expect(env.component.projectLoadingFailed).toBe(false);
      expect(env.component.resourceLoadingFailed).toBe(false);
    }));

    it('should filter projects that already have a corresponding SF project OR are connectable', fakeAsync(() => {
      const env = new TestEnvironment();
      const expectedResult = [
        env.createTestParatextProject(1, { projectId: 'p1', isConnectable: true }),
        env.createTestParatextProject(2, { projectId: 'p2', isConnectable: false }),
        env.createTestParatextProject(3, { projectId: undefined, isConnectable: true })
      ];
      const projects = [
        ...expectedResult,
        env.createTestParatextProject(4, { projectId: undefined, isConnectable: false }),
        env.createTestParatextProject(5, { projectId: undefined, isConnectable: false })
      ];
      when(mockParatextService.getProjects()).thenResolve(projects);
      env.component['getProjectsAndResources']();
      tick();
      expect(env.component.projects).toEqual(expectedResult);
    }));

    it('should set error flags when getProjects or getResources throw an error', fakeAsync(() => {
      const env = new TestEnvironment();
      when(mockParatextService.getProjects()).thenReject(new Error());
      when(mockParatextService.getResources()).thenReject(new Error());
      env.component['getProjectsAndResources']();
      tick();
      expect(env.component.projectLoadingFailed).toBe(true);
      expect(env.component.resourceLoadingFailed).toBe(true);
    }));

    it('should set error flags and request Paratext credential update once when getProjects or getResources throw an unauthorized exception', fakeAsync(() => {
      const env = new TestEnvironment();
      when(mockParatextService.getProjects()).thenReject(
        new HttpErrorResponse({ status: HttpStatusCode.Unauthorized })
      );
      when(mockParatextService.getResources()).thenReject(
        new HttpErrorResponse({ status: HttpStatusCode.Unauthorized })
      );

      // SUT
      env.component['getProjectsAndResources']();
      tick();
      expect(env.component.projectLoadingFailed).toBe(true);
      expect(env.component.resourceLoadingFailed).toBe(true);
      verify(mockAuthService.requestParatextCredentialUpdate()).once();

      // SUT 2
      env.component['getProjectsAndResources']();
      tick();
      expect(env.component.projectLoadingFailed).toBe(true);
      expect(env.component.resourceLoadingFailed).toBe(true);
      verify(mockAuthService.requestParatextCredentialUpdate()).once();
    }));
  });

  describe('confirmSelection', () => {
    it('should call get or create the project when confirmSelection is called', fakeAsync(() => {
      const env = new TestEnvironment();
      env.component.confirmSelection();
      tick();
      verify(mockSFProjectService.onlineCreateResourceProject(env.paratextId)).once();
    }));

    it('should call syncProject and not close dialog if fetched project has no texts when confirmSelection is called', fakeAsync(() => {
      const env = new TestEnvironment();
      when(mockPermissionsService.canSync(anything())).thenReturn(true);
      env.setupProject({ texts: [] });
      env.component.confirmSelection();
      tick();
      verify(mockSFProjectService.onlineSync(env.projectId)).once();
      verify(mockMatDialogRef.close(anything())).never();
    }));

    it('should call syncProject and close dialog if fetched project has texts when confirmSelection is called', fakeAsync(() => {
      const env = new TestEnvironment();
      when(mockPermissionsService.canSync(anything())).thenReturn(true);
      env.setupProject({ texts: [{} as any] });
      env.component.confirmSelection();
      tick();
      verify(mockSFProjectService.onlineSync(env.projectId)).once();
      verify(mockMatDialogRef.close(anything())).once();
    }));

    it('should not call syncProject and close dialog if user does not have sync permission', fakeAsync(() => {
      const env = new TestEnvironment();
      when(mockPermissionsService.canSync(anything())).thenReturn(false);
      env.setupProject({ texts: [{} as any] });
      env.component.confirmSelection();
      tick();
      verify(mockSFProjectService.onlineSync(env.projectId)).never();
      verify(mockMatDialogRef.close(anything())).once();
    }));

    it('should set projectFetchFailed to true when fetchProject returns undefined', fakeAsync(() => {
      const env = new TestEnvironment();
      when(mockSFProjectService.onlineCreateResourceProject(env.paratextId)).thenResolve({} as any);
      env.component.confirmSelection();
      tick();
      verify(mockSFProjectService.onlineCreateResourceProject(env.paratextId)).once();
      expect(env.component.projectFetchFailed).toBe(true);
    }));

    it('should set syncFailed to true and call cancelSync when syncProject throws an error', fakeAsync(() => {
      const env = new TestEnvironment();
      when(mockPermissionsService.canSync(anything())).thenReturn(true);
      env.setupProject({ texts: [] });
      when(mockSFProjectService.onlineSync(anything())).thenReject(new Error());
      spyOn<any>(env.component, 'cancelSync');
      env.component.confirmSelection();
      tick();
      expect(env.component.syncFailed).toBe(true);
      expect(env.component['cancelSync']).toHaveBeenCalled();
    }));

    it('should call onlineAddCurrentUser if the user is not in the project', fakeAsync(() => {
      const env = new TestEnvironment();
      const projects = [
        env.createTestParatextProject(1, { paratextId: env.paratextId, projectId: env.projectId, isConnected: false })
      ];
      env.component.projects = projects;
      when(mockPermissionsService.canSync(anything())).thenReturn(false);
      env.setupProject({ texts: [{} as any] });
      env.component.confirmSelection();
      tick();
      verify(mockSFProjectService.onlineAddCurrentUser(env.projectId)).once();
      verify(mockMatDialogRef.close(anything())).once();
    }));

    it('should not call onlineAddCurrentUser if the user is connected to the project', fakeAsync(() => {
      const env = new TestEnvironment();
      const projects = [
        env.createTestParatextProject(1, { paratextId: env.paratextId, projectId: env.projectId, isConnected: true })
      ];
      env.component.projects = projects;
      when(mockPermissionsService.canSync(anything())).thenReturn(false);
      env.setupProject({ texts: [{} as any] });
      env.component.confirmSelection();
      tick();
      verify(mockSFProjectService.onlineAddCurrentUser(env.projectId)).never();
      verify(mockMatDialogRef.close(anything())).once();
    }));

    it('should not call onlineAddCurrentUser if the project has not been connected to by anyone', fakeAsync(() => {
      const env = new TestEnvironment();
      const projects = [env.createTestParatextProject(1, { paratextId: env.paratextId, projectId: undefined })];
      env.component.projects = projects;
      when(mockPermissionsService.canSync(anything())).thenReturn(false);
      env.setupProject({ texts: [{} as any] });
      env.component.confirmSelection();
      tick();
      verify(mockSFProjectService.onlineAddCurrentUser(env.projectId)).never();
      verify(mockSFProjectService.onlineCreateResourceProject(env.paratextId)).once();
      verify(mockMatDialogRef.close(anything())).once();
    }));
  });

  it('should reset errors when onProjectSelected is called', () => {
    const env = new TestEnvironment();
    env.component.projectLoadingFailed = true;
    env.component.resourceLoadingFailed = true;
    env.component.projectFetchFailed = true;
    env.component.syncFailed = true;
    env.component.onProjectSelected({} as SelectableProject);
    expect(env.component.projectLoadingFailed).toBe(false);
    expect(env.component.resourceLoadingFailed).toBe(false);
    expect(env.component.projectFetchFailed).toBe(false);
    expect(env.component.syncFailed).toBe(false);
  });

  it('should return without calling sync if offline and show that sync failed', fakeAsync(() => {
    const env = new TestEnvironment();
    env.onlineStatus = false;
    env.component.confirmSelection();
    verify(mockSFProjectService.onlineAddCurrentUser(env.projectId)).never();
    verify(mockSFProjectService.onlineCreateResourceProject(env.paratextId)).never();
    verify(mockPermissionsService.canSync(anything())).never();
    verify(mockSFProjectService.onlineSync(anything())).never();
    verify(mockMatDialogRef.close(anything())).never();
    expect(env.component.syncFailed).toBe(true);
  }));
});

class TestEnvironment {
  readonly testOnlineStatusService: TestOnlineStatusService = TestBed.inject(
    OnlineStatusService
  ) as TestOnlineStatusService;
  component: EditorTabAddResourceDialogComponent;
  fixture: ComponentFixture<EditorTabAddResourceDialogComponent>;

  projects: ParatextProject[] = [this.createTestParatextProject(1), this.createTestParatextProject(2)];
  resources: ParatextProject[] = [this.createTestParatextProject(3), this.createTestParatextProject(4)];
  testProjectDoc!: SFProjectDoc;

  projectId = 'projectId';
  paratextId = 'testParatextId';

  constructor() {
    this.setupProject();

    when(mockParatextService.getProjects()).thenResolve(this.projects);
    when(mockParatextService.getResources()).thenResolve(this.resources);
    when(mockSFProjectService.onlineCreateResourceProject(this.paratextId)).thenCall(() =>
      Promise.resolve(this.testProjectDoc.id)
    );
    when(mockSFProjectService.get(this.projectId)).thenCall(() => Promise.resolve(this.testProjectDoc));
    when(mockSFProjectService.onlineSync(this.projectId)).thenResolve();

    this.fixture = TestBed.createComponent(EditorTabAddResourceDialogComponent);
    this.component = this.fixture.componentInstance;

    this.component.form.setValue({ sourceParatextId: this.paratextId });
  }

  set onlineStatus(isOnline: boolean) {
    this.testOnlineStatusService.setIsOnline(isOnline);
    tick();
    this.fixture.detectChanges();
  }

  setupProject(overrides?: Partial<SFProject>): void {
    this.testProjectDoc = {
      id: this.projectId,
      data: createTestProject(overrides)
    } as SFProjectDoc;
  }

  createTestParatextProject(index: number, overrides?: Partial<ParatextProject>): ParatextProject {
    return {
      paratextId: `ptId${index}`,
      name: `Paratext Project ${index}`,
      shortName: `PTProject${index}`,
      languageTag: 'en',
      projectId: `projectId${index}`,
      isConnectable: true,
      isConnected: false,
      hasUserRoleChanged: false,
      hasUpdate: false,
      role: SFProjectRole.ParatextObserver,
      ...overrides
    };
  }
}
