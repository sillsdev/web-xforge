import { AsyncPipe, NgClass } from '@angular/common';
import { AfterViewInit, Component, DestroyRef, EventEmitter, Input, OnChanges, Output, ViewChild } from '@angular/core';
import { MatOption } from '@angular/material/autocomplete';
import { MatButton } from '@angular/material/button';
import { MatFormField } from '@angular/material/form-field';
import { MatIcon } from '@angular/material/icon';
import { MatProgressBar } from '@angular/material/progress-bar';
import { MatSelect, MatSelectChange, MatSelectTrigger } from '@angular/material/select';
import { MatTooltip } from '@angular/material/tooltip';
import { Router } from '@angular/router';
import { TranslocoModule } from '@ngneat/transloco';
import { Canon } from '@sillsdev/scripture';
import { TranslocoMarkupModule } from 'ngx-transloco-markup';
import { Delta } from 'quill';
import { SFProjectProfile } from 'realtime-server/lib/esm/scriptureforge/models/sf-project';
import { DeltaOperation } from 'rich-text';
import {
  asyncScheduler,
  BehaviorSubject,
  combineLatest,
  distinctUntilChanged,
  EMPTY,
  filter,
  from,
  map,
  merge,
  Observable,
  observeOn,
  of,
  startWith,
  Subscription,
  switchMap,
  take,
  tap,
  throttleTime
} from 'rxjs';
import { ActivatedProjectService } from 'xforge-common/activated-project.service';
import { CommandError, CommandErrorCode, isNetworkError } from 'xforge-common/command.service';
import { DialogService } from 'xforge-common/dialog.service';
import { ErrorReportingService } from 'xforge-common/error-reporting.service';
import { I18nService } from 'xforge-common/i18n.service';
import { Locale } from 'xforge-common/models/i18n-locale';
import { NoticeService } from 'xforge-common/notice.service';
import { OnlineStatusService } from 'xforge-common/online-status.service';
import { filterNullish, quietTakeUntilDestroyed } from 'xforge-common/util/rxjs-util';
import { isString } from '../../../../type-utils';
import { TextDocId } from '../../../core/models/text-doc';
import { Revision } from '../../../core/paratext.service';
import { ProjectNotificationService } from '../../../core/project-notification.service';
import { SFProjectService } from '../../../core/sf-project.service';
import { TextDocService } from '../../../core/text-doc.service';
import { BuildDto } from '../../../machine-api/build-dto';
import { BuildStates } from '../../../machine-api/build-states';
import { NoticeComponent } from '../../../shared/notice/notice.component';
import { TextComponent } from '../../../shared/text/text.component';
import { DisplayConfidenceComponent } from '../../draft-generation/build-confidences/display-confidence.component';
import { DraftGenerationService } from '../../draft-generation/draft-generation.service';
import { DraftHandlingService } from '../../draft-generation/draft-handling.service';
import {
  DraftApplyState,
  DraftApplyStatus
} from '../../draft-generation/draft-import-wizard/draft-import-wizard.component';
import { DraftNotificationService } from '../../draft-generation/draft-notification.service';
import { DraftOptionsService } from '../../draft-generation/draft-options.service';
import { DraftPreviewBooksComponent } from '../../draft-generation/draft-preview-books/draft-preview-books.component';
import { hasLowConfidence } from '../../draft-generation/draft-utils';
import { DraftingEngineService } from '../../draft-generation/drafting-engine/drafting-engine.service';
import { HistoryRevisionFormatPipe } from '../editor-history/history-chooser/history-revision-format.pipe';

type DraftCheckState = 'draft-unknown' | 'draft-present' | 'draft-empty' | 'draft-applying';

@Component({
  selector: 'app-editor-draft',
  templateUrl: './editor-draft.component.html',
  styleUrls: ['./editor-draft.component.scss'],
  imports: [
    TranslocoModule,
    TranslocoMarkupModule,
    MatProgressBar,
    NoticeComponent,
    DisplayConfidenceComponent,
    DraftPreviewBooksComponent,
    MatFormField,
    MatSelect,
    MatSelectTrigger,
    MatOption,
    MatButton,
    MatIcon,
    MatTooltip,
    TextComponent,
    NgClass,
    AsyncPipe,
    HistoryRevisionFormatPipe
  ]
})
export class EditorDraftComponent implements AfterViewInit, OnChanges {
  @Input() projectId?: string;
  @Input() bookNum?: number;
  @Input() chapter?: number;
  @Input() isRightToLeft!: boolean;
  @Input() fontSize?: string;
  @Input() timestamp?: Date;

  @Output() applyInProgress: EventEmitter<boolean> = new EventEmitter();

  @ViewChild(TextComponent) draftText!: TextComponent;

  inputChanged$ = new BehaviorSubject<TextDocId | undefined>(this.textDocId);
  selectedRevision: Revision | undefined;
  generateDraftUrl?: string;
  targetProject?: SFProjectProfile;
  textDocId?: TextDocId;
  canSelectDraft = false;
  isDraftApplied = false;
  userAppliedDraft = false;

  private _draftCheckState: DraftCheckState = 'draft-unknown';
  private selectedRevisionSubject = new BehaviorSubject<Revision | undefined>(undefined);
  private selectedRevision$ = this.selectedRevisionSubject.asObservable();

  private _draftRevisions: Revision[] = [];

  // 'asyncScheduler' prevents ExpressionChangedAfterItHasBeenCheckedError
  private loading$ = new BehaviorSubject<boolean>(false);
  isLoading$: Observable<boolean> = this.loading$.pipe(observeOn(asyncScheduler));

  isSelectDisabled$: Observable<boolean> = combineLatest([
    this.isLoading$,
    this.onlineStatusService.onlineStatus$
  ]).pipe(map(([isLoading, isOnline]) => isLoading || !isOnline));

  isFormattingSupportedForLatest$: Observable<boolean> = this.activatedProjectService.projectId$.pipe(
    filterNullish(),
    switchMap(projectId => this.draftGenerationService.getLastCompletedBuild(projectId)),
    map(build => this.draftOptionsService.areFormattingOptionsSupportedForBuild(build))
  );

  locale$: Observable<Locale> = this.i18n.locale$;

  private draftDelta?: Delta;
  private targetDelta?: Delta;
  private builds: BuildDto[] = [];

  constructor(
    private readonly activatedProjectService: ActivatedProjectService,
    private readonly destroyRef: DestroyRef,
    private readonly dialogService: DialogService,
    private readonly draftGenerationService: DraftGenerationService,
    private readonly draftHandlingService: DraftHandlingService,
    private readonly draftNotificationService: DraftNotificationService,
    private readonly draftOptionsService: DraftOptionsService,
    protected readonly draftingEngines: DraftingEngineService,
    private readonly errorReportingService: ErrorReportingService,
    private readonly i18n: I18nService,
    private readonly projectService: SFProjectService,
    readonly onlineStatusService: OnlineStatusService,
    private readonly noticeService: NoticeService,
    private readonly router: Router,
    private readonly textDocService: TextDocService,
    projectNotificationService: ProjectNotificationService
  ) {
    // When build notifications are received, reload the build history
    this.activatedProjectService.projectId$
      .pipe(
        filterNullish(),
        take(1),
        switchMap(projectId => projectNotificationService.buildProgress$(projectId).pipe(map(() => projectId))),
        quietTakeUntilDestroyed(this.destroyRef)
      )
      .subscribe(projectId => this.refreshBuildHistory(projectId));
  }

  get draftCheckState(): DraftCheckState {
    return this._draftCheckState;
  }

  set draftCheckState(value: DraftCheckState) {
    this.applyInProgress.emit(value === 'draft-applying');
    this._draftCheckState = value;
  }

  get bookId(): string {
    return this.bookNum !== undefined ? Canon.bookNumberToId(this.bookNum) : '';
  }

  get canApplyDraft(): boolean {
    if (!this.hasDraftToApply) {
      return false;
    }
    return this.draftHandlingService.canApplyDraft(
      this.targetProject!,
      this.bookNum!,
      this.chapter!,
      this.draftDelta!.ops
    );
  }

  get canConfigureFormatting(): boolean {
    return this.doesLatestCompletedHaveDraft && this.isSelectedDraftLatest && this.isLatestBuildCompleted;
  }

  get doesLatestCompletedHaveDraft(): boolean {
    return this.projectService.hasDraft(this.targetProject, this.bookNum, this.chapter, true);
  }

  get hasDraftToApply(): boolean {
    return this.targetProject != null && this.bookNum != null && this.chapter != null && this.draftDelta?.ops != null;
  }

  get hasLowConfidence(): boolean {
    return hasLowConfidence(this.selectedRevisionBuild, this.bookId);
  }

  /** The most recent completed build that finished no later than the selected draft revision. */
  protected get selectedRevisionBuild(): BuildDto | undefined {
    if (this.selectedRevision == null) {
      return undefined;
    }

    const revisionTime = new Date(this.selectedRevision.timestamp).getTime();
    return this.builds.reduce<BuildDto | undefined>((latest, current) => {
      const finished = current.additionalInfo?.dateFinished;
      if (finished == null || current.state !== BuildStates.Completed) {
        return latest;
      }

      const currentTime = new Date(finished).getTime();

      if (currentTime > revisionTime) {
        return latest;
      }

      if (latest == null) {
        return current;
      }

      const latestTime = new Date(latest.additionalInfo!.dateFinished!).getTime();

      return currentTime > latestTime ? current : latest;
    }, undefined);
  }

  get isLatestBuildCompleted(): boolean {
    return this.builds.length === 0 ? false : this.builds[this.builds.length - 1].state === BuildStates.Completed;
  }

  get isSelectedDraftLatest(): boolean {
    return this.selectedRevision?.timestamp === this._draftRevisions[0].timestamp;
  }

  set draftRevisions(value: Revision[]) {
    this._draftRevisions = value;
  }

  get draftRevisions(): Revision[] {
    return this._draftRevisions;
  }

  ngOnChanges(): void {
    if (this.projectId == null || this.bookNum == null || this.chapter == null) {
      throw new Error('projectId, bookNum, or chapter is null');
    }

    const textDocId = new TextDocId(this.projectId, this.bookNum, this.chapter, 'target');
    if (this.textDocId != null && textDocId.toString() !== this.textDocId.toString()) {
      // Clear the previously viewed chapter's draft immediately, so it cannot be applied to this chapter while this
      // chapter's own draft is still loading
      this.draftDelta = undefined;
      this.targetDelta = undefined;
    }
    this.textDocId = textDocId;
    this.inputChanged$.next(this.textDocId);
  }

  ngAfterViewInit(): void {
    this.generateDraftUrl = `/projects/${this.projectId}/draft-generation`;
    this.populateDraftTextInit();
  }

  onSelectionChanged(e: MatSelectChange): void {
    this.selectedRevision = e.value;
    this.selectedRevisionSubject.next(this.selectedRevision);
  }

  populateDraftTextInit(): void {
    combineLatest([
      this.onlineStatusService.onlineStatus$,
      this.draftGenerationService.pollBuildProgress(this.textDocId!.projectId),
      this.inputChanged$.pipe(filterNullish()),
      this.draftText.editorCreated
    ])
      .pipe(
        quietTakeUntilDestroyed(this.destroyRef),
        filter(([isOnline, build]) => isOnline && build != null && build.state !== BuildStates.Finishing),
        tap(() => this.setInitialState()),
        switchMap(([, , textDocId]) =>
          merge(
            this.draftGenerationService
              .getGeneratedDraftHistory(textDocId.projectId, textDocId.bookNum, textDocId.chapterNum)
              .pipe(
                map(revisions => {
                  if (revisions != null && revisions.length > 0) {
                    // Sort revisions by timestamp descending
                    this.draftRevisions = [...revisions].sort((a, b) => {
                      return new Date(b.timestamp).getTime() - new Date(a.timestamp).getTime();
                    });
                    const date = this.timestamp ?? new Date();
                    // Don't emit this.selectedRevision$, as the merge will handle this
                    this.selectedRevision = this.findClosestRevision(date, this.draftRevisions);
                    return { textDocId, timestamp: this.selectedRevision?.timestamp };
                  } else {
                    this.selectedRevision = undefined;
                    return { textDocId };
                  }
                })
              ),
            this.selectedRevision$.pipe(
              filter((rev): rev is { timestamp: string } => rev != null),
              map(revision => ({ textDocId, timestamp: revision.timestamp }))
            )
          )
        ),
        switchMap(({ textDocId, timestamp }) => {
          if (timestamp == null) {
            // Unable to find a draft to display
            this.draftCheckState = 'draft-empty';
            return EMPTY;
          }

          // Respond to project changes
          return this.activatedProjectService.changes$.pipe(
            filterNullish(),
            distinctUntilChanged(),
            map(() => ({ textDocId, timestamp }))
          );
        }),
        switchMap(({ textDocId, timestamp }) =>
          this.getTargetOps().pipe(map(targetOps => ({ targetOps, textDocId, timestamp })))
        )
      )
      .subscribe(async ({ targetOps, textDocId, timestamp }) => {
        const draftOps: DeltaOperation[] = await this.getChapterDraftOps(textDocId, timestamp);
        // The user may have navigated to another chapter while this draft was being fetched, in which case the result
        // must not be kept as the current chapter's draft. The current chapter's own fetch is either in flight or
        // complete, so nothing is lost by discarding this one.
        if (this.textDocId == null || textDocId.toString() !== this.textDocId.toString()) {
          return;
        }
        // Look for verses that contain text. If these are present, this is a non-empty draft
        if (!this.draftHandlingService.opsHaveContent(draftOps)) {
          // If there are previous draft revisions, we should still show the selector to choose them
          this.canSelectDraft = this._draftRevisions.length > 1;

          // Clear the ops used to calculate whether the draft can be applied
          this.draftDelta = undefined;
          this.targetDelta = undefined;

          // No generated verse segments were found, return an empty draft
          this.draftCheckState = 'draft-empty';
          return;
        }
        this.draftCheckState = 'draft-present';
        this.canSelectDraft = true;
        this.draftDelta = new Delta(draftOps);
        this.targetDelta = new Delta(targetOps);

        // Set the draft editor with the pre-translation segments
        this.draftText.setContents(this.draftDelta, 'api');
        this.draftText.applyEditorStyles();

        this.isDraftApplied =
          this.targetProject?.texts.find(t => t.bookNum === this.bookNum)?.chapters.find(c => c.number === this.chapter)
            ?.draftApplied ?? false;
      });

    // The build history covers the whole project, so it loads once per project and whenever the app comes back online.
    // Any drafted chapter can need it, not just those in the latest build, because older draft revisions show the low
    // confidence warning from the build that produced them.
    combineLatest([
      this.onlineStatusService.onlineStatus$.pipe(distinctUntilChanged()),
      this.activatedProjectService.projectDoc$.pipe(filterNullish())
    ])
      .pipe(
        quietTakeUntilDestroyed(this.destroyRef),
        tap(([_, projectDoc]) => {
          this.targetProject = projectDoc.data;
        }),
        filter(([isOnline, projectDoc]) => isOnline && this.projectService.hasDraft(projectDoc.data))
      )
      .subscribe(([_, projectDoc]) => this.refreshBuildHistory(projectDoc.id));
  }

  navigateToFormatting(): void {
    void this.router.navigateByUrl(
      `/projects/${this.projectId}/draft-generation/format/${this.bookId}/${this.chapter}`
    );
  }

  async applyDraft(): Promise<void> {
    if (this.draftDelta == null || this.textDocId == null || this.selectedRevision == null) {
      throw new Error('No draft to apply.');
    }

    // Warn before overwriting existing text
    if (this.hasContent(this.targetDelta?.ops)) {
      const proceed: boolean = await this.dialogService.confirm('editor_draft_tab.overwrite', 'editor_draft_tab.yes');
      if (!proceed) {
        return;
      }
    }

    // Immediately update the UI when the draft is applied (disable the button) rather than waiting on the network
    const previousState: typeof this.draftCheckState = this.draftCheckState;
    this.draftCheckState = 'draft-applying';

    // Listen for progress until the draft has been applied
    const projectId: string = this.textDocId.projectId;
    const scriptureRange: string = Canon.bookNumberToId(this.textDocId.bookNum) + ' ' + this.textDocId.chapterNum;
    const draftApplyProgress: Subscription = this.draftNotificationService
      .draftApplyProgress$(projectId)
      .pipe(quietTakeUntilDestroyed(this.destroyRef))
      .subscribe(draftApplyState => this.updateDraftApplyState(projectId, draftApplyState));

    try {
      await this.draftNotificationService.whenListening(projectId);
      await this.projectService.onlineApplyPreTranslationToProject(
        this.textDocId.projectId,
        scriptureRange,
        this.textDocId.projectId,
        new Date(this.selectedRevision.timestamp)
      );
    } catch (err) {
      draftApplyProgress.unsubscribe();
      if (err instanceof CommandError && err.code === CommandErrorCode.Forbidden) {
        this.noticeService.showError(this.i18n.translateStatic('editor_draft_tab.permission_error'));
      } else {
        this.noticeService.showError(this.i18n.translateStatic('editor_draft_tab.error_applying_draft'));
        if (!isNetworkError(err)) {
          this.errorReportingService.silentError(
            'Error applying a draft to a chapter',
            ErrorReportingService.normalizeError(err)
          );
        }
      }
    } finally {
      this.draftCheckState = previousState;
    }
  }

  /**
   * Handler for SignalR notifications when applying a draft.
   *
   * @param projectId The project identifier.
   * @param draftApplyState The draft apply state from the backend.
   */
  updateDraftApplyState(projectId: string, draftApplyState: DraftApplyState): void {
    if (projectId !== this.textDocId?.projectId) return;
    if (
      (draftApplyState.status === DraftApplyStatus.Failed || draftApplyState.status === DraftApplyStatus.Successful) &&
      draftApplyState.bookNum === 0 &&
      draftApplyState.chapterNum === 0
    ) {
      this.draftCheckState = 'draft-present';
      this.isDraftApplied = draftApplyState.status === DraftApplyStatus.Successful;
      this.userAppliedDraft = this.isDraftApplied;
      void this.textDocService.notifyChanges(this.textDocId);
    } else {
      // Ensure that the UI reflects that a draft is being applied
      this.draftCheckState = 'draft-applying';
    }
  }

  private refreshBuildHistory(projectId: string): void {
    this.draftGenerationService
      .getBuildHistory(projectId)
      .pipe(quietTakeUntilDestroyed(this.destroyRef), take(1))
      .subscribe((builds: BuildDto[] | undefined) => (this.builds = builds ?? []));
  }

  private setInitialState(): void {
    this.draftCheckState = 'draft-unknown';
    this.canSelectDraft = false;
    this.isDraftApplied = false;
    this.userAppliedDraft = false;
  }

  private findClosestRevision(date: Date, revisions: Revision[]): Revision | undefined {
    const targetTime: number = date.getTime();

    let closestLater: Revision | undefined;
    let closestEarlier: Revision | undefined;

    // The revisions are sorted in descending order
    for (const rev of revisions) {
      const revTime = new Date(rev.timestamp).getTime();
      if (revTime > targetTime) {
        closestLater = rev;
      } else {
        closestEarlier = rev;
        break;
      }
    }

    return closestEarlier ?? closestLater;
  }

  private hasContent(delta?: DeltaOperation[]): boolean {
    const hasContent = delta?.some(op => {
      if (op.insert == null || op.attributes?.segment == null) {
        return false;
      }

      const isInsertBlank =
        (isString(op.insert) && op.insert.trim().length === 0) || (!isString(op.insert) && op.insert.blank === true);
      return !isInsertBlank;
    });

    return hasContent ?? false;
  }

  protected getLocalizedBookChapter(): string {
    if (this.bookNum == null || this.chapter == null) {
      return '';
    }

    return this.i18n.localizeBookChapter(this.bookNum, this.chapter);
  }

  protected getLocalizedBook(): string {
    if (this.bookNum == null) {
      return '';
    }

    return this.i18n.localizeBook(this.bookNum);
  }

  private getTargetOps(): Observable<DeltaOperation[]> {
    return from(this.projectService.getText(this.textDocId!)).pipe(
      switchMap(textDoc => {
        if (textDoc.isLoaded)
          return textDoc.changes$.pipe(
            startWith(undefined),
            throttleTime(2000, asyncScheduler, { leading: true, trailing: true }),
            map(() => textDoc.data?.ops),
            filterNullish()
          );
        else return of([] as DeltaOperation[]);
      })
    );
  }

  private async getChapterDraftOps(textDocId: TextDocId, timestamp: string): Promise<DeltaOperation[]> {
    const chapterNum: string = textDocId.chapterNum.toString();
    const timestampAsDate = new Date(timestamp);

    const chapterDrafts: Map<string, DeltaOperation[]> = await this.draftHandlingService.getBookDraft(textDocId, {
      timestamp: timestampAsDate
    });
    return chapterDrafts.get(chapterNum) ?? [];
  }
}
