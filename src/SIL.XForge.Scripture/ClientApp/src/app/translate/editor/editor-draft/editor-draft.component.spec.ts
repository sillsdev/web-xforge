import { ComponentFixture, fakeAsync, flush, TestBed, tick } from '@angular/core/testing';
import { MatIcon } from '@angular/material/icon';
import { MatProgressBar } from '@angular/material/progress-bar';
import { MatSelect, MatSelectChange } from '@angular/material/select';
import { MatTooltip } from '@angular/material/tooltip';
import { Canon } from '@sillsdev/scripture';
import { QuillService } from 'ngx-quill';
import { TranslocoMarkupModule } from 'ngx-transloco-markup';
import { Delta } from 'quill';
import { SFProjectRole } from 'realtime-server/lib/esm/scriptureforge/models/sf-project-role';
import { createTestProjectProfile } from 'realtime-server/lib/esm/scriptureforge/models/sf-project-test-data';
import { ParagraphBreakFormat, QuoteFormat } from 'realtime-server/lib/esm/scriptureforge/models/translate-config';
import { BehaviorSubject, firstValueFrom, NEVER, of, Subject } from 'rxjs';
import { anything, mock, resetCalls, verify, when } from 'ts-mockito';
import { ActivatedProjectService } from 'xforge-common/activated-project.service';
import { AuthService } from 'xforge-common/auth.service';
import { CommandError, CommandErrorCode } from 'xforge-common/command.service';
import { DialogService } from 'xforge-common/dialog.service';
import { ErrorReportingService } from 'xforge-common/error-reporting.service';
import { ExternalUrlService } from 'xforge-common/external-url.service';
import { I18nService } from 'xforge-common/i18n.service';
import { NoticeService } from 'xforge-common/notice.service';
import { OnlineStatusService } from 'xforge-common/online-status.service';
import { provideTestOnlineStatus } from 'xforge-common/test-online-status-providers';
import { TestOnlineStatusService } from 'xforge-common/test-online-status.service';
import { provideTestRealtime } from 'xforge-common/test-realtime-providers';
import { configureTestingModule, getTestTranslocoModule } from 'xforge-common/test-utils';
import { SFProjectProfileDoc } from '../../../core/models/sf-project-profile-doc';
import { SF_TYPE_REGISTRY } from '../../../core/models/sf-type-registry';
import { Revision } from '../../../core/paratext.service';
import { ProjectNotificationService } from '../../../core/project-notification.service';
import { SFProjectService } from '../../../core/sf-project.service';
import { TextDocService } from '../../../core/text-doc.service';
import { BuildDto, ServalBuildDiagnostic, ServalDiagnosticCode } from '../../../machine-api/build-dto';
import { BuildStates } from '../../../machine-api/build-states';
import { provideQuillRegistrations } from '../../../shared/text/quill-editor-registration/quill-providers';
import { EDITOR_READY_TIMEOUT } from '../../../shared/text/text.component';
import { DraftGenerationService } from '../../draft-generation/draft-generation.service';
import { DraftHandlingService } from '../../draft-generation/draft-handling.service';
import { DraftApplyStatus } from '../../draft-generation/draft-import-wizard/draft-import-wizard.component';
import { DraftNotificationService } from '../../draft-generation/draft-notification.service';
import { HistoryRevisionFormatPipe } from '../editor-history/history-chooser/history-revision-format.pipe';
import { EditorDraftComponent } from './editor-draft.component';

const mockActivatedProjectService = mock(ActivatedProjectService);
const mockAuthService = mock(AuthService);
const mockDialogService = mock(DialogService);
const mockDraftGenerationService = mock(DraftGenerationService);
const mockDraftHandlingService = mock(DraftHandlingService);
const mockDraftNotificationService = mock(DraftNotificationService);
const mockErrorReportingService = mock(ErrorReportingService);
const mockI18nService = mock(I18nService);
const mockNoticeService = mock(NoticeService);
const mockProjectNotificationService = mock(ProjectNotificationService);
const mockSFProjectService = mock(SFProjectService);
const mockTextDocService = mock(TextDocService);
const mockUrlService = mock(ExternalUrlService);

describe('EditorDraftComponent', () => {
  let fixture: ComponentFixture<EditorDraftComponent>;
  let component: EditorDraftComponent;
  let testOnlineStatus: TestOnlineStatusService;
  const buildProgress$ = new BehaviorSubject<BuildDto | undefined>(undefined);
  let buildNotification$: Subject<unknown>;

  configureTestingModule(() => ({
    imports: [
      HistoryRevisionFormatPipe,
      EditorDraftComponent,
      MatProgressBar,
      MatSelect,
      MatIcon,
      MatTooltip,
      getTestTranslocoModule(),
      TranslocoMarkupModule
    ],
    providers: [
      provideQuillRegistrations(),
      provideTestOnlineStatus(),
      provideTestRealtime(SF_TYPE_REGISTRY),
      { provide: ActivatedProjectService, useMock: mockActivatedProjectService },
      { provide: AuthService, useMock: mockAuthService },
      { provide: DialogService, useMock: mockDialogService },
      { provide: DraftGenerationService, useMock: mockDraftGenerationService },
      { provide: DraftHandlingService, useMock: mockDraftHandlingService },
      { provide: DraftNotificationService, useMock: mockDraftNotificationService },
      { provide: ErrorReportingService, useMock: mockErrorReportingService },
      { provide: ExternalUrlService, useMock: mockUrlService },
      { provide: I18nService, useMock: mockI18nService },
      { provide: OnlineStatusService, useClass: TestOnlineStatusService },
      { provide: ProjectNotificationService, useMock: mockProjectNotificationService },
      { provide: NoticeService, useMock: mockNoticeService },
      { provide: SFProjectService, useMock: mockSFProjectService },
      { provide: TextDocService, useMock: mockTextDocService }
    ]
  }));

  beforeEach(async () => {
    // Pre-load Quill before each test to avoid async Quill import issues
    const quillService = TestBed.inject(QuillService);
    await firstValueFrom(quillService.getQuill());
  });

  beforeEach(() => {
    buildProgress$.next({ state: BuildStates.Completed } as BuildDto);
    const defaultProjectDoc: SFProjectProfileDoc = { data: createTestProjectProfile() } as SFProjectProfileDoc;
    when(mockActivatedProjectService.projectDoc$).thenReturn(of(defaultProjectDoc));
    when(mockActivatedProjectService.projectId$).thenReturn(of('targetProjectId'));
    when(mockDraftGenerationService.getBuildHistory(anything())).thenReturn(
      of([{ state: BuildStates.Completed } as BuildDto])
    );
    when(mockDraftGenerationService.getLastCompletedBuild(anything())).thenReturn(of(undefined));
    when(mockDraftGenerationService.pollBuildProgress(anything())).thenReturn(buildProgress$.asObservable());
    when(mockDraftHandlingService.getBookDraft(anything(), anything())).thenResolve(bookDraftByChapters);
    when(mockDraftHandlingService.opsHaveContent(anything())).thenReturn(true);
    when(mockSFProjectService.hasDraft(anything())).thenReturn(true);
    when(mockSFProjectService.hasDraft(anything(), anything(), anything(), anything())).thenReturn(true);
    buildNotification$ = new Subject<unknown>();
    when(mockProjectNotificationService.buildProgress$('targetProjectId')).thenReturn(buildNotification$);
    when(mockDraftNotificationService.draftApplyProgress$('targetProjectId')).thenReturn(NEVER);

    fixture = TestBed.createComponent(EditorDraftComponent);
    component = fixture.componentInstance;

    when(
      mockSFProjectService.onlineApplyPreTranslationToProject(anything(), anything(), anything(), anything())
    ).thenCall(projectId => {
      // Simulate the SignalR service emitting that the draft is being applied then successful
      tick();
      component.updateDraftApplyState(projectId, {
        bookNum: 0,
        chapterNum: 0,
        totalChapters: 0,
        status: DraftApplyStatus.InProgress
      });
      tick();
      component.updateDraftApplyState(projectId, {
        bookNum: 0,
        chapterNum: 0,
        totalChapters: 0,
        status: DraftApplyStatus.Successful
      });
    });

    testOnlineStatus = TestBed.inject(OnlineStatusService) as TestOnlineStatusService;

    component.projectId = 'targetProjectId';
    component.bookNum = 1;
    component.chapter = 1;
    component.isRightToLeft = false;
    component.ngOnChanges();
  });

  it('should handle offline when component created', fakeAsync(() => {
    testOnlineStatus.setIsOnline(false);
    fixture.detectChanges();
    expect(component.draftCheckState).toEqual('draft-unknown');
    expect(component.draftText).not.toBeUndefined();
    flush();
  }));

  it('should refresh build history when a build notification is received', fakeAsync(() => {
    const testProjectDoc: SFProjectProfileDoc = {
      data: createTestProjectProfile()
    } as SFProjectProfileDoc;
    when(mockDraftGenerationService.getGeneratedDraftHistory(anything(), anything(), anything())).thenReturn(
      of(draftHistory)
    );
    when(mockActivatedProjectService.changes$).thenReturn(of(testProjectDoc));
    spyOn<any>(component, 'getTargetOps').and.returnValue(of(targetDelta.ops!));
    fixture.detectChanges();
    tick(EDITOR_READY_TIMEOUT);
    resetCalls(mockDraftGenerationService);

    buildNotification$.next(undefined);
    verify(mockDraftGenerationService.getBuildHistory('targetProjectId')).once();
    expect(component.isLatestBuildCompleted).toBe(true);
    flush();
  }));

  it('should handle build is finishing', fakeAsync(() => {
    buildProgress$.next({ state: BuildStates.Finishing } as BuildDto);
    const testProjectDoc: SFProjectProfileDoc = {
      data: createTestProjectProfile()
    } as SFProjectProfileDoc;
    when(mockDraftGenerationService.getGeneratedDraftHistory(anything(), anything(), anything())).thenReturn(
      of(draftHistory)
    );
    when(mockActivatedProjectService.changes$).thenReturn(of(testProjectDoc));
    spyOn<any>(component, 'getTargetOps').and.returnValue(of(targetDelta.ops!));

    fixture.detectChanges();
    tick(EDITOR_READY_TIMEOUT);

    verify(mockDraftHandlingService.getBookDraft(anything(), anything())).never();
    expect(component.draftCheckState).toEqual('draft-unknown');
    expect(component.draftText).not.toBeUndefined();

    buildProgress$.next({ state: BuildStates.Completed } as BuildDto);
    fixture.detectChanges();
    tick(EDITOR_READY_TIMEOUT);

    verify(mockDraftHandlingService.getBookDraft(anything(), anything())).once();
    expect(component.draftCheckState).toEqual('draft-present');
    expect(component.draftText).not.toBeUndefined();
    flush();
  }));

  it('should populate draft text correctly and then handle going offline/online', fakeAsync(() => {
    const testProjectDoc: SFProjectProfileDoc = {
      data: createTestProjectProfile()
    } as SFProjectProfileDoc;

    when(mockActivatedProjectService.changes$).thenReturn(of(testProjectDoc));
    when(mockDraftGenerationService.getGeneratedDraftHistory(anything(), anything(), anything())).thenReturn(
      of(draftHistory)
    );
    spyOn<any>(component, 'getTargetOps').and.returnValue(of(targetDelta.ops!));

    testOnlineStatus.setIsOnline(false);
    fixture.detectChanges();
    tick(EDITOR_READY_TIMEOUT);
    expect(component.draftCheckState).toEqual('draft-unknown');

    testOnlineStatus.setIsOnline(true);
    tick(EDITOR_READY_TIMEOUT);
    expect(component.draftCheckState).toEqual('draft-present');
    expect(component.draftText.editor!.getContents().ops).toEqual(draftDelta.ops);

    testOnlineStatus.setIsOnline(false);
    fixture.detectChanges();
    expect(component.draftCheckState).toEqual('draft-present'); // Display if already fetched

    testOnlineStatus.setIsOnline(true);
    tick(EDITOR_READY_TIMEOUT);
    fixture.detectChanges();
    expect(component.draftCheckState).toEqual('draft-present');
    expect(component.draftText.editor!.getContents().ops).toEqual(draftDelta.ops);

    fixture.detectChanges();
    tick(EDITOR_READY_TIMEOUT);
    flush();
  }));

  it('should return ops and update the editor', fakeAsync(() => {
    const testProjectDoc: SFProjectProfileDoc = {
      data: createTestProjectProfile()
    } as SFProjectProfileDoc;
    when(mockDraftGenerationService.getGeneratedDraftHistory(anything(), anything(), anything())).thenReturn(
      of(draftHistory)
    );
    when(mockActivatedProjectService.changes$).thenReturn(of(testProjectDoc));
    spyOn<any>(component, 'getTargetOps').and.returnValue(of(targetDelta.ops!));

    fixture.detectChanges();
    tick(EDITOR_READY_TIMEOUT);

    verify(mockDraftHandlingService.getBookDraft(anything(), anything())).once();
    expect(component.draftCheckState).toEqual('draft-present');
    expect(component.draftText.editor!.getContents().ops).toEqual(draftDelta.ops);
    flush();
  }));

  it('should get book draft when changing chapter and book', fakeAsync(() => {
    const testProjectDoc: SFProjectProfileDoc = {
      data: createTestProjectProfile()
    } as SFProjectProfileDoc;
    when(mockDraftGenerationService.getGeneratedDraftHistory(anything(), anything(), anything())).thenReturn(
      of(draftHistory)
    );
    when(mockActivatedProjectService.changes$).thenReturn(of(testProjectDoc));
    spyOn<any>(component, 'getTargetOps').and.returnValue(of(targetDelta.ops!));

    // Initial load fetches draft for current selection.
    fixture.detectChanges();
    tick(EDITOR_READY_TIMEOUT);
    expect(component.bookNum).toBe(1);
    verify(mockDraftHandlingService.getBookDraft(anything(), anything())).once();

    // Changing chapter triggers another draft retrieval call.
    component.chapter = 2;
    component.ngOnChanges();
    fixture.detectChanges();
    tick(EDITOR_READY_TIMEOUT);
    verify(mockDraftHandlingService.getBookDraft(anything(), anything())).twice();

    // Changing book triggers one more draft retrieval call.
    component.bookNum = 2;
    component.chapter = 1;
    component.ngOnChanges();
    fixture.detectChanges();
    tick(EDITOR_READY_TIMEOUT);
    verify(mockDraftHandlingService.getBookDraft(anything(), anything())).thrice();
    flush();
  }));

  it('should support a timestamp earlier than the oldest draft', fakeAsync(() => {
    const testProjectDoc: SFProjectProfileDoc = {
      data: createTestProjectProfile()
    } as SFProjectProfileDoc;
    when(mockDraftGenerationService.getGeneratedDraftHistory(anything(), anything(), anything())).thenReturn(
      of(draftHistory)
    );
    when(mockActivatedProjectService.changes$).thenReturn(of(testProjectDoc));
    spyOn<any>(component, 'getTargetOps').and.returnValue(of(targetDelta.ops!));

    // Set the date to a time before the earliest draft
    fixture.componentInstance.timestamp = new Date('2024-03-22T03:02:01Z');

    // SUT
    fixture.detectChanges();
    tick(EDITOR_READY_TIMEOUT);

    verify(mockDraftHandlingService.getBookDraft(anything(), anything())).once();
    expect(component.draftCheckState).toEqual('draft-present');
    expect(component.draftText.editor!.getContents().ops).toEqual(draftDelta.ops);
    flush();
  }));

  it('should support a timestamp close to the oldest draft', fakeAsync(() => {
    const testProjectDoc: SFProjectProfileDoc = {
      data: createTestProjectProfile()
    } as SFProjectProfileDoc;
    when(mockDraftGenerationService.getGeneratedDraftHistory(anything(), anything(), anything())).thenReturn(
      of(draftHistory)
    );
    when(mockActivatedProjectService.changes$).thenReturn(of(testProjectDoc));
    spyOn<any>(component, 'getTargetOps').and.returnValue(of(targetDelta.ops!));

    // Set the date to a time just before the earliest draft
    // This will account for the delay in storing the draft
    const timestamp = new Date(draftHistory[0].timestamp);
    timestamp.setMinutes(timestamp.getMinutes() - 10);
    fixture.componentInstance.timestamp = timestamp;

    // SUT
    fixture.detectChanges();
    tick(EDITOR_READY_TIMEOUT);

    verify(mockDraftHandlingService.getBookDraft(anything(), anything())).once();
    expect(component.draftCheckState).toEqual('draft-present');
    expect(component.draftText.editor!.getContents().ops).toEqual(draftDelta.ops);
    flush();
  }));

  it('should show previous draft when history is enabled and not timestamp is provided', fakeAsync(() => {
    const testProjectDoc: SFProjectProfileDoc = {
      data: createTestProjectProfile()
    } as SFProjectProfileDoc;
    when(mockDraftGenerationService.getGeneratedDraftHistory(anything(), anything(), anything())).thenReturn(
      of(draftHistory)
    );
    when(mockActivatedProjectService.changes$).thenReturn(of(testProjectDoc));
    spyOn<any>(component, 'getTargetOps').and.returnValue(of(targetDelta.ops!));

    // SUT
    fixture.detectChanges();
    tick(EDITOR_READY_TIMEOUT);

    verify(mockDraftHandlingService.getBookDraft(anything(), anything())).once();
    expect(component.draftCheckState).toEqual('draft-present');
    expect(component.draftText.editor!.getContents().ops).toEqual(draftDelta.ops);
    flush();
  }));

  it('should show draft empty with dropdown when current draft empty with previous drafts available', fakeAsync(() => {
    const testProjectDoc: SFProjectProfileDoc = {
      data: createTestProjectProfile()
    } as SFProjectProfileDoc;
    when(mockDraftGenerationService.getGeneratedDraftHistory(anything(), anything(), anything())).thenReturn(
      of(draftHistory)
    );
    when(mockActivatedProjectService.changes$).thenReturn(of(testProjectDoc));
    spyOn<any>(component, 'getTargetOps').and.returnValue(of(targetDelta.ops!));
    when(mockDraftHandlingService.getBookDraft(anything(), anything())).thenResolve(emptyBookDraftByChapters);
    when(mockDraftHandlingService.opsHaveContent(anything())).thenReturn(false);

    // SUT
    fixture.detectChanges();
    tick(EDITOR_READY_TIMEOUT);

    verify(mockDraftHandlingService.getBookDraft(anything(), anything())).once();
    expect(component.draftCheckState).toEqual('draft-empty');
    expect(component.canApplyDraft).toBe(false);
    expect(component.canSelectDraft).toBe(true);
    expect(component.hasDraftToApply).toBe(false);
    flush();
  }));

  it('should show draft empty without dropdown when current draft empty and no previous drafts', fakeAsync(() => {
    const testProjectDoc: SFProjectProfileDoc = {
      data: createTestProjectProfile()
    } as SFProjectProfileDoc;
    when(mockDraftGenerationService.getGeneratedDraftHistory(anything(), anything(), anything())).thenReturn(
      of(draftHistory.slice(0, 1))
    );
    when(mockActivatedProjectService.changes$).thenReturn(of(testProjectDoc));
    spyOn<any>(component, 'getTargetOps').and.returnValue(of(targetDelta.ops!));
    when(mockDraftHandlingService.opsHaveContent(anything())).thenReturn(false);

    // SUT
    fixture.detectChanges();
    tick(EDITOR_READY_TIMEOUT);

    verify(mockDraftHandlingService.getBookDraft(anything(), anything())).once();
    expect(component.draftCheckState).toEqual('draft-empty');
    expect(component.canApplyDraft).toBe(false);
    expect(component.canSelectDraft).toBe(false);
    expect(component.hasDraftToApply).toBe(false);
    flush();
  }));

  it('should set editor to empty state when no revision', fakeAsync(() => {
    const testProjectDoc: SFProjectProfileDoc = {
      data: createTestProjectProfile()
    } as SFProjectProfileDoc;
    when(mockDraftGenerationService.getGeneratedDraftHistory(anything(), anything(), anything())).thenReturn(of([]));
    when(mockActivatedProjectService.changes$).thenReturn(of(testProjectDoc));
    spyOn<any>(component, 'getTargetOps').and.returnValue(of(targetDelta.ops!));

    fixture.detectChanges();
    tick(EDITOR_READY_TIMEOUT);

    verify(mockDraftHandlingService.getBookDraft(anything(), anything())).never();
    expect(component.draftCheckState).toEqual('draft-empty');
    flush();
  }));

  it('should return ops and update the editor when the selected revision changes', fakeAsync(() => {
    const testProjectDoc: SFProjectProfileDoc = {
      data: createTestProjectProfile()
    } as SFProjectProfileDoc;
    when(mockDraftGenerationService.getGeneratedDraftHistory(anything(), anything(), anything())).thenReturn(
      of(draftHistory)
    );
    when(mockActivatedProjectService.changes$).thenReturn(of(testProjectDoc));
    spyOn<any>(component, 'getTargetOps').and.returnValue(of(targetDelta.ops!));

    fixture.detectChanges();
    tick(EDITOR_READY_TIMEOUT);

    // SUT
    component.onSelectionChanged({ value: draftHistory[1] } as MatSelectChange);

    fixture.detectChanges();
    tick(EDITOR_READY_TIMEOUT);

    verify(mockDraftHandlingService.getBookDraft(anything(), anything())).twice();
    expect(component.draftCheckState).toEqual('draft-present');
    expect(component.draftText.editor!.getContents().ops).toEqual(draftDelta.ops);
    flush();
  }));

  it('should show the low confidence warning if selected revision has low confidence', fakeAsync(() => {
    const testProjectDoc: SFProjectProfileDoc = {
      data: createTestProjectProfile()
    } as SFProjectProfileDoc;
    when(mockDraftGenerationService.getGeneratedDraftHistory(anything(), anything(), anything())).thenReturn(
      of(draftHistory)
    );
    when(mockDraftGenerationService.getBuildHistory(anything())).thenReturn(
      of([
        {
          state: BuildStates.Completed,
          additionalInfo: { dateFinished: draftHistory[0].timestamp },
          executionData: {
            diagnostics: [
              { code: ServalDiagnosticCode.LowConfidence, data: { bookId: 'EXO' } } as Partial<ServalBuildDiagnostic>
            ]
          }
        } as BuildDto,
        {
          state: BuildStates.Completed,
          additionalInfo: { dateFinished: draftHistory[1].timestamp },
          executionData: {
            diagnostics: [
              { code: ServalDiagnosticCode.LowConfidence, data: { bookId: 'GEN' } } as Partial<ServalBuildDiagnostic>
            ]
          }
        } as BuildDto
      ])
    );
    when(mockActivatedProjectService.changes$).thenReturn(of(testProjectDoc));
    spyOn<any>(component, 'getTargetOps').and.returnValue(of(targetDelta.ops!));

    // SUT 1
    // The first item in the dropdown is selected by default
    // hasLowConfidence is false as we are looking at Genesis, but the diagnostic is for Exodus
    fixture.detectChanges();
    tick(EDITOR_READY_TIMEOUT);
    expect(component.hasLowConfidence).toBeFalse();

    // SUT 2
    // Select the second item in the dropdown
    // hasLowConfidence is true as we are looking at Genesis, and the diagnostic is for Genesis
    component.onSelectionChanged({ value: draftHistory[1] } as MatSelectChange);
    fixture.detectChanges();
    tick(EDITOR_READY_TIMEOUT);
    expect(component.hasLowConfidence).toBeTrue();

    // SUT 3
    // Select the first item in the dropdown again
    // hasLowConfidence is false as we are looking at Genesis, but the diagnostic is for Exodus
    component.onSelectionChanged({ value: draftHistory[0] } as MatSelectChange);
    fixture.detectChanges();
    tick(EDITOR_READY_TIMEOUT);
    expect(component.hasLowConfidence).toBeFalse();
    flush();
  }));

  it('should show the low confidence warning when the chapter is not in the latest build', fakeAsync(() => {
    const testProjectDoc: SFProjectProfileDoc = {
      data: createTestProjectProfile()
    } as SFProjectProfileDoc;
    // Genesis was drafted by an earlier build, but the latest build drafted a different book
    when(mockSFProjectService.hasDraft(anything(), anything(), anything(), true)).thenReturn(false);
    when(mockDraftGenerationService.getGeneratedDraftHistory(anything(), anything(), anything())).thenReturn(
      of([draftHistory[1]])
    );
    when(mockDraftGenerationService.getBuildHistory(anything())).thenReturn(
      of([
        {
          state: BuildStates.Completed,
          additionalInfo: { dateFinished: draftHistory[1].timestamp },
          executionData: {
            diagnostics: [
              { code: ServalDiagnosticCode.LowConfidence, data: { bookId: 'GEN' } } as Partial<ServalBuildDiagnostic>
            ]
          }
        } as BuildDto,
        {
          state: BuildStates.Completed,
          additionalInfo: { dateFinished: draftHistory[0].timestamp },
          executionData: { diagnostics: [] as ServalBuildDiagnostic[] }
        } as BuildDto
      ])
    );
    when(mockActivatedProjectService.changes$).thenReturn(of(testProjectDoc));
    spyOn<any>(component, 'getTargetOps').and.returnValue(of(targetDelta.ops!));

    fixture.detectChanges();
    tick(EDITOR_READY_TIMEOUT);
    expect(component.doesLatestCompletedHaveDraft).toBeFalse();
    expect(component.hasLowConfidence).toBeTrue();
    flush();
  }));

  it('should say which engine the selected draft was generated with', fakeAsync(() => {
    const testProjectDoc: SFProjectProfileDoc = {
      data: createTestProjectProfile()
    } as SFProjectProfileDoc;
    when(mockI18nService.translateStatic('drafting_engine.name_llm')).thenReturn('Frontier Drafting');
    when(mockDraftGenerationService.getGeneratedDraftHistory(anything(), anything(), anything())).thenReturn(
      of([draftHistory[1]])
    );
    when(mockDraftGenerationService.getBuildHistory(anything())).thenReturn(
      of([
        {
          state: BuildStates.Completed,
          additionalInfo: { dateFinished: draftHistory[1].timestamp, translationEngineType: 'Llm' }
        } as BuildDto
      ])
    );
    when(mockActivatedProjectService.changes$).thenReturn(of(testProjectDoc));
    spyOn<any>(component, 'getTargetOps').and.returnValue(of(targetDelta.ops!));

    fixture.detectChanges();
    tick(EDITOR_READY_TIMEOUT);
    fixture.detectChanges();

    const engineLine: HTMLElement | null = fixture.nativeElement.querySelector('.drafting-engine');
    expect(engineLine?.textContent).toContain('Frontier Drafting');
    flush();
  }));

  it('should not reload the build history when the chapter changes', fakeAsync(() => {
    const testProjectDoc: SFProjectProfileDoc = {
      data: createTestProjectProfile()
    } as SFProjectProfileDoc;
    when(mockDraftGenerationService.getGeneratedDraftHistory(anything(), anything(), anything())).thenReturn(
      of(draftHistory)
    );
    when(mockActivatedProjectService.changes$).thenReturn(of(testProjectDoc));
    spyOn<any>(component, 'getTargetOps').and.returnValue(of(targetDelta.ops!));

    fixture.detectChanges();
    tick(EDITOR_READY_TIMEOUT);
    verify(mockDraftGenerationService.getBuildHistory(anything())).once();

    // SUT
    component.chapter = 2;
    component.ngOnChanges();
    fixture.detectChanges();
    tick(EDITOR_READY_TIMEOUT);

    verify(mockDraftGenerationService.getBuildHistory(anything())).once();
    expect(component.isLatestBuildCompleted).toBe(true);
    flush();
  }));

  describe('applyDraft', () => {
    it('should allow user to apply draft when formatting selected', fakeAsync(() => {
      const testProjectDoc: SFProjectProfileDoc = {
        data: createTestProjectProfile({
          texts: [
            {
              bookNum: 1,
              chapters: [{ number: 1, permissions: { user01: SFProjectRole.ParatextAdministrator } }]
            }
          ],
          translateConfig: {
            draftConfig: {
              usfmConfig: { paragraphFormat: ParagraphBreakFormat.BestGuess, quoteFormat: QuoteFormat.Denormalized }
            }
          }
        })
      } as SFProjectProfileDoc;
      when(mockDraftGenerationService.getGeneratedDraftHistory(anything(), anything(), anything())).thenReturn(
        of(draftHistory)
      );
      when(mockActivatedProjectService.changes$).thenReturn(of(testProjectDoc));
      when(mockDialogService.confirm(anything(), anything())).thenResolve(true);
      when(mockDraftHandlingService.canApplyDraft(anything(), anything(), anything(), anything())).thenReturn(true);
      spyOn<any>(component, 'getTargetOps').and.returnValue(of(targetDelta.ops));

      fixture.detectChanges();
      tick(EDITOR_READY_TIMEOUT);

      expect(component.canApplyDraft).toBe(true);
      flush();
    }));

    it('should show a prompt when applying if the target has content', fakeAsync(() => {
      const testProjectDoc: SFProjectProfileDoc = {
        data: createTestProjectProfile()
      } as SFProjectProfileDoc;
      when(mockDraftGenerationService.getGeneratedDraftHistory(anything(), anything(), anything())).thenReturn(
        of(draftHistory)
      );
      when(mockActivatedProjectService.changes$).thenReturn(of(testProjectDoc));
      when(mockDialogService.confirm(anything(), anything())).thenResolve(true);
      spyOn<any>(component, 'getTargetOps').and.returnValue(of(targetDelta.ops));

      fixture.detectChanges();
      tick(EDITOR_READY_TIMEOUT);

      component.draftText.editor?.setContents(draftDelta);

      component.applyDraft();
      tick(EDITOR_READY_TIMEOUT);

      verify(mockDialogService.confirm(anything(), anything())).once();
      expect(component.isDraftApplied).toBe(true);
      flush();
    }));

    it('should not show a prompt when applying if the target has no content', fakeAsync(() => {
      const testProjectDoc: SFProjectProfileDoc = {
        data: createTestProjectProfile()
      } as SFProjectProfileDoc;
      when(mockDraftGenerationService.getGeneratedDraftHistory(anything(), anything(), anything())).thenReturn(
        of(draftHistory)
      );
      when(mockActivatedProjectService.changes$).thenReturn(of(testProjectDoc));
      spyOn<any>(component, 'getTargetOps').and.returnValue(of([]));

      fixture.detectChanges();
      tick(EDITOR_READY_TIMEOUT);

      component.draftText.editor?.setContents(draftDelta);

      component.applyDraft();
      tick(EDITOR_READY_TIMEOUT);

      verify(mockDialogService.confirm(anything(), anything())).never();
      expect(component.isDraftApplied).toBe(true);
      flush();
    }));

    it('should throw error if there is no draft', fakeAsync(() => {
      component.applyDraft().catch(e => {
        expect(e).toEqual(new Error('No draft to apply.'));
      });
      flush();
    }));

    it('should apply draft using draft viewer service', fakeAsync(() => {
      const testProjectDoc: SFProjectProfileDoc = {
        data: createTestProjectProfile()
      } as SFProjectProfileDoc;
      when(mockDraftGenerationService.getGeneratedDraftHistory(anything(), anything(), anything())).thenReturn(
        of(draftHistory)
      );
      when(mockActivatedProjectService.changes$).thenReturn(of(testProjectDoc));
      when(mockDialogService.confirm(anything(), anything())).thenResolve(true);
      spyOn<any>(component, 'getTargetOps').and.returnValue(of(targetDelta.ops));

      fixture.detectChanges();
      tick(EDITOR_READY_TIMEOUT);

      component.draftText.editor?.setContents(draftDelta);

      component.applyDraft();
      tick();

      expect(draftDelta.ops).toEqual(component['draftDelta']!.ops);
      verify(
        mockSFProjectService.onlineApplyPreTranslationToProject(
          component.textDocId!.projectId,
          Canon.bookNumberToId(component.textDocId!.bookNum) + ' ' + component.textDocId!.chapterNum,
          component.textDocId!.projectId,
          anything()
        )
      ).once();
      expect(component.isDraftApplied).toBe(true);
      flush();
    }));

    it('should immediately set applying state while the request is pending', fakeAsync(() => {
      const testProjectDoc: SFProjectProfileDoc = {
        data: createTestProjectProfile()
      } as SFProjectProfileDoc;
      when(mockDraftGenerationService.getGeneratedDraftHistory(anything(), anything(), anything())).thenReturn(
        of(draftHistory)
      );
      when(mockActivatedProjectService.changes$).thenReturn(of(testProjectDoc));
      when(mockDialogService.confirm(anything(), anything())).thenResolve(true);
      spyOn<any>(component, 'getTargetOps').and.returnValue(of(targetDelta.ops));

      fixture.detectChanges();
      tick(EDITOR_READY_TIMEOUT);
      component.draftText.editor?.setContents(draftDelta);

      // Simulate a slow connection where the request does not complete
      let resolveRequest!: (buildId: string) => void;
      when(
        mockSFProjectService.onlineApplyPreTranslationToProject(anything(), anything(), anything(), anything())
      ).thenReturn(new Promise<string>(resolve => (resolveRequest = resolve)));

      expect(component.draftCheckState).toEqual('draft-present');
      component.applyDraft();
      tick();

      expect(component.draftCheckState).toEqual('draft-applying');

      resolveRequest('build01');
      tick();
      expect(component.draftCheckState).toEqual('draft-applying');
      flush();
    }));

    it('should restore state if applying a draft fails', fakeAsync(() => {
      const testProjectDoc: SFProjectProfileDoc = {
        data: createTestProjectProfile()
      } as SFProjectProfileDoc;
      when(mockDraftGenerationService.getGeneratedDraftHistory(anything(), anything(), anything())).thenReturn(
        of(draftHistory)
      );
      when(mockActivatedProjectService.changes$).thenReturn(of(testProjectDoc));
      when(mockDialogService.confirm(anything(), anything())).thenResolve(true);
      spyOn<any>(component, 'getTargetOps').and.returnValue(of(targetDelta.ops));

      fixture.detectChanges();
      tick(EDITOR_READY_TIMEOUT);
      component.draftText.editor?.setContents(draftDelta);

      when(
        mockSFProjectService.onlineApplyPreTranslationToProject(anything(), anything(), anything(), anything())
      ).thenReject(new CommandError(CommandErrorCode.Other, '504 Gateway Timeout'));

      expect(component.draftCheckState).toEqual('draft-present');
      // The error is thrown and the apply draft will fail
      component.applyDraft();
      tick();
      expect(component.draftCheckState).toEqual('draft-present');
      flush();
    }));

    it('should show snackbar if applying a draft fails', fakeAsync(() => {
      const testProjectDoc: SFProjectProfileDoc = {
        data: createTestProjectProfile()
      } as SFProjectProfileDoc;
      when(mockDraftGenerationService.getGeneratedDraftHistory(anything(), anything(), anything())).thenReturn(
        of(draftHistory)
      );
      when(mockActivatedProjectService.changes$).thenReturn(of(testProjectDoc));
      when(mockDialogService.confirm(anything(), anything())).thenResolve(true);
      spyOn<any>(component, 'getTargetOps').and.returnValue(of(targetDelta.ops));
      fixture.detectChanges();
      tick(EDITOR_READY_TIMEOUT);

      // Does not report permission issues to bugsnag
      when(
        mockSFProjectService.onlineApplyPreTranslationToProject(anything(), anything(), anything(), anything())
      ).thenReject(new CommandError(CommandErrorCode.Forbidden, 'No Permission'));
      component.applyDraft();
      tick();
      verify(
        mockSFProjectService.onlineApplyPreTranslationToProject(
          component.textDocId!.projectId,
          Canon.bookNumberToId(component.textDocId!.bookNum) + ' ' + component.textDocId!.chapterNum,
          component.textDocId!.projectId,
          anything()
        )
      ).once();
      verify(mockNoticeService.showError(anything())).once();
      verify(mockErrorReportingService.silentError(anything())).never();
      expect(component.isDraftApplied).toBe(false);

      // Reset calls for next test
      resetCalls(mockSFProjectService);
      resetCalls(mockNoticeService);

      // Does not report network related issues to bugsnag
      when(
        mockSFProjectService.onlineApplyPreTranslationToProject(anything(), anything(), anything(), anything())
      ).thenReject(new CommandError(CommandErrorCode.Other, '504 Gateway Timeout'));
      component.applyDraft();
      tick();
      verify(
        mockSFProjectService.onlineApplyPreTranslationToProject(
          component.textDocId!.projectId,
          Canon.bookNumberToId(component.textDocId!.bookNum) + ' ' + component.textDocId!.chapterNum,
          component.textDocId!.projectId,
          anything()
        )
      ).once();
      verify(mockNoticeService.showError(anything())).once();
      verify(mockErrorReportingService.silentError(anything())).never();
      expect(component.isDraftApplied).toBe(false);

      // Reset calls for next test
      resetCalls(mockSFProjectService);
      resetCalls(mockNoticeService);

      // Reports to bugsnag if error is not network related
      when(
        mockSFProjectService.onlineApplyPreTranslationToProject(anything(), anything(), anything(), anything())
      ).thenReject(new CommandError(CommandErrorCode.Other, 'Unknown error'));
      component.applyDraft();
      tick();
      verify(
        mockSFProjectService.onlineApplyPreTranslationToProject(
          component.textDocId!.projectId,
          Canon.bookNumberToId(component.textDocId!.bookNum) + ' ' + component.textDocId!.chapterNum,
          component.textDocId!.projectId,
          anything()
        )
      ).once();
      verify(mockNoticeService.showError(anything())).once();
      verify(mockErrorReportingService.silentError(anything(), anything())).once();
      expect(component.isDraftApplied).toBe(false);
      flush();
    }));
  });

  describe('canConfigureFormatting', () => {
    beforeEach(() => {
      when(mockDraftGenerationService.getGeneratedDraftHistory(anything(), anything(), anything())).thenReturn(
        of(draftHistory)
      );
      spyOn<any>(component, 'getTargetOps').and.returnValue(of(targetDelta.ops));
    });

    it('should be true when latest build has draft and selected revision is latest', fakeAsync(() => {
      const testProjectDoc: SFProjectProfileDoc = {
        data: createTestProjectProfile({
          texts: [
            {
              bookNum: 1,
              chapters: [{ number: 1, permissions: { user01: SFProjectRole.ParatextAdministrator } }]
            }
          ]
        })
      } as SFProjectProfileDoc;
      when(mockActivatedProjectService.projectDoc$).thenReturn(of(testProjectDoc));
      when(mockActivatedProjectService.changes$).thenReturn(of(testProjectDoc));

      when(mockDraftGenerationService.getBuildHistory(anything())).thenReturn(
        of([{ state: BuildStates.Completed } as BuildDto])
      );
      fixture.detectChanges();
      tick(EDITOR_READY_TIMEOUT);

      expect(component.isSelectedDraftLatest).toBe(true);
      expect(component.canConfigureFormatting).toBe(true);
      flush();
    }));

    it('should be false when selected revision is not the latest', fakeAsync(() => {
      const testProjectDoc: SFProjectProfileDoc = {
        data: createTestProjectProfile({
          texts: [
            {
              bookNum: 1,
              chapters: [{ number: 1, permissions: { user01: SFProjectRole.ParatextAdministrator } }]
            }
          ]
        })
      } as SFProjectProfileDoc;
      when(mockActivatedProjectService.projectDoc$).thenReturn(of(testProjectDoc));
      when(mockActivatedProjectService.changes$).thenReturn(of(testProjectDoc));

      when(mockDraftGenerationService.getBuildHistory(anything())).thenReturn(
        of([{ state: BuildStates.Completed } as BuildDto])
      );
      fixture.detectChanges();
      tick(EDITOR_READY_TIMEOUT);
      expect(component.canConfigureFormatting).toBe(true);

      // Select earlier revision
      component.onSelectionChanged({ value: draftHistory[1] } as MatSelectChange);
      fixture.detectChanges();
      tick(EDITOR_READY_TIMEOUT);

      expect(component.isSelectedDraftLatest).toBe(false);
      expect(component.canConfigureFormatting).toBe(false);
      flush();
    }));

    it('should be false when latest build does not have a draft', fakeAsync(() => {
      const testProjectDoc: SFProjectProfileDoc = {
        data: createTestProjectProfile({
          texts: [
            {
              bookNum: 1,
              chapters: [{ number: 1, permissions: { user01: SFProjectRole.ParatextAdministrator } }]
            }
          ]
        })
      } as SFProjectProfileDoc;
      when(mockActivatedProjectService.projectDoc$).thenReturn(of(testProjectDoc));
      when(mockActivatedProjectService.changes$).thenReturn(of(testProjectDoc));
      when(mockSFProjectService.hasDraft(anything(), anything(), anything(), anything())).thenReturn(false);

      when(mockDraftGenerationService.getBuildHistory(anything())).thenReturn(
        of([{ state: BuildStates.Completed } as BuildDto])
      );
      fixture.detectChanges();
      tick(EDITOR_READY_TIMEOUT);
      tick();
      expect(component.isSelectedDraftLatest).toBe(true);
      expect(component.canConfigureFormatting).toBe(false);
      verify(mockSFProjectService.hasDraft(anything(), anything(), anything(), anything())).atLeast(1);
      flush();
    }));

    it('should be false when latest build is canceled even if draft exists and selected revision is the latest', fakeAsync(() => {
      const testProjectDoc: SFProjectProfileDoc = {
        data: createTestProjectProfile({
          texts: [
            {
              bookNum: 1,
              chapters: [{ number: 1, permissions: { user01: SFProjectRole.ParatextAdministrator } }]
            }
          ]
        })
      } as SFProjectProfileDoc;
      when(mockDraftGenerationService.getBuildHistory(anything())).thenReturn(
        of([{ state: BuildStates.Canceled } as BuildDto])
      );
      when(mockActivatedProjectService.projectDoc$).thenReturn(of(testProjectDoc));
      when(mockActivatedProjectService.changes$).thenReturn(of(testProjectDoc));

      fixture.detectChanges();
      tick(EDITOR_READY_TIMEOUT);

      expect(component.isSelectedDraftLatest).toBe(true);
      expect(component.doesLatestCompletedHaveDraft).toBe(true);
      expect(component.canConfigureFormatting).toBe(false);
      flush();
    }));
  });

  describe('getLocalizedBookChapter', () => {
    it('should return an empty string if bookNum or chapter is undefined', () => {
      component.bookNum = undefined;
      component.chapter = 1;
      expect(component['getLocalizedBookChapter']()).toEqual('');

      component.bookNum = 1;
      component.chapter = undefined;
      expect(component['getLocalizedBookChapter']()).toEqual('');
    });

    it('should return a localized book and chapter if both are not null', () => {
      when(mockI18nService.localizeBookChapter(1, 1)).thenReturn('Localized Book 1');
      component.bookNum = 1;
      component.chapter = 1;
      expect(component['getLocalizedBookChapter']()).toEqual('Localized Book 1');
    });
  });
});

const draftDelta = new Delta([
  {
    attributes: {
      segment: 'verse_1_1',
      'para-contents': true
    },
    insert: 'Draft verse 1. '
  },
  {
    attributes: {
      segment: 'verse_1_2',
      'para-contents': true
    },
    insert: 'Draft verse 2. '
  },
  {
    attributes: {
      segment: 'verse_1_3',
      'para-contents': true
    },
    insert: 'Draft verse 3. '
  },
  {
    insert: '\n',
    attributes: {
      para: {
        style: 'p'
      }
    }
  }
]);

const bookDraftByChapters = new Map<string, any[]>([
  ['1', draftDelta.ops],
  ['2', draftDelta.ops]
]);

const emptyDraftDelta = new Delta([
  {
    attributes: {
      segment: 'id_1'
    },
    insert: 'Non-verse content from the template'
  },
  {
    insert: '\n',
    attributes: {
      book: {
        code: '2JN',
        style: 'id'
      }
    }
  },
  {
    attributes: {
      segment: 'p_1',
      'para-contents': true
    },
    insert: 'More non-verse content from the template'
  },
  {
    insert: {
      verse: {
        number: '1',
        style: 'v'
      }
    }
  },
  {
    insert: '\n',
    attributes: {
      para: {
        style: 'p'
      }
    }
  }
]);

const emptyBookDraftByChapters = new Map<string, any[]>([['1', emptyDraftDelta.ops]]);

const draftHistory: Revision[] = [
  { source: 'Draft', timestamp: '2025-03-25T01:02:03Z' },
  { source: 'Draft', timestamp: '2025-03-22T03:02:01Z' }
];

const targetDelta = new Delta([
  {
    attributes: {
      segment: 'verse_1_1',
      'para-contents': true
    },
    insert: 'Existing verse 1. '
  },
  {
    attributes: {
      segment: 'verse_1_2',
      'para-contents': true
    },
    insert: 'Existing verse 2. '
  },
  {
    attributes: {
      segment: 'verse_1_3',
      'para-contents': true
    },
    insert: { blank: true }
  },
  {
    insert: '\n',
    attributes: {
      para: {
        style: 'p'
      }
    }
  }
]);
