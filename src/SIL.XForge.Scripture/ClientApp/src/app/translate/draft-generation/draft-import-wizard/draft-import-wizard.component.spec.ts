import { DebugElement } from '@angular/core';
import { ComponentFixture, fakeAsync, TestBed, tick } from '@angular/core/testing';
import { MAT_DIALOG_DATA, MatDialogRef } from '@angular/material/dialog';
import { MatStepper } from '@angular/material/stepper';
import { By } from '@angular/platform-browser';
import { SFProjectProfile } from 'realtime-server/lib/esm/scriptureforge/models/sf-project';
import { createTestProjectProfile } from 'realtime-server/lib/esm/scriptureforge/models/sf-project-test-data';
import { SFProjectUserConfig } from 'realtime-server/lib/esm/scriptureforge/models/sf-project-user-config';
import { NEVER, of, Subject } from 'rxjs';
import { anything, mock, reset, verify, when } from 'ts-mockito';
import { ActivatedProjectService } from 'xforge-common/activated-project.service';
import { AuthService } from 'xforge-common/auth.service';
import { OnlineStatusService } from 'xforge-common/online-status.service';
import { provideTestOnlineStatus } from 'xforge-common/test-online-status-providers';
import { TestOnlineStatusService } from 'xforge-common/test-online-status.service';
import { provideTestRealtime } from 'xforge-common/test-realtime-providers';
import { TestRealtimeService } from 'xforge-common/test-realtime.service';
import { configureTestingModule, getTestTranslocoModule } from 'xforge-common/test-utils';
import { ParatextProject } from '../../../core/models/paratext-project';
import { SFProjectProfileDoc } from '../../../core/models/sf-project-profile-doc';
import { SFProjectUserConfigDoc } from '../../../core/models/sf-project-user-config-doc';
import { SF_TYPE_REGISTRY } from '../../../core/models/sf-type-registry';
import { ParatextService } from '../../../core/paratext.service';
import { ProjectNotificationService } from '../../../core/project-notification.service';
import { SFProjectService } from '../../../core/sf-project.service';
import { TextDocService } from '../../../core/text-doc.service';
import { BuildDto, ServalBuildDiagnostic, ServalDiagnosticCode } from '../../../machine-api/build-dto';
import { ProjectSelectComponent } from '../../../project-select/project-select.component';
import {
  BookProgress,
  ChapterProgress,
  ProgressService,
  ProjectProgress
} from '../../../shared/progress-service/progress.service';
import { DraftNotificationService } from '../draft-notification.service';
import {
  DraftApplyJobStatus,
  DraftApplyState,
  DraftApplyStatus,
  DraftImportWizardComponent
} from './draft-import-wizard.component';

const mockMatDialogRef = mock(MatDialogRef<DraftImportWizardComponent, boolean>);
const mockParatextService = mock(ParatextService);
const mockProgressService = mock(ProgressService);
const mockDraftNotificationService = mock(DraftNotificationService);
const mockProjectNotificationService = mock(ProjectNotificationService);
const mockProjectService = mock(SFProjectService);
const mockTextDocService = mock(TextDocService);
const mockActivatedProjectService = mock(ActivatedProjectService);
const mockAuthService = mock(AuthService);

describe('DraftImportWizardComponent', () => {
  const buildDto: BuildDto = {
    additionalInfo: {
      dateFinished: '2026-01-14T15:16:17.18+00:00',
      translationScriptureRanges: [{ projectId: 'P01', scriptureRange: 'GEN;EXO;LEV;NUM;DEU' }]
    }
  } as BuildDto;

  configureTestingModule(() => ({
    imports: [getTestTranslocoModule()],
    providers: [
      provideTestOnlineStatus(),
      provideTestRealtime(SF_TYPE_REGISTRY),
      { provide: MatDialogRef, useMock: mockMatDialogRef },
      { provide: MAT_DIALOG_DATA, useValue: buildDto },
      { provide: ParatextService, useMock: mockParatextService },
      { provide: ProgressService, useMock: mockProgressService },
      { provide: DraftNotificationService, useMock: mockDraftNotificationService },
      { provide: ProjectNotificationService, useMock: mockProjectNotificationService },
      { provide: SFProjectService, useMock: mockProjectService },
      { provide: TextDocService, useMock: mockTextDocService },
      { provide: OnlineStatusService, useClass: TestOnlineStatusService },
      { provide: ActivatedProjectService, useMock: mockActivatedProjectService },
      { provide: AuthService, useMock: mockAuthService }
    ]
  }));

  it('applies drafts to projects that are not connected', fakeAsync(() => {
    // Setup test environment
    const env = new TestEnvironment();
    env.wait();

    // Step 1
    env.selectProject('paratext02');
    env.clickNextButton(1);

    // Step 2
    env.clickNextButton(2);

    // Step 3

    // Connect to the target project
    env.syncTargetProject();
    env.clickNextButton(3);

    // Step 4
    env.clickNextButton(4);

    // Step 5
    env.clickOverwriteCheckbox();
    env.clickNextButton(5);

    // Step 6
    env.importDraft();
    env.clickNextButton(6);

    // Step 7
    env.clickNextButton(7, 'sync');

    // Sync the source project
    env.syncSourceProject();

    // Close the dialog and verify it closed
    env.clickNextButton(7, 'done');
    verify(mockMatDialogRef.close(true)).once();
  }));

  it('returns to project selection when going back after connecting a project', fakeAsync(() => {
    const env = new TestEnvironment();
    env.wait();

    env.selectProject('paratext02');
    env.clickNextButton(1);
    expect(env.component.needsConnection).toBe(true);

    // Connect to the project
    env.clickNextButton(2);
    env.component.updateConnectStatus(false);
    env.wait();
    env.isStepVisible(3);

    // Going on from the connected step removes the connection steps, so going back returns to project selection
    env.clickNextButton(3);
    expect(env.component.needsConnection).toBe(false);
    expect(env.component.stepper!.selectedIndex).toBe(1);
    env.component.stepper!.previous();
    env.wait();
    expect(env.component.stepper!.selectedIndex).toBe(0);
  }));

  it('returns to project selection when going back from the connected step', fakeAsync(() => {
    const env = new TestEnvironment();
    env.wait();

    env.selectProject('paratext02');
    env.clickNextButton(1);
    env.clickNextButton(2);
    env.component.updateConnectStatus(false);
    env.wait();
    env.isStepVisible(3);

    const backButton: HTMLButtonElement = env.fixture.debugElement.query(
      By.css('button[data-test-id="step-3-back"]')
    ).nativeElement;
    backButton.click();
    env.wait();
    expect(env.component.stepper!.selectedIndex).toBe(0);
    expect(env.component.needsConnection).toBe(false);
  }));

  it('does not ask to connect again when re-selecting a project after connecting it', fakeAsync(() => {
    const env = new TestEnvironment();
    env.wait();

    env.selectProject('paratext02');
    env.clickNextButton(1);
    env.clickNextButton(2);
    env.component.updateConnectStatus(false);
    env.wait();
    verify(mockProjectService.onlineCreate(anything())).once();

    // Go back, select another project, then re-select the project that was just connected
    env.clickNextButton(3, 'back');
    env.selectProject('paratext03');
    env.selectProject('paratext02');

    expect(env.component.needsConnection).toBe(false);
    expect(env.component.targetProjectId).toBe('project02');
    env.clickNextButton(1);
    expect(env.component.stepper!.selectedIndex).toBe(1);
    verify(mockProjectService.onlineCreate(anything())).once();
  }));

  it('applies drafts to projects that are already connected which do not have the books', fakeAsync(() => {
    // Setup test environment
    const env = new TestEnvironment();
    env.wait();

    // Step 1
    env.selectProject('paratext03');
    env.clickNextButton(1);

    // Step 4
    env.clickNextButton(4);

    // Step 6
    env.importDraft();
    env.clickNextButton(6);

    // Step 7
    env.clickNextButton(7, 'skip');

    // Close the dialog and verify it closed
    env.clickNextButton(7, 'done');
    verify(mockMatDialogRef.close(true)).once();
  }));

  it('applies drafts to projects that are already connected which have the books', fakeAsync(() => {
    // Setup test environment
    const env = new TestEnvironment();
    env.wait();

    // Step 1
    env.selectProject('paratext04');
    env.clickNextButton(1);

    // Step 4
    env.clickNextButton(4);

    // Step 5
    env.clickOverwriteCheckbox();
    expect(env.component.booksWithExistingText.length).toEqual(4);
    // 3 books have one chapter with text, book 4 has 2 chapters with text
    expect(env.component.booksWithExistingText.flatMap(b => b.chapterNumbersWithText)).toEqual([1, 1, 1, 1, 2]);
    env.clickNextButton(5);

    // Step 6
    env.importDraft();
    env.clickNextButton(6);

    // Step 7
    env.clickNextButton(7, 'skip');

    // Close the dialog and verify it closed
    env.clickNextButton(7, 'done');
    verify(mockMatDialogRef.close(true)).once();
  }));

  it('applies a single book draft to projects that are already connected which do not have the books', fakeAsync(() => {
    // Configure draft to be just one book
    configureDraft('GEN', false);

    // Setup test environment
    const env = new TestEnvironment();
    env.wait();

    // Step 1
    env.selectProject('paratext03');
    env.clickNextButton(1);

    // Step 6
    env.importDraft();
    env.clickNextButton(6);

    // Step 7
    env.clickNextButton(7, 'skip');

    // Close the dialog and verify it closed
    env.clickNextButton(7, 'done');
    verify(mockMatDialogRef.close(true)).once();
  }));

  it('applies a single book draft to projects that are already connected which have the books', fakeAsync(() => {
    // Configure draft to be just one book
    configureDraft('GEN', false);

    // Setup test environment
    const env = new TestEnvironment();
    env.wait();

    // Step 1
    env.selectProject('paratext04');
    env.clickNextButton(1);

    // Step 5
    env.clickOverwriteCheckbox();
    env.clickNextButton(5);

    // Step 6
    env.importDraft();
    env.clickNextButton(6);

    // Step 7
    env.clickNextButton(7, 'skip');

    // Close the dialog and verify it closed
    env.clickNextButton(7, 'done');
    verify(mockMatDialogRef.close(true)).once();
  }));

  it('applies only the drafted chapters for a partial-book draft', fakeAsync(() => {
    // The build drafted only Genesis 30-32, not the whole book.
    configureDraft('GEN30-32', false);

    const env = new TestEnvironment();
    env.wait();

    // project04 has text only in Genesis 1, which is not part of the drafted range, so nothing will be overwritten.
    env.selectProject('paratext04');
    env.clickNextButton(1);

    // No overwrite confirmation, because none of the drafted chapters (30-32) have existing text in the target.
    expect(env.component.showOverwriteConfirmation).toBe(false);

    // Only the drafted chapters are applied, not the entire book (which would fail to retrieve undrafted chapters).
    verify(
      mockProjectService.onlineApplyPreTranslationToProject('project01', 'GEN30-32', anything(), anything())
    ).once();

    env.importDraft();
    env.clickNextButton(6);
    env.clickNextButton(7, 'skip');
    env.clickNextButton(7, 'done');
    verify(mockMatDialogRef.close(true)).once();
  }));

  it('scopes the overwrite confirmation to the drafted chapters', fakeAsync(() => {
    // The build drafted Genesis 1-3; project04 has existing text in Genesis 1 only.
    configureDraft('GEN1-3', false);

    const env = new TestEnvironment();
    env.wait();

    env.selectProject('paratext04');
    env.clickNextButton(1);

    // The overwrite warning covers only the drafted chapter that has existing text (Genesis 1), not every chapter
    // with text in the book.
    expect(env.component.showOverwriteConfirmation).toBe(true);
    expect(env.component.booksWithExistingText.length).toEqual(1);
    expect(env.component.booksWithExistingText.flatMap(b => b.chapterNumbersWithText)).toEqual([1]);

    env.clickOverwriteCheckbox();
    env.clickNextButton(5);

    verify(mockProjectService.onlineApplyPreTranslationToProject('project01', 'GEN1-3', anything(), anything())).once();

    env.importDraft();
    env.clickNextButton(6);
    env.clickNextButton(7, 'skip');
    env.clickNextButton(7, 'done');
    verify(mockMatDialogRef.close(true)).once();
  }));

  describe('when the connection is restored', () => {
    const finalState = (status: DraftApplyStatus, message?: string): DraftApplyState => ({
      bookNum: 0,
      chapterNum: 0,
      totalChapters: 0,
      status,
      message
    });

    /** Starts importing, with the connection to be restored by calling `next` on the returned subject. */
    function startImport(jobStatus: DraftApplyJobStatus): { env: TestEnvironment; reconnected$: Subject<void> } {
      configureDraft('GEN30-32', false);
      const env = new TestEnvironment();
      const reconnected$ = new Subject<void>();
      when(mockDraftNotificationService.reconnected$(anything())).thenReturn(reconnected$);
      when(
        mockProjectService.onlineApplyPreTranslationToProject(anything(), anything(), anything(), anything())
      ).thenResolve('job01');
      when(mockProjectService.onlineGetApplyPreTranslationStatus('job01')).thenResolve(jobStatus);

      env.wait();
      env.selectProject('paratext04');
      env.clickNextButton(1);
      expect(env.component.isImporting).toBe(true);
      return { env, reconnected$ };
    }

    it('completes the import if the draft was applied while disconnected', fakeAsync(() => {
      const { env, reconnected$ } = startImport({
        finished: true,
        state: finalState(DraftApplyStatus.Successful),
        applied: [],
        failures: []
      });

      reconnected$.next();
      env.wait();

      verify(mockProjectService.onlineGetApplyPreTranslationStatus('job01')).once();
      expect(env.component.isImporting).toBe(false);
      expect(env.component.importComplete).toBe(true);
      expect(env.component.importError).toBeUndefined();
    }));

    it('reports the error if applying the draft failed while disconnected', fakeAsync(() => {
      const { env, reconnected$ } = startImport({
        finished: true,
        state: finalState(DraftApplyStatus.Failed, 'Something went wrong'),
        applied: [],
        failures: []
      });

      reconnected$.next();
      env.wait();

      expect(env.component.isImporting).toBe(false);
      expect(env.component.importComplete).toBe(false);
      expect(env.component.importError).toBe('Something went wrong');
    }));

    it('reports the chapters that failed if applying the draft partially failed while disconnected', fakeAsync(() => {
      const { env, reconnected$ } = startImport({
        finished: true,
        state: finalState(DraftApplyStatus.Successful),
        applied: ['GEN 31', 'GEN 32'],
        failures: ['GEN 30']
      });

      reconnected$.next();
      env.wait();

      expect(env.component.isImporting).toBe(false);
      expect(env.component.importComplete).toBe(false);
      expect(env.component.importError).toBeDefined();
      expect(env.component.importProgress[0].completedChapters).toEqual([31, 32]);
      expect(env.component.importProgress[0].failedChapters.map(c => c.chapterNum)).toEqual([30]);
    }));

    it('keeps waiting if the draft is still being applied', fakeAsync(() => {
      const { env, reconnected$ } = startImport({ finished: false, applied: [], failures: [] });

      reconnected$.next();
      env.wait();

      verify(mockProjectService.onlineGetApplyPreTranslationStatus('job01')).once();
      expect(env.component.isImporting).toBe(true);
      expect(env.component.importComplete).toBe(false);

      // The final notification is still handled when it arrives
      env.importDraft();
      expect(env.component.isImporting).toBe(false);
      expect(env.component.importComplete).toBe(true);
    }));

    it('does not check the job status if the final notification was received', fakeAsync(() => {
      const { env, reconnected$ } = startImport({
        finished: true,
        state: finalState(DraftApplyStatus.Failed),
        applied: [],
        failures: []
      });

      env.importDraft();
      reconnected$.next();
      env.wait();

      expect(env.component.importComplete).toBe(true);
      expect(env.component.importError).toBeUndefined();
    }));
  });

  it('can populate project select with previously selected project', fakeAsync(() => {
    const env = new TestEnvironment();
    env.wait();

    expect(env.component.projectSelectionForm.value.targetParatextId).toBe('paratext02');
    expect(env.component.selectedParatextProject!.paratextId).toBe('paratext02');
    env.clickNextButton(1);
    env.isStepVisible(2);
    env.component.close();
  }));

  it('sets selected project to undefined if selected project is cleared', fakeAsync(() => {
    const env = new TestEnvironment();
    env.wait();

    env.component.projectSelected('');
    env.wait();
    expect(env.component.selectedParatextProject).toBeUndefined();
    expect(env.component.projectSelectionForm.valid).toBe(false);
    env.component.close();
  }));

  it('Shows the low confidence warning for a draft of a single book', fakeAsync(() => {
    // Configure draft to be just one book with low confidence
    configureDraft('GEN', true);

    // Setup test environment
    const env = new TestEnvironment();
    env.wait();

    // Step 1
    env.selectProject('paratext04');
    expect(env.lowConfidenceWarning()).not.toBeNull();
    env.clickNextButton(1);

    // Step 5
    env.clickOverwriteCheckbox();
    env.clickNextButton(5);

    // Step 6
    env.importDraft();
    env.clickNextButton(6);

    // Step 7
    env.clickNextButton(7, 'skip');

    // Close the dialog and verify it closed
    env.clickNextButton(7, 'done');
    verify(mockMatDialogRef.close(true)).once();
  }));

  it('Shows the low confidence warning for a draft of a multiple books', fakeAsync(() => {
    // Configure draft to be just one book with low confidence
    configureDraft('GEN;EXO', true);

    // Setup test environment
    const env = new TestEnvironment();
    env.wait();

    // Step 1
    env.selectProject('paratext04');
    env.clickNextButton(1);

    // Step 4
    expect(env.lowConfidenceWarning()).not.toBeNull();
    env.clickNextButton(4);

    // Step 5
    env.clickOverwriteCheckbox();
    env.clickNextButton(5);

    // Step 6
    env.importDraft();
    env.clickNextButton(6);

    // Step 7
    env.clickNextButton(7, 'skip');

    // Close the dialog and verify it closed
    env.clickNextButton(7, 'done');
    verify(mockMatDialogRef.close(true)).once();
  }));

  it('requests progress once when the target project is selected and reuses it when the selected books change', fakeAsync(() => {
    configureDraft('GEN;EXO', true);
    const env = new TestEnvironment();
    env.wait();
    env.selectProject('paratext04');
    env.clickNextButton(1);
    const genesis = env.component.availableBooksForImport.find(b => b.bookId === 'GEN')!;
    env.component.onBookCheckboxChange(genesis, false);
    env.wait();
    expect(env.component.booksWithExistingText.map(b => b.bookNum)).toEqual([2]);
    env.component.onBookCheckboxChange(genesis, true);
    env.wait();

    verify(mockProgressService.getProgress('project04', anything())).once();
    expect(env.component.booksWithExistingText.map(b => b.bookNum)).toEqual([1, 2]);
  }));

  it('keeps the overwrite warning when the selected books change while progress is being fetched again', fakeAsync(() => {
    configureDraft('GEN;EXO', true);
    const env = new TestEnvironment();
    env.wait();
    env.selectProject('paratext04');
    env.clickNextButton(1);
    expect(env.component.booksWithExistingText.map(b => b.bookNum)).toEqual([1, 2]);

    // The target project's progress is fetched again, and has not arrived when the user deselects Exodus
    let resolveProgress!: (progress: ProjectProgress) => void;
    reset(mockProgressService);
    when(mockProgressService.getProgress('project04', anything())).thenReturn(
      new Promise(resolve => (resolveProgress = resolve))
    );
    env.component.updateConnectStatus(false);
    env.wait();
    const exodus = env.component.availableBooksForImport.find(b => b.bookId === 'EXO')!;
    env.component.onBookCheckboxChange(exodus, false);
    env.wait();

    // Without progress there is nothing to check the books against, so the wizard must not conclude that nothing will
    // be overwritten
    expect(env.component.showOverwriteConfirmation).toBe(true);
    expect(env.nextButton(4).disabled).toBe(true);

    resolveProgress(env.genesisWithTextProgress());
    env.wait();
    expect(env.component.booksWithExistingText.map(b => b.bookNum)).toEqual([1]);
    expect(env.nextButton(4).disabled).toBe(false);
  }));

  it('blocks moving on and shows a notice until a retried progress request succeeds', fakeAsync(() => {
    configureDraft('GEN;EXO', true);
    const env = new TestEnvironment();
    env.wait();
    reset(mockProgressService);
    when(mockProgressService.getProgress('project04', anything())).thenReject(new Error('offline'));
    env.selectProject('paratext04');
    expect(env.overwriteCheckNotice).not.toBeNull();
    expect(env.nextButton(1).disabled).toBe(true);

    when(mockProgressService.getProgress('project04', anything())).thenResolve(new ProjectProgress([]));
    env.clickOverwriteCheckRetry();
    expect(env.overwriteCheckNotice).toBeNull();
    env.clickNextButton(1);
    env.isStepVisible(4);
  }));

  it('ignores progress for a project that is no longer selected', fakeAsync(() => {
    configureDraft('GEN', false);
    const env = new TestEnvironment();
    env.wait();
    let resolveProject04Progress!: (progress: ProjectProgress) => void;
    reset(mockProgressService);
    when(mockProgressService.getProgress('project04', anything())).thenReturn(
      new Promise(resolve => (resolveProject04Progress = resolve))
    );
    when(mockProgressService.getProgress('project03', anything())).thenResolve(new ProjectProgress([]));
    env.selectProject('paratext04');
    env.selectProject('paratext03');
    resolveProject04Progress(env.genesisWithTextProgress());
    env.wait();

    expect(env.component.targetProjectId).toBe('project03');
    expect(env.component.booksWithExistingText).toEqual([]);
    expect(env.component.showOverwriteConfirmation).toBe(false);
  }));
});

class TestEnvironment {
  component: DraftImportWizardComponent;
  /** The projects whose progress shows text (the project04 fixture); the others report no text at all. */
  readonly projectsWithText = new Set<string>(['project04']);
  fixture: ComponentFixture<DraftImportWizardComponent>;

  private readonly realtimeService: TestRealtimeService = TestBed.inject<TestRealtimeService>(TestRealtimeService);

  constructor() {
    when(mockDraftNotificationService.draftApplyProgress$(anything())).thenReturn(NEVER);
    when(mockDraftNotificationService.reconnected$(anything())).thenReturn(NEVER);
    when(mockProjectNotificationService.syncProgress$(anything())).thenReturn(NEVER);
    this.fixture = TestBed.createComponent(DraftImportWizardComponent);
    this.component = this.fixture.componentInstance;

    when(mockActivatedProjectService.projectId$).thenReturn(of('project01'));
    when(mockParatextService.getProjects()).thenResolve([
      // Source project
      {
        paratextId: 'paratext01',
        name: 'Project 01',
        shortName: 'P01',
        projectId: 'project01',
        isConnected: true
      } as ParatextProject,
      // Target project that is not yet on Scripture Forge
      {
        paratextId: 'paratext02',
        name: 'Project 02',
        shortName: 'P02',
        isConnectable: true
      } as ParatextProject,
      // Target project that is on Scripture Forge and does not have the books
      {
        paratextId: 'paratext03',
        name: 'Project 03',
        shortName: 'P03',
        projectId: 'project03',
        isConnected: true
      } as ParatextProject,
      // Target project that is on Scripture Forge and has the books
      {
        paratextId: 'paratext04',
        name: 'Project 04',
        shortName: 'P04',
        projectId: 'project04',
        isConnected: true
      } as ParatextProject
    ]);

    this.realtimeService.addSnapshot<SFProjectProfile>(SFProjectProfileDoc.COLLECTION, {
      id: 'project02',
      data: createTestProjectProfile({}, 2)
    });
    this.realtimeService.addSnapshot<SFProjectProfile>(SFProjectProfileDoc.COLLECTION, {
      id: 'project03',
      data: createTestProjectProfile({}, 3)
    });
    this.realtimeService.addSnapshot<SFProjectProfile>(SFProjectProfileDoc.COLLECTION, {
      id: 'project04',
      data: createTestProjectProfile(
        {
          texts: [
            { bookNum: 1, chapters: [{ number: 1 }] },
            { bookNum: 2, chapters: [{ number: 1 }] },
            { bookNum: 3, chapters: [{ number: 1 }] },
            { bookNum: 4, chapters: [{ number: 1 }, { number: 2 }] }
          ]
        },
        4
      )
    });

    // Has text in the same chapters as project04's profile (books 1-3 chapter 1, book 4 chapters 1 and 2). It also has
    // a blank Genesis 2 and an untranslated Deuteronomy, so tests cover chapters and books that exist without text. The
    // other projects have no text at all.
    const project04Progress = new ProjectProgress([
      new BookProgress('GEN', [new ChapterProgress(1, 75, 75), new ChapterProgress(2, 0, 25)]),
      new BookProgress('EXO', [new ChapterProgress(1, 100, 100)]),
      new BookProgress('LEV', [new ChapterProgress(1, 50, 100)]),
      new BookProgress('NUM', [new ChapterProgress(1, 10, 11), new ChapterProgress(2, 10, 11)]),
      new BookProgress('DEU', [new ChapterProgress(1, 0, 10)])
    ]);
    when(mockProgressService.getProgress(anything(), anything())).thenCall((projectId: string) =>
      Promise.resolve(this.projectsWithText.has(projectId) ? project04Progress : new ProjectProgress([]))
    );
    when(mockProjectService.onlineCreate(anything())).thenResolve('project02');
    when(mockProjectService.get(anything())).thenCall(id =>
      this.realtimeService.subscribe(SFProjectProfileDoc.COLLECTION, id)
    );
    when(mockTextDocService.userHasGeneralEditRight(anything())).thenReturn(true);
    this.realtimeService.addSnapshot<SFProjectUserConfig>(SFProjectUserConfigDoc.COLLECTION, {
      id: 'project01:user01',
      data: { selectedDraftTargetParatextId: 'paratext02' } as SFProjectUserConfig
    });
    when(mockProjectService.getUserConfig(anything(), anything())).thenCall(() =>
      this.realtimeService.subscribe(SFProjectUserConfigDoc.COLLECTION, 'project01:user01')
    );
    this.fixture.detectChanges();
  }

  clickNextButton(step: number, suffix: string = 'next'): void {
    this.isStepVisible(step);
    const nextButton: DebugElement = this.fixture.debugElement.query(
      By.css(`.button-strip button[data-test-id="step-${step}-${suffix}"]`)
    );

    // Verify the button is present and clickable
    expect(nextButton).not.toBeNull();
    expect(nextButton.nativeElement.disabled).toBe(false);

    // Click the button
    nextButton.nativeElement.click();
    this.wait();
  }

  nextButton(step: number): HTMLButtonElement {
    return this.fixture.nativeElement.querySelector(`.button-strip button[data-test-id="step-${step}-next"]`);
  }

  get overwriteCheckNotice(): HTMLElement | null {
    return this.fixture.nativeElement.querySelector('.overwrite-check-notice');
  }

  clickOverwriteCheckRetry(): void {
    this.fixture.nativeElement.querySelector('.overwrite-check-retry').click();
    this.wait();
  }

  isStepVisible(step: number): void {
    const stepperDebug = this.fixture.debugElement.query(By.directive(MatStepper));
    const stepperInstance = stepperDebug.componentInstance;

    // Remove skipped steps
    if (step >= 5 && !this.component.showOverwriteConfirmation) --step;
    if (step >= 4 && !this.component.showBookSelection) --step;
    if (step >= 3 && !this.component.needsConnection) --step;
    if (step >= 2 && !this.component.needsConnection) --step;

    expect(stepperInstance.selectedIndex).toBe(step - 1);
  }

  clickOverwriteCheckbox(): void {
    const overwriteCheckbox: DebugElement = this.fixture.debugElement.query(By.css('form mat-checkbox input'));

    // Verify the overwrite checkbox is present
    expect(overwriteCheckbox).not.toBeNull();

    // Click the checkbox
    overwriteCheckbox.nativeElement.click();
    this.wait();
  }

  importDraft(): void {
    // Ensure that the draft import was started
    verify(
      mockProjectService.onlineApplyPreTranslationToProject('project01', anything(), anything(), anything())
    ).once();

    // Have the backend notify that the draft is imported
    this.component.updateDraftApplyState('project01', {
      bookNum: 0,
      chapterNum: 0,
      status: DraftApplyStatus.Successful,
      totalChapters: 0
    } as DraftApplyState);
    this.wait();
  }

  lowConfidenceWarning(): HTMLElement | null {
    return this.fixture.nativeElement.querySelector('app-display-confidence app-notice');
  }

  selectProject(paratextId: string): void {
    const projectSelect: DebugElement = this.fixture.debugElement.query(By.css('app-project-select'));

    // Verify the project selector is present and clickable
    expect(projectSelect).not.toBeNull();
    const projectSelectComponent = projectSelect.componentInstance as ProjectSelectComponent;
    expect(projectSelectComponent.projects?.length ?? 0).toBeGreaterThan(0);

    // Set the selected project
    projectSelectComponent.value = paratextId;
    this.wait();
  }

  syncSourceProject(): void {
    this.component.isSyncing = false;
    this.component.syncComplete = true;
    this.wait();
  }

  /** Finishes the target project's connection sync, after which the project holds text the import would overwrite. */
  syncTargetProject(): void {
    this.projectsWithText.add(this.component.targetProjectId!);
    this.component.updateConnectStatus(false);
    this.wait();
  }

  /** Progress for a project whose Genesis has text in chapter 1. */
  genesisWithTextProgress(): ProjectProgress {
    return new ProjectProgress([new BookProgress('GEN', [new ChapterProgress(1, 10, 10)])]);
  }

  wait(): void {
    tick();
    this.fixture.detectChanges();
    tick();
    this.fixture.detectChanges();
  }
}

function configureDraft(scriptureRange: string, hasLowConfidence: boolean): void {
  const buildDto: BuildDto = {
    additionalInfo: {
      dateFinished: '2026-01-14T15:16:17.18+00:00',
      translationScriptureRanges: [{ projectId: 'P01', scriptureRange }]
    },
    executionData: hasLowConfidence
      ? {
          diagnostics: scriptureRange.split(';').map(
            bookId =>
              ({
                code: ServalDiagnosticCode.LowConfidence,
                data: { bookId }
              }) as Partial<ServalBuildDiagnostic>
          )
        }
      : undefined
  } as BuildDto;
  TestBed.overrideProvider(MAT_DIALOG_DATA, { useValue: buildDto });
}
