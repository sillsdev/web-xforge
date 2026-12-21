import { TestbedHarnessEnvironment } from '@angular/cdk/testing/testbed';
import { Location } from '@angular/common';
import { ComponentFixture, fakeAsync, TestBed, tick } from '@angular/core/testing';
import { MatRadioButtonHarness } from '@angular/material/radio/testing';
import { ActivatedRoute } from '@angular/router';
import { QuillService } from 'ngx-quill';
import { User } from 'realtime-server/lib/esm/common/models/user';
import { createTestUser } from 'realtime-server/lib/esm/common/models/user-test-data';
import { SFProjectProfile } from 'realtime-server/lib/esm/scriptureforge/models/sf-project';
import { createTestProjectProfile } from 'realtime-server/lib/esm/scriptureforge/models/sf-project-test-data';
import { TextInfo } from 'realtime-server/lib/esm/scriptureforge/models/text-info';
import {
  DraftConfig,
  DraftingEngine,
  DraftUsfmConfig,
  ParagraphBreakFormat,
  QuoteFormat,
  TranslateConfig
} from 'realtime-server/lib/esm/scriptureforge/models/translate-config';
import { DeltaOperation } from 'rich-text';
import { firstValueFrom, of } from 'rxjs';
import { anything, deepEqual, mock, verify, when } from 'ts-mockito';
import { ActivatedProjectService } from 'xforge-common/activated-project.service';
import { AuthService } from 'xforge-common/auth.service';
import { DialogService } from 'xforge-common/dialog.service';
import { I18nService } from 'xforge-common/i18n.service';
import { UserDoc } from 'xforge-common/models/user-doc';
import { NoticeService } from 'xforge-common/notice.service';
import { OnlineStatusService } from 'xforge-common/online-status.service';
import { provideTestOnlineStatus } from 'xforge-common/test-online-status-providers';
import { TestOnlineStatusService } from 'xforge-common/test-online-status.service';
import { provideTestRealtime } from 'xforge-common/test-realtime-providers';
import { TestRealtimeService } from 'xforge-common/test-realtime.service';
import { configureTestingModule, getTestTranslocoModule } from 'xforge-common/test-utils';
import { UserService } from 'xforge-common/user.service';
import { SFProjectProfileDoc } from '../../../core/models/sf-project-profile-doc';
import { SF_TYPE_REGISTRY } from '../../../core/models/sf-type-registry';
import { SFProjectService } from '../../../core/sf-project.service';
import { BuildDto } from '../../../machine-api/build-dto';
import { BuildStates } from '../../../machine-api/build-states';
import { ServalAdministrationService } from '../../../serval-administration/serval-administration.service';
import { provideQuillRegistrations } from '../../../shared/text/quill-editor-registration/quill-providers';
import { EDITOR_READY_TIMEOUT } from '../../../shared/text/text.component';
import { DraftGenerationService } from '../draft-generation.service';
import { DraftHandlingService } from '../draft-handling.service';
import { DraftSourcesAsArrays } from '../draft-source';
import { DraftSourcesService } from '../draft-sources.service';
import { DraftUsfmFormatComponent } from './draft-usfm-format.component';

const mockedActivatedRoute = mock(ActivatedRoute);
const mockedDraftHandlingService = mock(DraftHandlingService);
const mockedDraftGenerationService = mock(DraftGenerationService);
const mockedActivatedProjectService = mock(ActivatedProjectService);
const mockedProjectService = mock(SFProjectService);
const mockedDraftSourcesService = mock(DraftSourcesService);
const mockedUserService = mock(UserService);
const mockedServalAdministration = mock(ServalAdministrationService);
const mockedLocation = mock(Location);
const mockI18nService = mock(I18nService);
const mockedNoticeService = mock(NoticeService);
const mockedDialogService = mock(DialogService);

describe('DraftUsfmFormatComponent', () => {
  configureTestingModule(() => ({
    imports: [DraftUsfmFormatComponent, getTestTranslocoModule()],
    providers: [
      provideQuillRegistrations(),
      provideTestRealtime(SF_TYPE_REGISTRY),
      provideTestOnlineStatus(),
      { provide: DraftHandlingService, useMock: mockedDraftHandlingService },
      { provide: DraftGenerationService, useMock: mockedDraftGenerationService },
      { provide: ActivatedProjectService, useMock: mockedActivatedProjectService },
      { provide: ActivatedRoute, useMock: mockedActivatedRoute },
      { provide: SFProjectService, useMock: mockedProjectService },
      { provide: DraftSourcesService, useMock: mockedDraftSourcesService },
      { provide: UserService, useMock: mockedUserService },
      { provide: ServalAdministrationService, useMock: mockedServalAdministration },
      { provide: Location, useMock: mockedLocation },
      { provide: OnlineStatusService, useClass: TestOnlineStatusService },
      { provide: I18nService, useMock: mockI18nService },
      { provide: NoticeService, useMock: mockedNoticeService },
      { provide: DialogService, useMock: mockedDialogService },
      { provide: AuthService, useMock: mock(AuthService) }
    ]
  }));

  beforeEach(async () => {
    when(mockedActivatedRoute.params).thenReturn(of({}));

    // Pre-load Quill before each test to avoid async Quill import issues
    const quillService = TestBed.inject(QuillService);
    await firstValueFrom(quillService.getQuill());
  });

  it('shows message if user is not online', fakeAsync(async () => {
    const env = new TestEnvironment({
      project: {
        translateConfig: {
          draftConfig: {
            usfmConfig: { paragraphFormat: ParagraphBreakFormat.MoveToEnd, quoteFormat: QuoteFormat.Normalized }
          } as DraftConfig
        } as TranslateConfig
      }
    });

    expect(env.offlineMessage).toBeNull();

    env.onlineStatusService.setIsOnline(false);
    tick();
    env.fixture.detectChanges();
    expect(env.offlineMessage).not.toBeNull();
    expect(env.harnesses?.length).toEqual(5);
    const isDisabled: boolean = await env.harnesses![0].isDisabled();
    expect(isDisabled).toBe(true);
  }));

  it('allows selecting any book with a completed draft', fakeAsync(() => {
    const env = new TestEnvironment({
      project: {
        translateConfig: { draftConfig: { currentScriptureRange: 'GEN;EXO;NUM;' } as DraftConfig } as TranslateConfig
      }
    });
    tick(EDITOR_READY_TIMEOUT);
    env.fixture.detectChanges();
    tick(EDITOR_READY_TIMEOUT);
    expect(env.component.booksWithDrafts).toEqual([1, 2, 4]);
  }));

  it('navigates to book and chapter from route params', fakeAsync(() => {
    when(mockedActivatedRoute.params).thenReturn(of({ bookId: 'EXO', chapter: '2' }));
    const env = new TestEnvironment();
    tick(EDITOR_READY_TIMEOUT);
    env.fixture.detectChanges();
    tick(EDITOR_READY_TIMEOUT);
    expect(env.component.bookNum).toBe(2);
    expect(env.component.chapterNum).toBe(2);
    verify(mockedDraftHandlingService.getBookDraft(anything(), anything())).once();
  }));

  it('can navigate to first book and chapter if book does not exist', fakeAsync(() => {
    when(mockedActivatedRoute.params).thenReturn(of({ bookId: 'NUM', chapter: '1' }));
    const env = new TestEnvironment();
    tick(EDITOR_READY_TIMEOUT);
    env.fixture.detectChanges();
    tick(EDITOR_READY_TIMEOUT);
    expect(env.component.bookNum).toBe(1);
    expect(env.component.chapterNum).toBe(1);
    verify(mockedDraftHandlingService.getBookDraft(anything(), anything())).once();
  }));

  it('can navigate to book and chapter if first chapter has no draft', fakeAsync(() => {
    const bookDraft: Map<string, DeltaOperation[]> = new Map<string, DeltaOperation[]>();
    bookDraft.set('2', [
      { insert: { chapter: { number: 2 } }, attributes: { style: 'c' } },
      { insert: { verse: { number: 1 } }, attributes: { style: 'v' } },
      { insert: 'Verse 1 text.' }
    ]);
    const env = new TestEnvironment({
      project: {
        texts: [
          {
            bookNum: 3,
            chapters: [{ number: 1, lastVerse: 0, isValid: true, permissions: {} }],
            hasSource: true,
            permissions: {}
          }
        ],
        translateConfig: { draftConfig: { currentScriptureRange: 'LEV' } as DraftConfig } as TranslateConfig
      },
      bookDraft
    });
    tick(EDITOR_READY_TIMEOUT);
    env.fixture.detectChanges();
    tick(EDITOR_READY_TIMEOUT);
    expect(env.component.bookNum).toBe(3);
    expect(env.component.chapterNum).toBe(2);
    expect(env.component.chaptersWithDrafts).toEqual([2]);
    verify(mockedDraftHandlingService.getBookDraft(anything(), anything())).once();
  }));

  it('determines chapters with drafts based on draft chapters', fakeAsync(() => {
    const env = new TestEnvironment({
      project: {
        texts: [
          {
            bookNum: 1,
            chapters: [{ number: 1, lastVerse: 0, isValid: true, permissions: {} }],
            hasSource: true,
            permissions: {}
          }
        ]
      }
    });
    tick(EDITOR_READY_TIMEOUT);
    env.fixture.detectChanges();
    tick(EDITOR_READY_TIMEOUT);
    expect(env.component.bookNum).toBe(1);
    expect(env.component.chapterNum).toBe(1);
    // draft has 2 chapters
    expect(env.component.chaptersWithDrafts).toEqual([1, 2]);
    expect(env.component.showDraftSourceWarning).toBe(false);
    verify(mockedDraftHandlingService.getBookDraft(anything(), anything())).once();
  }));

  // Book and chapter changed
  it('navigates to a different book and chapter', fakeAsync(() => {
    const env = new TestEnvironment({
      project: {
        translateConfig: {
          draftConfig: {
            usfmConfig: { paragraphFormat: ParagraphBreakFormat.MoveToEnd, quoteFormat: QuoteFormat.Denormalized },
            currentScriptureRange: 'GEN;EXO;LEV'
          } as DraftConfig
        } as TranslateConfig
      }
    });

    verify(mockedDraftHandlingService.getBookDraft(anything(), anything())).once();
    expect(env.component.chaptersWithDrafts.length).toEqual(2);
    expect(env.component.booksWithDrafts.length).toEqual(3);

    env.component.bookChanged(2);
    tick();
    env.fixture.detectChanges();
    expect(env.component.chaptersWithDrafts.length).toEqual(2);
    verify(mockedDraftHandlingService.getBookDraft(anything(), anything())).twice();

    // changing chapters does not trigger a new call to get the book draft
    env.component.chapterChanged(2);
    tick();
    env.fixture.detectChanges();
    verify(mockedDraftHandlingService.getBookDraft(anything(), anything())).twice();
  }));

  it('should initialize and default to best guess and automatic quotes', fakeAsync(async () => {
    const env = new TestEnvironment({ canDenormalizeQuotes: true });
    expect(env.component.paragraphFormat.value).toBe(ParagraphBreakFormat.BestGuess);
    expect(env.component.quoteFormat.value).toBe(QuoteFormat.Denormalized);
    expect(await env.component.confirmLeave()).toBe(true);
    expect(env.quoteFormatWarning).toBeNull();
  }));

  it('should not show quote style for LLM builds', fakeAsync(async () => {
    const env = new TestEnvironment({ translationEngineType: DraftingEngine.Llm });
    expect(env.component.showQuoteStyle).toBe(false);
    expect(await env.component.confirmLeave()).toBe(true);
    expect(env.quoteStyleCard).toBeNull();
  }));

  it('should not show quote style for NMT+LLM builds', fakeAsync(async () => {
    const env = new TestEnvironment({ translationEngineType: DraftingEngine.NmtWithLlmPostProcessing });
    expect(env.component.showQuoteStyle).toBe(false);
    expect(await env.component.confirmLeave()).toBe(true);
    expect(env.quoteStyleCard).toBeNull();
  }));

  it('should show the currently selected format options', fakeAsync(() => {
    const env = new TestEnvironment({
      project: {
        translateConfig: {
          draftConfig: {
            usfmConfig: { paragraphFormat: ParagraphBreakFormat.MoveToEnd, quoteFormat: QuoteFormat.Normalized }
          } as DraftConfig
        } as TranslateConfig
      }
    });
    expect(env.component.paragraphFormat.value).toBe(ParagraphBreakFormat.MoveToEnd);
    expect(env.component.quoteFormat.value).toBe(QuoteFormat.Normalized);
  }));

  it('goes back if user chooses different configurations and then goes back', fakeAsync(async () => {
    const env = new TestEnvironment({
      project: {
        translateConfig: {
          draftConfig: {
            usfmConfig: { paragraphFormat: ParagraphBreakFormat.MoveToEnd, quoteFormat: QuoteFormat.Denormalized },
            currentScriptureRange: 'GEN;EXO'
          } as DraftConfig
        } as TranslateConfig,
        texts: [
          {
            bookNum: 1,
            chapters: [{ number: 1, lastVerse: 20, isValid: true, permissions: {} }],
            hasSource: true,
            permissions: {}
          }
        ]
      }
    });
    verify(mockedDraftHandlingService.getBookDraft(anything(), anything())).once();
    expect(env.harnesses?.length).toEqual(5);
    await env.harnesses![0].check();
    tick();
    env.fixture.detectChanges();
    verify(mockedProjectService.onlineSetUsfmConfig(env.projectId, anything())).never();
    verify(mockedDraftHandlingService.getBookDraft(anything(), anything())).twice();

    env.backButton.click();
    tick();
    env.fixture.detectChanges();
    // user will be prompted that there are unsaved changes
    expect(await env.component.confirmLeave()).toBe(true);
    verify(mockedProjectService.onlineSetUsfmConfig(env.projectId, anything())).never();
    verify(mockedLocation.back()).once();
  }));

  it('should save changes to the draft format', fakeAsync(async () => {
    const env = new TestEnvironment({
      project: {
        translateConfig: {
          draftConfig: {
            usfmConfig: { paragraphFormat: ParagraphBreakFormat.MoveToEnd, quoteFormat: QuoteFormat.Denormalized },
            currentScriptureRange: 'GEN;EXO'
          } as DraftConfig
        } as TranslateConfig
      }
    });
    verify(mockedDraftHandlingService.getBookDraft(anything(), anything())).once();
    expect(env.harnesses?.length).toEqual(5);
    await env.harnesses![0].check();
    tick();
    env.fixture.detectChanges();
    const config: DraftUsfmConfig = {
      paragraphFormat: ParagraphBreakFormat.BestGuess,
      quoteFormat: QuoteFormat.Denormalized
    };
    verify(mockedProjectService.onlineSetUsfmConfig(env.projectId, anything())).never();
    verify(mockedDraftHandlingService.getBookDraft(anything(), anything())).twice();

    env.saveButton.click();
    // detect immediate changes before the save operation is completed
    env.fixture.detectChanges();
    expect(env.fixture.nativeElement.querySelector('.progress.saving')).not.toBeNull();
    expect(env.saveButton.disabled).toBe(true);
    tick();
    env.fixture.detectChanges();
    verify(mockedProjectService.onlineSetUsfmConfig(env.projectId, deepEqual(config))).once();
    verify(mockedServalAdministration.onlineRetrievePreTranslationStatus(env.projectId)).once();
    // redirect to generate draft
    verify(mockedLocation.back()).once();
  }));

  it('should not save if format is empty', fakeAsync(() => {
    const env = new TestEnvironment();
    env.component.paragraphFormat.setValue(null);
    tick();
    env.fixture.detectChanges();
    env.component.saveChanges();
    tick();
    env.fixture.detectChanges();
    expect(env.component.usfmFormatForm.valid).toBe(true);
    expect(env.component.paragraphFormat.value).toBeNull();
    verify(mockedProjectService.onlineSetUsfmConfig(anything(), anything())).never();
    verify(mockedServalAdministration.onlineRetrievePreTranslationStatus(anything())).never();
  }));

  it('shows a notice if unable to detect the quote convention for the project', fakeAsync(() => {
    const env = new TestEnvironment({ canDenormalizeQuotes: false });
    expect(env.quoteFormatWarning).not.toBeNull();
  }));

  it('shows the draft using the font size configured for the project', fakeAsync(() => {
    const env = new TestEnvironment({ project: { defaultFontSize: 24 } });
    tick(EDITOR_READY_TIMEOUT);
    env.fixture.detectChanges();
    expect(env.component.fontSize).toEqual('2rem');
    expect(env.draftTextContainer?.style.fontSize).toEqual('2rem');
  }));

  it('shows a notice if unable to access the draft source', fakeAsync(() => {
    const env = new TestEnvironment({ userCanAccessDraftingSource: false });
    expect(env.draftSourceWarning).not.toBeNull();
    expect(env.component.showDraftSourceWarning).toBe(true);
  }));
});

class TestEnvironment {
  component: DraftUsfmFormatComponent;
  fixture: ComponentFixture<DraftUsfmFormatComponent>;
  harnesses?: MatRadioButtonHarness[];
  readonly projectId = 'project01';
  readonly userId = 'user01';
  onlineStatusService: TestOnlineStatusService;
  private readonly realtimeService: TestRealtimeService = TestBed.inject<TestRealtimeService>(TestRealtimeService);

  private translateConfig: Partial<TranslateConfig> = {
    draftConfig: { currentScriptureRange: 'GEN;EXO' } as DraftConfig
  };

  constructor(
    args: {
      project?: Partial<SFProjectProfile>;
      canDenormalizeQuotes?: boolean;
      userCanAccessDraftingSource?: boolean;
      bookDraft?: Map<string, DeltaOperation[]>;
      translationEngineType?: string;
    } = {}
  ) {
    this.realtimeService.addSnapshot<User>(UserDoc.COLLECTION, {
      id: this.userId,
      data: createTestUser({
        sites: {
          sf: {
            projects: [this.projectId, (args.userCanAccessDraftingSource ?? true) ? 'source01' : 'source02']
          }
        }
      })
    });
    this.onlineStatusService = TestBed.inject(OnlineStatusService) as TestOnlineStatusService;
    when(mockedDraftGenerationService.getLastCompletedBuild(anything())).thenReturn(
      of(this.getTestBuildDto(args.canDenormalizeQuotes ?? true, args.translationEngineType))
    );
    when(mockedUserService.getCurrentUser()).thenCall(() =>
      this.realtimeService.subscribe(UserDoc.COLLECTION, this.userId)
    );
    const bookDraft: Map<string, DeltaOperation[]> = new Map<string, DeltaOperation[]>();
    bookDraft.set('1', [
      { insert: { chapter: { number: 1 } }, attributes: { style: 'c' } },
      { insert: { verse: { number: 1 } }, attributes: { style: 'v' } },
      { insert: 'Verse 1 text.' }
    ]);
    bookDraft.set('2', [
      { insert: { chapter: { number: 2 } }, attributes: { style: 'c' } },
      { insert: { verse: { number: 1 } }, attributes: { style: 'v' } },
      { insert: 'Verse 1 text.' }
    ]);
    when(mockedDraftHandlingService.getBookDraft(anything(), anything())).thenResolve(args.bookDraft ?? bookDraft);
    when(mockedActivatedProjectService.projectId$).thenReturn(of(this.projectId));
    this.onlineStatusService.setIsOnline(true);
    when(mockedNoticeService.show(anything())).thenResolve();
    when(mockedDialogService.confirm(anything(), anything(), anything())).thenResolve(true);
    when(mockedServalAdministration.onlineRetrievePreTranslationStatus(anything())).thenResolve();
    this.setupProject(args.project);
    this.fixture = TestBed.createComponent(DraftUsfmFormatComponent);
    this.component = this.fixture.componentInstance;
    tick();
    const loader = TestbedHarnessEnvironment.loader(this.fixture);
    loader.getAllHarnesses(MatRadioButtonHarness).then(harnesses => (this.harnesses = harnesses));
    tick(EDITOR_READY_TIMEOUT);
    this.fixture.detectChanges();
  }

  get backButton(): HTMLButtonElement {
    return this.fixture.nativeElement.querySelector('.back');
  }

  get saveButton(): HTMLButtonElement {
    return this.fixture.nativeElement.querySelector('.save');
  }

  get offlineMessage(): HTMLElement | null {
    return this.fixture.nativeElement.querySelector('.offline-text');
  }

  get draftSourceWarning(): HTMLElement | null {
    return this.fixture.nativeElement.querySelector('.draft-source-warning');
  }

  get quoteFormatWarning(): HTMLElement | null {
    return this.fixture.nativeElement.querySelector('.quote-format-warning');
  }

  get quoteStyleCard(): HTMLElement | null {
    return this.fixture.nativeElement.querySelector('[data-test-id="quote-style"]');
  }

  get draftTextContainer(): HTMLElement | null {
    return this.fixture.nativeElement.querySelector('.viewer .ql-container');
  }

  private setupProject(project?: Partial<SFProjectProfile>): void {
    const texts: TextInfo[] = [
      {
        bookNum: 1,
        chapters: [
          { number: 1, lastVerse: 20, isValid: true, permissions: {} },
          { number: 2, lastVerse: 20, isValid: true, permissions: {} },
          { number: 3, lastVerse: 18, isValid: true, permissions: {} }
        ],
        hasSource: true,
        permissions: {}
      },
      {
        bookNum: 2,
        chapters: [
          { number: 1, lastVerse: 20, isValid: true, permissions: {} },
          { number: 2, lastVerse: 20, isValid: true, permissions: {} }
        ],
        hasSource: true,
        permissions: {}
      },
      {
        bookNum: 3,
        chapters: [
          { number: 2, lastVerse: 20, isValid: true, permissions: {} },
          { number: 3, lastVerse: 20, isValid: true, permissions: {} }
        ],
        hasSource: true,
        permissions: {}
      }
    ];
    const projectDoc = {
      id: this.projectId,
      data: createTestProjectProfile({
        translateConfig: project?.translateConfig ?? this.translateConfig,
        texts: project?.texts ?? texts,
        defaultFontSize: project?.defaultFontSize
      })
    } as SFProjectProfileDoc;
    when(mockedActivatedProjectService.projectId).thenReturn(this.projectId);
    when(mockedActivatedProjectService.projectDoc$).thenReturn(of(projectDoc));
    when(mockedActivatedProjectService.projectDoc).thenReturn(projectDoc);

    const translateSourceProjectDoc = {
      id: 'source01',
      data: createTestProjectProfile({ texts })
    } as SFProjectProfileDoc;
    when(mockedProjectService.getProfile('source01')).thenResolve(translateSourceProjectDoc);

    const draftSources: DraftSourcesAsArrays = {
      trainingSources: [
        {
          projectRef: 'source01',
          texts: [{ bookNum: 1 }, { bookNum: 2 }],
          writingSystem: { tag: 'es' },
          paratextId: 'ptsource01',
          name: 'Project 01',
          shortName: 'P01'
        }
      ],
      draftingSources: [
        {
          projectRef: 'source01',
          texts: [{ bookNum: 1 }, { bookNum: 2 }],
          writingSystem: { tag: 'es' },
          paratextId: 'ptsource01',
          name: 'Project 01',
          shortName: 'P01'
        }
      ],
      trainingTargets: [
        {
          projectRef: 'project01',
          texts: [{ bookNum: 1 }, { bookNum: 2 }, { bookNum: 3 }],
          writingSystem: { tag: 'en' },
          paratextId: 'paratextId1',
          name: 'Test Project 1',
          shortName: 'P1'
        }
      ]
    };
    when(mockedDraftSourcesService.getDraftProjectSources()).thenReturn(of(draftSources));
  }

  private getTestBuildDto(canDenormalizeQuotes: boolean, translationEngineType?: string): BuildDto {
    return {
      id: 'build01',
      state: BuildStates.Completed,
      message: '',
      queueDepth: 0,
      href: '',
      percentCompleted: 1.0,
      engine: { id: 'source01', href: '' },
      revision: 1,
      additionalInfo: {
        dateRequested: new Date().toISOString(),
        buildId: 'build01',
        step: 123,
        translationEngineId: 'engine01',
        translationScriptureRanges: [{ projectId: 'source01', scriptureRange: 'EXO' }],
        trainingScriptureRanges: [{ projectId: 'source01', scriptureRange: 'GEN' }],
        trainingDataFileIds: [] as string[],
        canDenormalizeQuotes,
        translationEngineType
      }
    };
  }
}
