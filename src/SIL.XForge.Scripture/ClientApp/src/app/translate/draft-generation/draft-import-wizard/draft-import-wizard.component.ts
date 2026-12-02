import { StepperSelectionEvent } from '@angular/cdk/stepper';
import { AsyncPipe, NgTemplateOutlet } from '@angular/common';
import { HttpErrorResponse } from '@angular/common/http';
import { ChangeDetectorRef, Component, DestroyRef, Inject, OnInit, ViewChild } from '@angular/core';
import { FormControl, FormGroup, FormsModule, ReactiveFormsModule, Validators } from '@angular/forms';
import { MatButton } from '@angular/material/button';
import { MatCheckbox } from '@angular/material/checkbox';
import { MAT_DIALOG_DATA, MatDialogContent, MatDialogRef } from '@angular/material/dialog';
import { MatIcon } from '@angular/material/icon';
import { MatProgressBar } from '@angular/material/progress-bar';
import {
  MatStep,
  MatStepLabel,
  MatStepper,
  MatStepperIcon,
  MatStepperNext,
  MatStepperPrevious
} from '@angular/material/stepper';
import { TranslocoModule } from '@ngneat/transloco';
import { Canon } from '@sillsdev/scripture';
import { TranslocoMarkupComponent } from 'ngx-transloco-markup';
import { BehaviorSubject, filter, Subscription } from 'rxjs';
import { ActivatedProjectService } from 'xforge-common/activated-project.service';
import { AuthService } from 'xforge-common/auth.service';
import { CommandError, CommandErrorCode } from 'xforge-common/command.service';
import { I18nService } from 'xforge-common/i18n.service';
import { LocationService } from 'xforge-common/location.service';
import { OnlineStatusService } from 'xforge-common/online-status.service';
import { UserService } from 'xforge-common/user.service';
import { quietTakeUntilDestroyed } from 'xforge-common/util/rxjs-util';
import { ParatextProject } from '../../../core/models/paratext-project';
import { SelectableProject } from '../../../core/models/selectable-project';
import { SFProjectDoc } from '../../../core/models/sf-project-doc';
import { roleCanEditTexts } from '../../../core/models/sf-project-role-info';
import { SFProjectUserConfigDoc } from '../../../core/models/sf-project-user-config-doc';
import { ParatextService } from '../../../core/paratext.service';
import { SFProjectService } from '../../../core/sf-project.service';
import { TextDocService } from '../../../core/text-doc.service';
import { BuildDto } from '../../../machine-api/build-dto';
import { ProjectSelectComponent } from '../../../project-select/project-select.component';
import { NoticeComponent } from '../../../shared/notice/notice.component';
import { BookProgress, ProgressService, ProjectProgress } from '../../../shared/progress-service/progress.service';
import { ChapterSet, VerboseScriptureRange } from '../../../shared/scripture-range';
import { booksFromScriptureRange, projectLabel } from '../../../shared/utils';
import { SyncProgressComponent } from '../../../sync/sync-progress/sync-progress.component';
import { DisplayConfidenceComponent } from '../build-confidences/display-confidence.component';
import { DraftNotificationService } from '../draft-notification.service';
import { hasLowConfidence } from '../draft-utils';

/**
 * Represents a book available for import with its draft chapters.
 */
export interface BookForImport {
  number: number; // Alias for bookNum to match Book interface
  bookNum: number;
  bookId: string;
  bookName: string;
  selected: boolean;
  /** The chapters drafted for this book, or undefined when the whole book was drafted. */
  chapters?: number[];
}

/**
 * A book that the user will be prompted to overwrite.
 */
export interface BookWithExistingText {
  bookNum: number;
  bookName: string;
  chapterNumbersWithText: number[];
}

/**
 * Tracks the progress of importing drafts.
 */
export interface ImportProgress {
  bookNum: number;
  bookId: string;
  bookName: string;
  totalChapters: number;
  completedChapters: number[];
  failedChapters: { chapterNum: number; message?: string }[];
}

export interface DraftApplyState {
  bookNum: number;
  chapterNum: number;
  totalChapters: number;
  message?: string;
  status: DraftApplyStatus;
}

/** The status of the background job that applies a draft. */
export interface DraftApplyJobStatus {
  finished: boolean;
  /** The final state of the job, which is the same as the final notification. Only set once the job has finished. */
  state?: DraftApplyState;
  /** The chapters that were applied, in the format "GEN 1". */
  applied: string[];
  /** The books and chapters that failed to apply, in the format "GEN" and "GEN 1". */
  failures: string[];
}

export enum DraftApplyStatus {
  None = 0,
  InProgress = 1,
  Successful = 2,
  Warning = 3,
  Failed = 4
}

/**
 * The target project's progress, which the overwrite check is run on, together with how fetching it is going. The
 * wizard only moves towards the import once it is `loaded`.
 */
type TargetProgressState =
  /** Nothing has been fetched: no target project is selected, it is not connected yet, or the user cannot edit it. */
  | { status: 'notRequested' }
  | { status: 'loading' }
  /** The fetch failed. A notice with a Retry button is shown. */
  | { status: 'failed' }
  | { status: 'loaded'; progress: ProjectProgress };

/**
 * The chapters of a book that hold any translated verse. Any existing text warrants the overwrite warning, unlike the
 * higher bar the new draft wizard uses to decide which chapters count as having content. Chapters whose verses hold
 * only notes (footnotes or cross references) deliberately get no warning, even though the import replaces them,
 * because such notes usually come from copying another project's verse structure when the project was set up and
 * are incidental.
 *
 * @param bookProgress The book's progress in the target project, or undefined if the project does not have the book.
 */
function getChaptersWithText(bookProgress: BookProgress | undefined): number[] {
  return (bookProgress?.chapters ?? [])
    .filter(chapter => chapter.translatedVerses > 0)
    .map(chapter => chapter.chapterNumber);
}

/**
 * Multi-step wizard dialog for importing drafts to a project.
 * Guides users through project selection, optional connection, book selection,
 * overwrite confirmation, import progress, and sync completion.
 */
@Component({
  selector: 'app-draft-import-wizard',
  imports: [
    AsyncPipe,
    FormsModule,
    ReactiveFormsModule,
    MatButton,
    MatCheckbox,
    MatDialogContent,
    MatIcon,
    MatProgressBar,
    MatStep,
    MatStepLabel,
    MatStepper,
    MatStepperIcon,
    MatStepperNext,
    MatStepperPrevious,
    NgTemplateOutlet,
    TranslocoModule,
    TranslocoMarkupComponent,
    DisplayConfidenceComponent,
    NoticeComponent,
    ProjectSelectComponent,
    SyncProgressComponent
  ],
  templateUrl: './draft-import-wizard.component.html',
  styleUrl: './draft-import-wizard.component.scss'
})
export class DraftImportWizardComponent implements OnInit {
  @ViewChild(MatStepper) stepper?: MatStepper;
  @ViewChild('importStep') importStep?: MatStep;

  // Step 1: Project selection
  projectSelectionForm = new FormGroup({
    targetParatextId: new FormControl<string | undefined>(undefined, Validators.required)
  });
  projects: ParatextProject[] = [];
  projectUserConfigDoc?: SFProjectUserConfigDoc;
  isLoadingProject = false;
  isLoadingProjects = true;
  targetProjectId?: string;
  selectedParatextProject?: ParatextProject;
  targetProjectDoc$ = new BehaviorSubject<SFProjectDoc | undefined>(undefined);
  canEditProject = true;
  projectLoadingFailed = false;
  sourceProjectId?: string;
  triedToAdvanceTooSoon = false;
  draftHasLowConfidence = false;
  bookNameWithLowConfidence: string = '';
  booksWithLowConfidence: string[] = [];
  selectedBooksWithLowConfidence = 0;

  // Step 2-3: Project connection (conditional)
  private _isConnecting = false;
  public get isConnecting(): boolean {
    return this._isConnecting;
  }
  public set isConnecting(value: boolean) {
    this.dialogRef.disableClose = value;
    this._isConnecting = value;
  }

  needsConnection = false;
  connectionError?: string;

  async connectToProject(skipStepperAdvance: boolean = false): Promise<void> {
    const paratextId = this.projectSelectionForm.value.targetParatextId;
    if (paratextId == null) {
      this.connectionError = this.i18n.translateStatic('draft_import_wizard.please_select_valid_project');
      return;
    }

    if (this.isConnecting) {
      return;
    }

    if (!skipStepperAdvance) {
      this.stepper?.next();
    }

    this.connectionError = undefined;
    this.isConnecting = true;

    const paratextProject = this.projects.find(p => p.paratextId === paratextId);
    if (paratextProject == null) {
      this.connectionError = this.i18n.translateStatic('draft_import_wizard.please_select_valid_project');
      this.isConnecting = false;
      return;
    }

    try {
      if (this.targetProjectId != null) {
        // SF project exists, just add user to it
        try {
          await this.projectService.onlineAddCurrentUser(this.targetProjectId);
        } catch (error) {
          if (error instanceof CommandError && error.code === CommandErrorCode.NotFound) {
            // The project was deleted, so just connect to it
            await this.connectToNewProject(paratextId);
            return;
          } else {
            throw error;
          }
        }

        this.markProjectAsConnected(paratextId, this.targetProjectId);

        // Reload project data after connection
        const projectDoc = await this.projectService.get(this.targetProjectId);
        await this.loadTargetProjectAndValidate(projectDoc);

        this.isConnecting = false;
        this.advanceFromConnection();
      } else {
        await this.connectToNewProject(paratextId);
      }
    } catch (error) {
      this.connectionError =
        error instanceof Error && error.message.length > 0
          ? error.message
          : this.i18n.translateStatic('draft_import_wizard.failed_to_connect_project');
      this.isConnecting = false;
    }
  }

  async connectToNewProject(paratextId: string): Promise<void> {
    // Create SF project for this Paratext project
    this.targetProjectId = await this.projectService.onlineCreate({
      paratextId: paratextId,
      sourceParatextId: null,
      checkingEnabled: false
    });
    this.markProjectAsConnected(paratextId, this.targetProjectId);

    // The stepper is already on the "connecting" step. updateConnectStatus() will handle the sync finishing.
    const projectDoc = await this.projectService.get(this.targetProjectId);
    this.targetProjectDoc$.next(projectDoc);
  }

  /**
   * Updates the cached Paratext projects for the newly connected project.
   */
  private markProjectAsConnected(paratextId: string, projectId: string): void {
    this.projects = this.projects.map(project =>
      project.paratextId === paratextId ? { ...project, projectId, isConnected: true } : project
    );
    this.selectedParatextProject = this.projects.find(project => project.paratextId === paratextId);
  }

  // Leaves the "Connected" step. The project is now connected, so the connect and connecting steps are removed and
  // "back" from later steps returns to project selection instead of the connect step.
  advanceFromConnection(): void {
    if (this.stepper == null) return;
    this.needsConnection = false;
    // Render the removal of the two connection steps, then select the step that now follows project selection.
    this.changeDetectorRef.detectChanges();
    this.stepper.selectedIndex = 1;
  }

  // Goes back from the "Connected" step to the project select step without re-introducing the "Needs Connection" step
  backFromConnected(): void {
    if (this.stepper == null) return;
    this.stepper.selectedIndex = 0;
    this.needsConnection = false;
  }

  retryProjectConnection(): void {
    void this.connectToProject(true);
  }

  updateConnectStatus(inProgress: boolean): void {
    if (!inProgress) {
      const projectDoc = this.targetProjectDoc$.value;
      if (projectDoc?.data == null) {
        this.isConnecting = false;
        return;
      }
      void this.loadTargetProjectAndValidate(projectDoc).finally(() => {
        this.isConnecting = false;
      });
    }
  }

  updateSyncStatus(inProgress: boolean): void {
    if (!inProgress && this.isSyncing) {
      this.isSyncing = false;
      this.syncComplete = true;
    }
  }

  onStepSelectionChange(event: StepperSelectionEvent): void {
    if (event.selectedStep === this.importStep && !this.importStepTriggered) {
      this.importStepTriggered = true;
      void this.startImport();
    }
  }

  // Step 4: Book Selection (conditional)
  availableBooksForImport: BookForImport[] = [];
  showBookSelection = false;

  // Step 5: Overwrite confirmation (conditional)
  showOverwriteConfirmation = false;
  overwriteForm = new FormGroup({
    confirmOverwrite: new FormControl(false, Validators.requiredTrue)
  });
  booksWithExistingText: BookWithExistingText[] = [];

  // Step 6: Import progress
  private _isImporting = false;
  public get isImporting(): boolean {
    return this._isImporting;
  }
  public set isImporting(value: boolean) {
    this.dialogRef.disableClose = value;
    this._isImporting = value;
  }

  importProgress: ImportProgress[] = [];
  importError?: string;
  importComplete = false;
  importStepTriggered = false;

  // Step 7: Sync confirmation and completion
  showSyncConfirmation = false;
  isSyncing = false;
  syncError?: string;
  syncComplete = false;
  skipSync = false;

  constructor(
    @Inject(MAT_DIALOG_DATA) readonly data: BuildDto,
    @Inject(MatDialogRef) private readonly dialogRef: MatDialogRef<DraftImportWizardComponent, boolean>,
    readonly destroyRef: DestroyRef,
    private readonly paratextService: ParatextService,
    private readonly draftNotificationService: DraftNotificationService,
    private readonly projectService: SFProjectService,
    private readonly progressService: ProgressService,
    private readonly textDocService: TextDocService,
    readonly i18n: I18nService,
    private readonly locationService: LocationService,
    private readonly onlineStatusService: OnlineStatusService,
    private readonly activatedProjectService: ActivatedProjectService,
    private readonly authService: AuthService,
    private readonly userService: UserService,
    private readonly changeDetectorRef: ChangeDetectorRef
  ) {
    this.draftedScriptureRange = VerboseScriptureRange.fromCombinedRanges(
      (this.data.additionalInfo?.translationScriptureRanges ?? []).map(range => range.scriptureRange)
    );
  }

  get isAppOnline(): boolean {
    return this.onlineStatusService.isOnline;
  }

  get availableBooksFromBuild(): number[] {
    const translationRanges = this.data.additionalInfo?.translationScriptureRanges ?? [];
    const bookNumbers = translationRanges.flatMap(range => booksFromScriptureRange(range.scriptureRange));
    return Array.from(new Set(bookNumbers));
  }

  /**
   * The chapters that were actually drafted in this build, with chapter detail preserved, unioned across translation
   * projects. For partial-book drafts this is e.g. `GEN30-32`; for a legacy whole-book draft (a book-level range) the
   * book maps to an empty chapter set, which serializes back to a book-only range (`GEN`) meaning "all chapters".
   * Computed once in the constructor; the build's translation ranges are fixed for the dialog's lifetime.
   */
  private readonly draftedScriptureRange: VerboseScriptureRange;

  /**
   * The target project's progress, fetched when the project is loaded (on selection, and after connecting it). Only
   * {@link loadTargetProgress} and {@link clearTargetProgress} change it.
   */
  private targetProgress: TargetProgressState = { status: 'notRequested' };

  /**
   * Whether the target project's progress failed to load. While true, a notice with a Retry button is shown and the
   * wizard does not move towards the import, because the import must not go ahead without the overwrite check.
   */
  get targetProgressFailedToLoad(): boolean {
    return this.targetProgress.status === 'failed';
  }

  get targetProgressLoaded(): boolean {
    return this.targetProgress.status === 'loaded';
  }

  /**
   * The chapter numbers drafted for the given book, or `null` when the whole book was drafted (no chapter detail, e.g.
   * a legacy build or a book-level range). `null` means "do not scope to specific chapters".
   */
  private draftedChaptersForBook(bookNum: number): number[] | null {
    const chapters = this.draftedScriptureRange.books.get(Canon.bookNumberToId(bookNum));
    if (chapters == null || chapters.count() === 0) return null;
    return [...chapters.chapters].sort((a, b) => a - b);
  }

  private _selectedBooks: BookForImport[] = [];
  get selectedBooks(): BookForImport[] {
    const value = this.availableBooksForImport.filter(b => b.selected);
    if (this._selectedBooks.toString() !== value.toString()) {
      this._selectedBooks = value;
    }

    return this._selectedBooks;
  }

  get readyToAdvanceFromProjectSelection(): boolean {
    return (
      this.projectSelectionForm.valid &&
      !this.isConnecting &&
      !this.isImporting &&
      !this.isLoadingProject &&
      // A project that still needs connecting has nothing more to load until it's connected
      (this.needsConnection || this.targetProgressLoaded)
    );
  }

  get singleBookName(): string {
    if (this.booksWithExistingText.length === 1) {
      return this.booksWithExistingText[0].bookName;
    }
    return '';
  }

  private get booksToImport(): BookForImport[] {
    return this.showBookSelection ? this.selectedBooks : this.availableBooksForImport;
  }

  ngOnInit(): void {
    this.activatedProjectService.projectId$
      .pipe(
        filter(projectId => projectId != null && projectId !== ''),
        quietTakeUntilDestroyed(this.destroyRef)
      )
      .subscribe(async projectId => {
        this.projectUserConfigDoc = await this.projectService.getUserConfig(projectId!, this.userService.currentUserId);
        await this.loadProjects();
        this.initializeAvailableBooks();
        this.sourceProjectId = projectId;
      });
  }

  bookChapterLink(bookNum: number, chapterNum: number): string {
    return `${this.locationService.origin}/projects/${this.targetProjectId}/translate/${Canon.bookNumberToId(bookNum)}/${chapterNum}`;
  }

  private async loadProjects(): Promise<void> {
    try {
      const allProjects = await this.paratextService.getProjects();
      // Filter to show only connectable projects (already have SF project or user is PT admin)
      this.projects = this.filterConnectable(allProjects);
      this.projectLoadingFailed = false;
    } catch (error) {
      this.projectLoadingFailed = true;
      this.projects = [];
      if (error instanceof HttpErrorResponse && error.status === 401) {
        this.authService.requestParatextCredentialUpdate();
      }
    } finally {
      this.isLoadingProjects = false;
    }
  }

  reloadProjects(): void {
    if (this.isLoadingProjects) {
      return;
    }
    this.isLoadingProjects = true;
    this.projectLoadingFailed = false;
    void this.loadProjects();
  }

  projectLabel(project: SelectableProject | undefined): string {
    return projectLabel(project);
  }

  /**
   * From the given paratext projects, returns those that either:
   * - already have a corresponding SF project
   * - or have current user as admin on the PT project
   */
  private filterConnectable(projects: ParatextProject[] | undefined): ParatextProject[] {
    return projects?.filter(project => project.projectId != null || project.isConnectable) ?? [];
  }

  private initializeAvailableBooks(): void {
    const bookNums = this.availableBooksFromBuild;
    this.availableBooksForImport = bookNums.map(bookNum => ({
      number: bookNum, // Alias for compatibility with Book interface
      bookNum,
      bookId: Canon.bookNumberToId(bookNum),
      bookName: this.i18n.localizeBook(bookNum),
      chapters: this.draftedChaptersForBook(bookNum) ?? undefined,
      selected: true // Pre-select all books by default
    }));

    // Show book selection only if multiple books
    this.showBookSelection = this.availableBooksForImport.length > 1;

    // Set up the low confidence flags for the project and books
    this.draftHasLowConfidence = hasLowConfidence(this.data);
    this.booksWithLowConfidence = bookNums
      .map(bookNum => Canon.bookNumberToId(bookNum))
      .filter(bookId => hasLowConfidence(this.data, bookId));
    if (this.booksWithLowConfidence.length > 0) {
      this.bookNameWithLowConfidence = this.i18n.localizeBook(this.booksWithLowConfidence[0]);
    }
  }

  async projectSelected(paratextId: string): Promise<void> {
    if (paratextId == null) {
      this.targetProjectDoc$.next(undefined);
      this.projectSelectionForm.patchValue({ targetParatextId: undefined });
      this.selectedParatextProject = undefined;
      this.resetProjectValidation();
      this.resetImportState();
      return;
    }

    const paratextProject = this.projects.find(p => p.paratextId === paratextId);
    if (paratextProject == null) {
      this.canEditProject = false;
      this.targetProjectDoc$.next(undefined);
      this.projectSelectionForm.patchValue({ targetParatextId: undefined });
      this.selectedParatextProject = undefined;
      this.resetImportState();
      return;
    }

    // Store the selected project
    await this.projectUserConfigDoc?.submitJson0Op(op => op.set(puc => puc.selectedDraftTargetParatextId, paratextId));

    this.projectSelectionForm.patchValue({ targetParatextId: paratextId });
    this.selectedParatextProject = paratextProject;
    this.resetProjectValidation();
    this.resetImportState();

    // Determine if we need to create SF project or connect to existing one
    if (paratextProject.projectId != null) {
      // SF project exists
      this.targetProjectId = paratextProject.projectId;
      this.needsConnection = !paratextProject.isConnected;

      // If the project still needs connection, we will analyze after connecting
      if (!this.needsConnection) {
        // Get the project profile to analyze
        this.isLoadingProject = true;
        try {
          const projectDoc = await this.projectService.get(this.targetProjectId);
          await this.loadTargetProjectAndValidate(projectDoc);
        } finally {
          this.isLoadingProject = false;
        }
      } else {
        // We require the user to be able to connect to the project and edit texts
        this.canEditProject = paratextProject.isConnectable && roleCanEditTexts(paratextProject.role);
        this.targetProjectDoc$.next(undefined);
      }
    } else {
      // Need to create SF project - this will happen after connection step
      this.isLoadingProject = true;
      try {
        this.targetProjectId = undefined;
        this.needsConnection = true;
        this.canEditProject = paratextProject.isConnectable;
        this.targetProjectDoc$.next(undefined);
      } finally {
        this.isLoadingProject = false;
      }
    }
  }

  private async loadTargetProjectAndValidate(projectDoc: SFProjectDoc): Promise<void> {
    // Check permissions for all books
    this.canEditProject = this.textDocService.userHasGeneralEditRight(projectDoc?.data);
    if (this.canEditProject) {
      this.targetProjectDoc$.next(projectDoc);
    } else {
      this.targetProjectDoc$.next(undefined);
    }

    // Drop progress held for a previous load, so the overwrite check sees the project as it is now
    this.clearTargetProgress();
    if (this.canEditProject) await this.loadTargetProgress();
  }

  private async ensureProjectExists(): Promise<boolean> {
    if (this.targetProjectId == null) {
      return false;
    }

    if (this.targetProjectDoc$.value?.data == null) {
      const profileDoc = await this.projectService.get(this.targetProjectId);
      if (profileDoc?.data == null) {
        return false;
      }
      this.targetProjectDoc$.next(profileDoc);
    }

    return true;
  }

  private resetProjectValidation(): void {
    this.canEditProject = true;
    this.clearTargetProgress();
  }

  onBookCheckboxChange(book: BookForImport, checked: boolean): void {
    book.selected = checked;
    this.resetImportState();
    this.countSelectedBooksWithLowConfidence();
    // If the progress is being fetched again, there is nothing to check against yet. The check runs when it arrives.
    if (this.targetProgress.status === 'loaded') {
      this.analyzeBooksForOverwriteConfirmation(this.targetProgress.progress);
    }
  }

  /** The label for a book's checkbox: the book name, or "Book 1-3, 7" when only some chapters were drafted. */
  bookLabel(book: BookForImport): string {
    if (book.chapters == null || book.chapters.length === 0) return book.bookName;
    return this.i18n.localizeBookWithChapters(book.bookId, new ChapterSet(book.chapters).toStringForDisplay());
  }

  async advanceFromProjectSelection(): Promise<void> {
    if (!this.readyToAdvanceFromProjectSelection) {
      this.triedToAdvanceTooSoon = true;
      return;
    } else {
      this.triedToAdvanceTooSoon = false;
    }

    // If project needs connection, advance to connection step (targetProjectId may be undefined)
    if (this.needsConnection) {
      this.stepper?.next();
      return;
    }

    // For connected projects, ensure we have a targetProjectId before proceeding
    if (this.targetProjectId == null) {
      this.triedToAdvanceTooSoon = true;
      return;
    }

    this.isLoadingProject = true;
    const projectExists = await this.ensureProjectExists();
    if (!projectExists) {
      this.isLoadingProject = false;
      return;
    }

    this.stepper?.next();
    this.isLoadingProject = false;
  }

  retryLoadingTargetProgress(): void {
    void this.loadTargetProgress();
  }

  /**
   * Fetches the target project's progress and runs the overwrite check on it. Requests fresh progress instead of a
   * cached copy, since it's used to warn about, and prevent accidentally overwriting, chapters that already have text.
   */
  private async loadTargetProgress(): Promise<void> {
    const projectId: string | undefined = this.targetProjectId;
    if (projectId == null) return;
    this.targetProgress = { status: 'loading' };

    let progress: ProjectProgress;
    try {
      progress = await this.progressService.getProgress(projectId, { maxStalenessMs: 0 });
    } catch {
      if (projectId === this.targetProjectId) this.targetProgress = { status: 'failed' };
      return;
    }
    // Ignore the result if the user chose another project while it was being fetched
    if (projectId !== this.targetProjectId) return;
    this.targetProgress = { status: 'loaded', progress };
    this.countSelectedBooksWithLowConfidence();
    this.analyzeBooksForOverwriteConfirmation(progress);
  }

  private clearTargetProgress(): void {
    this.targetProgress = { status: 'notRequested' };
  }

  /**
   * Works out which of the books to import already have text in the target project, and so whether to ask the user to
   * confirm overwriting it.
   */
  private analyzeBooksForOverwriteConfirmation(targetProgress: ProjectProgress): void {
    this.booksWithExistingText = [];
    for (const book of this.booksToImport) {
      const bookProgress: BookProgress | undefined = targetProgress.books.find(b => b.bookId === book.bookId);
      let chapterNumbersWithText: number[] = getChaptersWithText(bookProgress);
      // Only warn about chapters we will actually overwrite: the drafted chapters that already have target text. For a
      // whole-book draft (draftedChapters == null) every existing chapter is in scope, as before.
      const draftedChapters = this.draftedChaptersForBook(book.bookNum);
      if (draftedChapters != null) {
        chapterNumbersWithText = chapterNumbersWithText.filter(chapterNum => draftedChapters.includes(chapterNum));
      }
      if (chapterNumbersWithText.length > 0) {
        this.booksWithExistingText.push({
          bookNum: book.bookNum,
          bookName: book.bookName,
          chapterNumbersWithText
        });
      }
    }

    this.showOverwriteConfirmation = this.booksWithExistingText.length > 0;
  }

  /** Counts the books to import that have low confidence, for the notice on the book selection step. */
  private countSelectedBooksWithLowConfidence(): void {
    this.selectedBooksWithLowConfidence = 0;
    for (const book of this.booksToImport) {
      if (this.booksWithLowConfidence.includes(book.bookId)) {
        this.bookNameWithLowConfidence = this.i18n.localizeBook(book.bookId);
        this.selectedBooksWithLowConfidence++;
      }
    }
  }

  async startImport(): Promise<void> {
    this.importStepTriggered = true;
    if (this.targetProjectId == null || this.sourceProjectId == null) {
      this.importError = this.i18n.translateStatic('draft_import_wizard.project_context_unavailable');
      return;
    }

    this.isImporting = true;
    this.importError = undefined;
    this.importComplete = false;

    const booksToImport = this.booksToImport.filter(book => book.selected);

    if (booksToImport.length === 0) {
      this.isImporting = false;
      this.importError = this.i18n.translateStatic('draft_import_wizard.no_books_ready_for_import');
      return;
    }

    // Initialize progress tracking
    this.importProgress = booksToImport.map(book => ({
      bookNum: book.bookNum,
      bookId: book.bookId,
      bookName: book.bookName,
      totalChapters:
        this.booksWithExistingText.find(b => b.bookNum === book.bookNum)?.chapterNumbersWithText.length ?? 0,
      completedChapters: [],
      failedChapters: []
    }));

    try {
      await this.performImport(booksToImport);
    } catch (error) {
      this.importError = error instanceof Error ? error.message : 'Unknown error occurred';
      this.isImporting = false;
    }
  }

  private async performImport(books: BookForImport[]): Promise<void> {
    if (this.targetProjectId == null || this.sourceProjectId == null) {
      throw new Error('Missing project context for import');
    }

    // Listen for progress until the draft has been applied
    const sourceProjectId: string = this.sourceProjectId;
    const draftApplyProgress: Subscription = this.draftNotificationService
      .draftApplyProgress$(sourceProjectId)
      .pipe(quietTakeUntilDestroyed(this.destroyRef))
      .subscribe(draftApplyState => this.updateDraftApplyState(sourceProjectId, draftApplyState));

    // Notifications sent while the connection was lost are not replayed, so the final notification could be missed.
    // When the connection is back, ask the server how applying the draft ended.
    let jobId: string | undefined;
    let reconnectedBeforeJobStarted = false;
    const checkJobStatus = async (): Promise<void> => {
      if (jobId == null) {
        reconnectedBeforeJobStarted = true;
        return;
      }
      try {
        const status: DraftApplyJobStatus | undefined =
          await this.projectService.onlineGetApplyPreTranslationStatus(jobId);
        // Ignore the status if the final notification arrived while the status was being retrieved
        if (status?.finished === true && status.state != null && this.isImporting) {
          draftApplyProgress.unsubscribe();
          this.applyFinishedJobStatus(sourceProjectId, status);
        }
      } catch {
        // The job status will be checked again the next time the connection is restored
      }
    };
    draftApplyProgress.add(
      this.draftNotificationService
        .reconnected$(sourceProjectId)
        .pipe(quietTakeUntilDestroyed(this.destroyRef))
        .subscribe(() => void checkJobStatus())
    );
    await this.draftNotificationService.whenListening(sourceProjectId);

    // Build a scripture range and timestamp to import. Scope to the chapters that were actually drafted for each
    // selected book, so a partial-book draft imports only its chapters instead of attempting (and failing) every
    // chapter in the book. Books with no chapter detail (legacy/whole-book drafts) serialize back to a book-only range.
    const draftedRange = this.draftedScriptureRange;
    const scopedRange = new VerboseScriptureRange();
    for (const book of books) {
      scopedRange.books.set(book.bookId, draftedRange.books.get(book.bookId) ?? new ChapterSet(''));
    }
    const scriptureRange = scopedRange.toString();
    const timestamp: Date =
      this.data.additionalInfo?.dateGenerated != null ? new Date(this.data.additionalInfo.dateGenerated) : new Date();

    // Apply the pre-translation draft to the project
    try {
      jobId = await this.projectService.onlineApplyPreTranslationToProject(
        this.sourceProjectId,
        scriptureRange,
        this.targetProjectId,
        timestamp
      );
      // The connection may have been restored before the job was started
      if (reconnectedBeforeJobStarted) await checkJobStatus();
    } catch (error) {
      draftApplyProgress.unsubscribe();
      if (error instanceof CommandError && error.code === CommandErrorCode.NotFound) {
        this.importError = this.i18n.translateStatic('draft_import_wizard.project_deleted');
        // Reload the projects
        void this.loadProjects();
      } else if (error instanceof CommandError && error.code === CommandErrorCode.Forbidden) {
        this.importError = this.i18n.translateStatic('draft_import_wizard.permission_error');
      } else {
        this.importError = error instanceof Error ? error.message : 'Unknown error occurred';
      }
      this.isImporting = false;
    }
  }

  /**
   * Applies the outcome of a finished job when the notifications for it were missed.
   *
   * @param projectId The project identifier.
   * @param status The status of the finished job.
   */
  private applyFinishedJobStatus(projectId: string, status: DraftApplyJobStatus): void {
    if (status.state == null) return;

    // Replay the chapter notifications that were missed, so that the completed and failed chapters are correct
    if (status.state.status === DraftApplyStatus.Successful) {
      for (const progress of this.importProgress) {
        for (const failure of status.failures) {
          const [bookId, chapter] = failure.split(' ');
          const chapterNum: number = chapter == null ? 0 : +chapter;
          if (bookId === progress.bookId && !progress.failedChapters.some(c => c.chapterNum === chapterNum)) {
            this.updateDraftApplyState(projectId, {
              bookNum: progress.bookNum,
              chapterNum,
              totalChapters: 0,
              status: DraftApplyStatus.Failed
            });
          }
        }
        for (const applied of status.applied) {
          const [bookId, chapter] = applied.split(' ');
          if (bookId === progress.bookId && chapter != null) {
            this.updateDraftApplyState(projectId, {
              bookNum: progress.bookNum,
              chapterNum: +chapter,
              totalChapters: 0,
              status: DraftApplyStatus.Successful
            });
          }
        }
      }
    }

    this.updateDraftApplyState(projectId, status.state);
  }

  /**
   * Handler for SignalR notifications when applying a draft.
   *
   * @param projectId The project identifier.
   * @param draftApplyState The draft apply state from the backend.
   */
  updateDraftApplyState(projectId: string, draftApplyState: DraftApplyState): void {
    if (projectId !== this.sourceProjectId) return;

    // Update based on book or chapter
    if (draftApplyState.bookNum === 0 && draftApplyState.chapterNum === 0) {
      // Get the total number of failures
      const failed = this.importProgress.reduce(
        (sum, p) => sum + (p.failedChapters.some(c => c.chapterNum === 0) ? p.totalChapters : p.failedChapters.length),
        0
      );
      // Handle the final states
      if (draftApplyState.status === DraftApplyStatus.Successful) {
        // Check if there were any failures
        this.isImporting = false;
        const successful = this.importProgress.reduce((sum, p) => sum + p.completedChapters.length, 0);
        if (failed > 0 && successful > 0) {
          this.importError = this.i18n.translateStatic('draft_import_wizard.import_some_chapters_failed', {
            successful,
            failed
          });
        } else if (failed > 0) {
          this.importError = this.i18n.translateStatic('draft_import_wizard.import_all_chapters_failed', {
            failed
          });
        } else {
          this.importComplete = true;
        }
      } else if (draftApplyState.status === DraftApplyStatus.Failed) {
        // Clear all completed chapters
        this.importProgress.forEach(p => {
          p.completedChapters.length = 0;
        });
        this.isImporting = false;
        this.importError = draftApplyState.message;
        if (failed > 0 && (this.importError == null || this.importError.length === 0)) {
          this.importError = this.i18n.translateStatic('draft_import_wizard.import_all_chapters_failed', {
            failed
          });
        }
      }
    } else if (draftApplyState.bookNum > 0) {
      // Handle the in-progress states
      const progress: ImportProgress | undefined = this.importProgress.find(p => p.bookNum === draftApplyState.bookNum);
      if (progress != null) {
        if (draftApplyState.status === DraftApplyStatus.Failed) {
          const failedChapter = progress.failedChapters.find(c => c.chapterNum === draftApplyState.chapterNum);
          if (failedChapter != null && draftApplyState.message != null) {
            failedChapter.message = draftApplyState.message;
          } else {
            progress.failedChapters.push({ chapterNum: draftApplyState.chapterNum, message: draftApplyState.message });
          }
        } else if (
          draftApplyState.status === DraftApplyStatus.Successful &&
          !progress.completedChapters.includes(draftApplyState.chapterNum)
        ) {
          progress.completedChapters.push(draftApplyState.chapterNum);
        } else if (draftApplyState.status === DraftApplyStatus.InProgress && draftApplyState.totalChapters > 0) {
          progress.totalChapters = draftApplyState.totalChapters;
        }
      }
    }
  }

  clearImport(): void {
    this.resetImportState();
    this.stepper?.previous();
  }

  retryImport(): void {
    this.resetImportState();
    void this.startImport();
  }

  async selectSync(): Promise<void> {
    this.skipSync = false;
    await this.performSync();
  }

  selectSkipSync(): void {
    this.skipSync = true;
    this.stepper?.next();
  }

  private async performSync(): Promise<void> {
    if (this.targetProjectId == null) return;

    this.syncError = undefined;

    try {
      this.stepper?.next();
      await this.projectService.onlineSync(this.targetProjectId);
      this.isSyncing = true;
    } catch (error) {
      if (error instanceof CommandError && error.code === CommandErrorCode.NotFound) {
        this.syncError = this.i18n.translateStatic('draft_import_wizard.project_deleted');
        // Reload the projects
        void this.loadProjects();
      } else {
        this.syncError = error instanceof Error ? error.message : 'Sync failed';
      }
      this.isSyncing = false;
    }
  }

  retrySync(): void {
    this.syncError = undefined;
    void this.performSync();
  }

  close(): void {
    this.dialogRef.close(this.importComplete);
  }

  cancel(): void {
    this.dialogRef.close(false);
  }

  getFailedChapters(progress: ImportProgress): string {
    if (!progress.failedChapters.some(f => f.chapterNum === 0)) {
      // A subset of chapters failed. Display the failure message next to each chapter, if present.
      return progress.failedChapters
        .filter(f => f.chapterNum !== 0)
        .map(f => (f.message ? `${f.chapterNum} (${f.message})` : f.chapterNum))
        .join(', ');
    } else if (progress.totalChapters > 1) {
      // All chapters failed, so display as a range, with any failure messages
      return (
        `1-${progress.totalChapters}. ` +
        progress.failedChapters
          .filter(f => f.chapterNum === 0 && f.message != null)
          .map(f => f.message)
          .join(', ')
      ).trim();
    } else {
      // The only chapter in the book failed, so display that chapter number with any failure messages
      return (
        `${progress.totalChapters}. ` +
        progress.failedChapters
          .filter(f => f.chapterNum === 0 && f.message != null)
          .map(f => f.message)
          .join(', ')
      ).trim();
    }
  }

  private resetImportState(): void {
    this.isImporting = false;
    this.importProgress = [];
    this.importError = undefined;
    this.importComplete = false;
    this.importStepTriggered = false;
    this.selectedBooksWithLowConfidence = 0;
  }
}
