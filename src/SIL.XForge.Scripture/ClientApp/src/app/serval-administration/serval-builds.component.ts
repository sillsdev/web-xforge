import { AsyncPipe, NgTemplateOutlet } from '@angular/common';
import { Component, DestroyRef, OnInit } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { FormControl, ReactiveFormsModule } from '@angular/forms';
import { MatButton, MatIconButton } from '@angular/material/button';
import { MatCard, MatCardContent, MatCardHeader, MatCardTitle, MatCardTitleGroup } from '@angular/material/card';
import { provideNativeDateAdapter } from '@angular/material/core';
import { MatFormFieldModule } from '@angular/material/form-field';
import { MatIcon } from '@angular/material/icon';
import { MatInputModule } from '@angular/material/input';
import { MatMenu, MatMenuItem, MatMenuTrigger } from '@angular/material/menu';
import { MatSlideToggle } from '@angular/material/slide-toggle';
import {
  MatCell,
  MatCellDef,
  MatColumnDef,
  MatHeaderCell,
  MatHeaderCellDef,
  MatHeaderRow,
  MatHeaderRowDef,
  MatRow,
  MatRowDef,
  MatTable
} from '@angular/material/table';
import { MatTooltip } from '@angular/material/tooltip';
import { ActivatedRoute, Router } from '@angular/router';
import { TranslocoModule } from '@ngneat/transloco';
import { Canon } from '@sillsdev/scripture';
import { DraftingEngine } from 'realtime-server/lib/esm/scriptureforge/models/translate-config';
import {
  BehaviorSubject,
  catchError,
  combineLatest,
  distinctUntilChanged,
  firstValueFrom,
  from,
  map,
  Observable,
  of,
  ReplaySubject,
  shareReplay,
  startWith,
  switchMap,
  take
} from 'rxjs';
import { CopyComponent } from 'xforge-common/copy/copy.component';
import { DataLoadingComponent } from 'xforge-common/data-loading-component';
import { DialogService } from 'xforge-common/dialog.service';
import { I18nService } from 'xforge-common/i18n.service';
import { UserDoc } from 'xforge-common/models/user-doc';
import { NoticeService } from 'xforge-common/notice.service';
import { OnlineStatusService } from 'xforge-common/online-status.service';
import { OwnerComponent } from 'xforge-common/owner/owner.component';
import { UserService } from 'xforge-common/user.service';
import { isPopulatedString, isString, notNull } from '../../type-utils';
import { SFProjectProfileDoc } from '../core/models/sf-project-profile-doc';
import { InfoComponent } from '../shared/info/info.component';
import { NoticeComponent } from '../shared/notice/notice.component';
import { ChapterSet, trainingSourceRangesWithTargetDetail } from '../shared/scripture-range';
import { formatScriptureRangeTokensCompact } from '../shared/scripture-range-display';
import { areDateRangesEqual } from '../shared/utils';
import {
  BookConfidence,
  ChapterConfidence,
  VerseConfidence
} from '../translate/draft-generation/build-confidences/build-confidences';
import { DisplayConfidenceComponent } from '../translate/draft-generation/build-confidences/display-confidence.component';
import { DraftGenerationService } from '../translate/draft-generation/draft-generation.service';
import { hasLowConfidence } from '../translate/draft-generation/draft-utils';
import {
  buildDeveloperOptionNames,
  buildDraftingEngine,
  buildShortEnglishName
} from '../translate/draft-generation/drafting-engine/drafting-engine';
import { BuildConfidencesExportService } from './build-confidences-export.service';
import { DateRangePickerComponent, NormalizedDateRange } from './date-range-picker.component';
import { DraftJobsExportService, SpreadsheetRow } from './draft-jobs-export.service';
import { JobDetailsDialogComponent } from './job-details-dialog.component';
import { SearchRecordsComponent } from './search-records.component';
import { ServalAdminParams } from './serval-administration.component';
import { ServalAdministrationService } from './serval-administration.service';
import { ServalBuildProblemsDialog, ServalBuildProblemsDialogSection } from './serval-build-problems-dialog.component';
import {
  BookAndChapters,
  buildProjectDisplayName,
  BuildReportProblem,
  BuildReportProblemSeverity,
  BuildReportProblemSource,
  DraftGenerationBuildStatus,
  Phase,
  ProjectBooks,
  ServalBuildReportDto,
  toProjectBooks
} from './serval-build-report';
import { buildSummary } from './serval-builds-statistics';
import { TransformWithPipe } from './transform.pipe';

/** Represents a row of Serval build data in the builds table. */
export interface ServalBuildRow {
  report: ServalBuildReportDto;
  trainingBooks: ProjectBooks[];
  translationBooks: ProjectBooks[];
  projectNameDisplay?: string;
  durationMs?: number;
  projectServalAdminUrl?: string;
  /** The engine the build's draft was generated with. Absent if there is no Serval build yet, or it was not reported. */
  draftingEngine?: DraftingEngine;
  /** The engine's short English name, with any developer options the build was made with. */
  draftingEngineName?: string;
  /** The developer options the build was made with, such as "fast" for fast training. */
  developerOptions?: string[];
  /** True if the build is not associable with any SF project currently in the database. */
  projectDeleted: boolean;
}

/** Pertinent information about the requester of a Serval build. */
export interface RequesterInfo {
  name?: string;
  displayName?: string;
  email?: string;
}

/** Aggregated statistics for the currently visible Serval build rows. */
export interface ServalBuildSummary {
  totalBuilds: number;
  totalProjects: number;
  buildsPerProject?: number;
  averageInterBuildTimeMs?: number;
  totalRequesters: number;
  averageRequestersPerProject?: number;
  faultedBuilds: number;
  averageTrainingBooksPerBuild?: number;
  averageTranslationBooksPerBuild?: number;
  totalUniqueTrainingBooks: number;
  totalTrainingBooks: number;
  totalUniqueTranslationBooks: number;
  totalTranslationBooks: number;
  completedBuilds: number;
  inProgressBuilds: number;
  buildsWithProblems: number;
  /** Builds which were excluded from statistics because they were not associable with a project. */
  unconsideredBuilds: number;
  meanDurationMs?: number;
  maxDurationMs?: number;
  /** Percentage of time that successful builds spent in SF rather than in Serval. */
  percentTimeOnSF?: number;
  /**
   * Number of builds that we had SF event metrics for, but we did not have Serval information for.
   * This assumes that every build with events will have a StartPreTranslationBuildAsync event.
   */
  buildsServalDidNotKnowAbout: number;
  /** Number of builds that we had Serval information for, but we did not have any SF event metrics for. */
  buildsSfDidNotKnowAbout: number;
}

/** Presentation details for a summary item displayed above the builds table. */
interface SummaryDisplayItem {
  label: string;
  explanation?: string;
  value: string;
  /** Preference to show this item without clicking to expand the view. */
  prominence: 'top' | 'hidden';
}

/** View model for one project and its books, shown in Input card lists. */
export interface BuildInputItem {
  sfProjectId: string;
  projectLink: string;
  projectName?: string;
  shortName?: string;
  booksDisplay: string;
}

/**
 * Displays Serval builds in the Serval Administration area.
 */
@Component({
  selector: 'app-serval-builds',
  templateUrl: './serval-builds.component.html',
  styleUrls: ['./serval-builds.component.scss'],
  providers: [provideNativeDateAdapter()],
  imports: [
    AsyncPipe,
    NgTemplateOutlet,
    TransformWithPipe,
    MatButton,
    MatIconButton,
    MatIcon,
    MatMenu,
    MatMenuItem,
    MatMenuTrigger,
    MatTable,
    MatHeaderRow,
    MatHeaderRowDef,
    MatRow,
    MatRowDef,
    MatColumnDef,
    MatHeaderCell,
    MatHeaderCellDef,
    MatCell,
    MatCellDef,
    MatTooltip,
    DateRangePickerComponent,
    OwnerComponent,
    InfoComponent,
    MatCard,
    MatCardTitle,
    MatCardHeader,
    MatCardContent,
    MatCardTitleGroup,
    NoticeComponent,
    CopyComponent,
    MatSlideToggle,
    TranslocoModule,
    DisplayConfidenceComponent,
    MatFormFieldModule,
    MatInputModule,
    ReactiveFormsModule,
    SearchRecordsComponent
  ]
})
export class ServalBuildsComponent extends DataLoadingComponent implements OnInit {
  /** Max problems to preview in problems card. */
  public readonly problemPreviewLimit: number = 8;
  useUnspecifiedDateRange$: ReplaySubject<boolean> = new ReplaySubject<boolean>();
  protected currentProjectFilter?: string;
  /** Display name of the project that builds are filtered to, loaded from the project doc. */
  protected filteredProjectName?: string;

  /** Help template access static methods. */
  protected ServalBuildsComponent = ServalBuildsComponent;
  protected DraftGenerationBuildStatus = DraftGenerationBuildStatus;
  protected columnsToDisplay: string[] = [
    'status',
    'project',
    'training',
    'source',
    'language',
    'draftingEngine',
    'requested',
    'expand'
  ];
  /** Tracks which rows are currently expanded (by Serval build ID). */
  private expandedRows: Set<string> = new Set();
  /** Data rows, excluding those that might be filtered out by the includeDeleted toggle. */
  protected rows: ServalBuildRow[] = [];
  /** Summary statistics for the currently displayed Serval builds. */
  private summaryStats: ServalBuildSummary | undefined;
  /** Display-ready summary values shown above the table. */
  protected summaryDisplayItems: SummaryDisplayItem[] = [];
  /** Include Serval builds that we are not able to associate with any project in the SF DB. Maybe the project existed
   * and was deleted. Maybe another SF installation has that project and requested a Serval build. */
  protected includeDeleted: boolean = false;
  protected summaryIsExpanded: boolean = false;
  /** Data rows, including those that are filtered out by the includeDeleted toggle. */
  private allRows: ServalBuildRow[] = [];
  protected readonly searchControl: FormControl<string> = new FormControl('', { nonNullable: true });
  /** The URL parameter. */
  private currentSearchQueryParam: string | null = null;
  private readonly dateRange$ = new BehaviorSubject<NormalizedDateRange | undefined>(undefined);
  private readonly requesterIdentityCache: Map<string, Observable<RequesterInfo>> = new Map();
  /** Sequence ID of searching records. Later initiated searches have higher IDs. */
  private searchId: number = 0;

  constructor(
    noticeService: NoticeService,
    private readonly buildConfidencesExportService: BuildConfidencesExportService,
    private readonly draftGenerationService: DraftGenerationService,
    private readonly dialogService: DialogService,
    private readonly onlineStatusService: OnlineStatusService,
    private readonly i18n: I18nService,
    private readonly exportService: DraftJobsExportService,
    private readonly userService: UserService,
    private readonly destroyRef: DestroyRef,
    private readonly route: ActivatedRoute,
    private readonly router: Router,
    private readonly servalAdministrationService: ServalAdministrationService
  ) {
    super(noticeService, 'ServalBuildsComponent');

    this.searchControl.valueChanges.pipe(takeUntilDestroyed(this.destroyRef)).subscribe((searchTerm: string) => {
      this.updateUrlSearchQueryParam(searchTerm);
      this.applyFiltersAndStats();
    });
  }

  protected get isOnline(): boolean {
    return this.onlineStatusService.isOnline;
  }

  ngOnInit(): void {
    combineLatest([
      this.onlineStatusService.onlineStatus$,
      this.dateRange$.pipe(distinctUntilChanged(areDateRangesEqual)),
      // only take the first value since we don't want the search filter to trigger a new query
      this.useUnspecifiedDateRange$.pipe(take(1))
    ])
      .pipe(takeUntilDestroyed(this.destroyRef))
      .subscribe(([isOnline, range, noDateRange]) => {
        if (range != null || noDateRange) {
          this.loadingStarted();
          void this.loadBuilds(range, isOnline);
        }
      });

    this.route.queryParams
      .pipe(
        map(params => params as ServalAdminParams),
        distinctUntilChanged(),
        takeUntilDestroyed(this.destroyRef)
      )
      .subscribe(saParams => {
        const searchText: string | null = isString(saParams.q) ? saParams.q : null;
        this.currentSearchQueryParam = searchText;
        const searchTextValue: string = searchText ?? '';
        if (this.searchControl.value !== searchTextValue) {
          this.searchControl.setValue(searchTextValue, { emitEvent: false });
        }
        const projectFilter: string | undefined = isPopulatedString(saParams.projectId)
          ? saParams.projectId
          : undefined;
        if (projectFilter !== this.currentProjectFilter) {
          this.filteredProjectName = undefined;
          this.currentProjectFilter = projectFilter;
          if (projectFilter != null) void this.loadFilteredProjectName(projectFilter);
        }
        this.useUnspecifiedDateRange$.next(this.currentProjectFilter != null);
        this.applyFiltersAndStats();
      });
  }

  protected onDateRangeChange(range: NormalizedDateRange | undefined): void {
    this.dateRange$.next(range);
  }

  protected clearProjectFilter(): void {
    void this.router.navigate([], {
      relativeTo: this.route,
      queryParams: { projectId: null },
      queryParamsHandling: 'merge'
    });
  }

  protected clearSearch(): void {
    this.searchControl.setValue('');
  }

  /** Updating the URL with the search query allows searches to be bookmarked or shared by URL. */
  private updateUrlSearchQueryParam(query: string): void {
    const queryParam: string | null = isPopulatedString(query) ? query : null;
    if (this.currentSearchQueryParam === queryParam) return;
    this.currentSearchQueryParam = queryParam;
    void this.router.navigate([], {
      relativeTo: this.route,
      queryParams: { q: queryParam },
      queryParamsHandling: 'merge',
      replaceUrl: true
    });
  }

  /** Toggle whether a row is expanded. */
  protected toggleRowExpansion(row: ServalBuildRow): void {
    const id: string | undefined = row.report.build?.additionalInfo?.buildId ?? row.report.draftGenerationRequestId;
    if (id == null) return;
    if (this.expandedRows.has(id)) {
      this.expandedRows.delete(id);
    } else {
      this.expandedRows.add(id);
    }
  }

  /** Check if a row is currently expanded. */
  protected isRowExpanded(row: ServalBuildRow): boolean {
    const id: string | undefined = row.report.build?.additionalInfo?.buildId ?? row.report.draftGenerationRequestId;
    if (id == null) return false;
    return this.expandedRows.has(id);
  }

  protected exportCsv(rows: (BookConfidence | ChapterConfidence | VerseConfidence)[] | undefined = undefined): void {
    if (rows == null) {
      const { spreadsheetRows, dateRange, meanDurationMs, maxDurationMs } = this.createSpreadsheetData();
      this.exportService.exportCsv(spreadsheetRows, dateRange, meanDurationMs, maxDurationMs, 'serval_builds');
    } else {
      this.buildConfidencesExportService.exportCsv(rows, this.dateRange$.value);
    }
  }

  protected exportRsv(rows: (BookConfidence | ChapterConfidence | VerseConfidence)[] | undefined = undefined): void {
    if (rows == null) {
      const { spreadsheetRows, dateRange, meanDurationMs, maxDurationMs } = this.createSpreadsheetData();
      this.exportService.exportRsv(spreadsheetRows, dateRange, meanDurationMs, maxDurationMs, 'serval_builds');
    } else {
      this.buildConfidencesExportService.exportRsv(rows, this.dateRange$.value);
    }
  }

  protected exportTsv(rows: (BookConfidence | ChapterConfidence | VerseConfidence)[] | undefined = undefined): void {
    if (rows == null) {
      const { spreadsheetRows, dateRange, meanDurationMs, maxDurationMs } = this.createSpreadsheetData();
      this.exportService.exportTsv(spreadsheetRows, dateRange, meanDurationMs, maxDurationMs, 'serval_builds');
    } else {
      this.buildConfidencesExportService.exportTsv(rows, this.dateRange$.value);
    }
  }

  protected hasLowConfidence(row: ServalBuildRow | undefined, bookId: string | undefined = undefined): boolean {
    return hasLowConfidence(row?.report.build, bookId);
  }

  private createSpreadsheetData(): {
    spreadsheetRows: SpreadsheetRow[];
    dateRange: NormalizedDateRange | undefined;
    meanDurationMs: number;
    maxDurationMs: number;
  } {
    const dateRange: NormalizedDateRange | undefined = this.dateRange$.value;
    const spreadsheetRows: SpreadsheetRow[] = ServalBuildsComponent.createSpreadsheetRows(this.rows);
    const meanDurationMs: number = this.summaryStats?.meanDurationMs ?? 0;
    const maxDurationMs: number = this.summaryStats?.maxDurationMs ?? 0;
    return { spreadsheetRows, dateRange, meanDurationMs, maxDurationMs };
  }

  protected clearMLUrl(servalBuildId: string): string {
    return `https://app.sil.hosted.allegro.ai/projects?gq=${servalBuildId}&tab=tasks`;
  }

  protected openBuildDetails(row: ServalBuildRow): void {
    const buildId: string | undefined = row.report.build?.additionalInfo?.buildId;
    const sfProjectId: string | undefined = row.report.project?.sfProjectId;

    if (buildId == null || sfProjectId == null) {
      void this.noticeService.show(
        'Unable to show details. No Serval build ID or SF project ID was available for this Serval build'
      );
      return;
    }

    const durationText: string | undefined =
      row.durationMs != null ? this.formatDurationHours(row.durationMs) : undefined;
    const servalCreated: Date | undefined = row.report.timeline.servalCreated;
    const createdDisplay: string | undefined =
      servalCreated != null ? this.i18n.formatDate(servalCreated, { showTime: true, showTimeZone: true }) : undefined;

    const buildsCreatedSince: number = this.rows.filter(other => {
      if (other.report.project?.sfProjectId !== sfProjectId) return false;
      const otherCreated: Date | undefined = other.report.timeline.servalCreated;
      if (otherCreated == null || servalCreated == null) return false;
      return otherCreated > servalCreated;
    }).length;

    const dialogData = {
      buildId: buildId,
      projectId: sfProjectId,
      jobStatus: ServalBuildsComponent.formatStatusLabel(row.report.status),
      events: [],
      additionalEvents: [],
      eventBasedDuration: durationText,
      startTime: createdDisplay,
      clearmlUrl: this.clearMLUrl(buildId),
      buildsStartedSince: buildsCreatedSince,
      draftGenerationRequestId: row.report.draftGenerationRequestId
    };

    this.dialogService.openMatDialog(JobDetailsDialogComponent, {
      data: dialogData,
      width: '1000px',
      maxHeight: '80vh'
    });
  }

  protected statusIcon(status: DraftGenerationBuildStatus): string {
    switch (status) {
      case DraftGenerationBuildStatus.UserRequested:
      case DraftGenerationBuildStatus.SubmittedToServal:
      case DraftGenerationBuildStatus.Pending:
      case DraftGenerationBuildStatus.Active:
        return 'hourglass_top';
      case DraftGenerationBuildStatus.Completed:
        return 'done';
      case DraftGenerationBuildStatus.Faulted:
        return 'error';
      case DraftGenerationBuildStatus.Canceled:
        return 'cancel';
      default:
        return 'help';
    }
  }

  static formatStatusLabel(status: DraftGenerationBuildStatus): string {
    if (status === DraftGenerationBuildStatus.UserRequested) {
      return 'User requested';
    }
    if (status === DraftGenerationBuildStatus.SubmittedToServal) {
      return 'Submitted to Serval';
    }
    return status;
  }

  protected getBookId(bookConfidence: BookConfidence): string {
    return Canon.bookNumberToId(bookConfidence.bookNum);
  }

  /** Returns the requested phase of the build.  */
  protected getPhase(report: ServalBuildReportDto, stage: 'Train' | 'Inference'): Phase | undefined {
    return report.timeline.phases?.find((phase: Phase) => phase.stage === stage);
  }

  protected durationServalCreatedToFinish(report: ServalBuildReportDto): string {
    if (report.build == null) return '-';
    const servalCreated: Date | undefined = report.timeline.servalCreated;
    const servalFinish: Date | undefined = report.timeline.servalFinished;
    const durationMinutes: string | undefined = ServalBuildsComponent.durationMinutes(
      servalCreated,
      servalFinish
    )?.toFixed(0);
    if (durationMinutes == null) return '-';
    return `${durationMinutes} m`;
  }

  protected durationUserRequestToCompletionAcknowledged(report: ServalBuildReportDto): string {
    const userRequestTime: Date | undefined = report.timeline.sfUserRequested;
    const acknowledgedTime: Date | undefined = report.timeline.sfAcknowledgedCompletion;
    const durationMinutes: number | undefined = ServalBuildsComponent.durationMinutes(
      userRequestTime,
      acknowledgedTime
    );
    if (durationMinutes == null) return '-';
    const durationDisplay: string = durationMinutes.toFixed(0);
    return `${durationDisplay} m`;
  }

  /** Returns the range of rows across which to show the visual duration bar, in the Timing card. */
  protected getTimingBarRowRange(row: ServalBuildRow, bar: 'serval' | 'user'): string {
    const hasUserCancel: boolean = row.report.timeline.sfUserCancelled != null;
    const userRequestRowIndex: number = 1;
    const servalCreatedRowIndex: number = 3;
    const servalFinishRowIndex: number = 6;
    const acknowledgedRowIndex: number = hasUserCancel ? 8 : 7;
    const startRowIndex: number = bar === 'serval' ? servalCreatedRowIndex : userRequestRowIndex;
    const endRowIndex: number = bar === 'serval' ? servalFinishRowIndex : acknowledgedRowIndex;
    const endRowExclusive: number = endRowIndex + 1;
    return `${startRowIndex} / ${endRowExclusive}`;
  }

  protected durationPhaseTrain(report: ServalBuildReportDto): string {
    if (report.build == null) return '-';
    const phaseTrain: Phase | undefined = this.getPhase(report, 'Train');
    const phaseInference: Phase | undefined = this.getPhase(report, 'Inference');
    const durationMinutes: string | undefined = ServalBuildsComponent.durationMinutes(
      phaseTrain?.started,
      phaseInference?.started
    )?.toFixed(0);
    if (durationMinutes == null) return '-';
    return `${durationMinutes} m`;
  }

  protected durationPhaseInference(report: ServalBuildReportDto): string {
    if (report.build == null) return '-';
    const phaseInference: Phase | undefined = this.getPhase(report, 'Inference');
    const servalFinish: Date | undefined = report.timeline.servalFinished;
    const durationMinutes: string | undefined = ServalBuildsComponent.durationMinutes(
      phaseInference?.started,
      servalFinish
    )?.toFixed(0);
    if (durationMinutes == null) return '-';
    return `${durationMinutes} m`;
  }

  protected requesterName(requesterSFUserId: string | undefined): Observable<string | undefined> {
    return this.requesterIdentity(requesterSFUserId).pipe(map(identity => identity.name));
  }

  protected requesterDisplayName(requesterSFUserId: string | undefined): Observable<string | undefined> {
    return this.requesterIdentity(requesterSFUserId).pipe(map(identity => identity.displayName));
  }

  protected requesterEmailAddress(requesterSFUserId: string | undefined): Observable<string | undefined> {
    return this.requesterIdentity(requesterSFUserId).pipe(map(identity => identity.email));
  }

  private requesterIdentity(requesterSFUserId: string | undefined): Observable<RequesterInfo> {
    if (requesterSFUserId == null) {
      return of({});
    }

    const requesterKey: string = requesterSFUserId;
    const cached$: Observable<RequesterInfo> | undefined = this.requesterIdentityCache.get(requesterKey);
    if (cached$ != null) return cached$;

    // Cache the lookups so multiple rows don't need to request the same thing.
    const identity$: Observable<RequesterInfo> = from(this.userService.get(requesterSFUserId)).pipe(
      // This switchMap to changes$ lets us cache Observables with information that stays up-to-date.
      switchMap((userDoc: UserDoc) =>
        userDoc.changes$.pipe(
          startWith(undefined),
          map(() => {
            const name: string | undefined = userDoc.data?.name;
            const displayName: string | undefined = userDoc.data?.displayName;
            const email: string | undefined = userDoc.data?.email;
            return {
              name: name,
              displayName: displayName,
              email: email
            };
          })
        )
      ),
      shareReplay(1),
      catchError(() => of({}))
    );

    this.requesterIdentityCache.set(requesterKey, identity$);
    return identity$;
  }

  private async loadBuilds(range: NormalizedDateRange | undefined, isOnline: boolean): Promise<void> {
    try {
      if (!isOnline) {
        this.allRows = [];
        this.rows = [];
        this.summaryStats = undefined;
        this.summaryDisplayItems = [];
        return;
      }

      const reports: ServalBuildReportDto[] | undefined = await firstValueFrom(
        this.draftGenerationService.getBuildsSince(range?.start, this.currentProjectFilter ?? undefined)
      );

      const reportsInRange: ServalBuildReportDto[] = (reports ?? []).filter(
        (report: ServalBuildReportDto) => !this.didReportBeginOutOfDateRange(report, range)
      );
      this.allRows = this.buildRows(reportsInRange);
      this.applyFiltersAndStats();
    } finally {
      this.loadingFinished();
    }
  }

  /** Sets the display name of the project that builds are filtered to, from the project doc. */
  private async loadFilteredProjectName(projectId: string): Promise<void> {
    try {
      const projectDoc: SFProjectProfileDoc = await this.servalAdministrationService.get(projectId);
      this.filteredProjectName = buildProjectDisplayName(projectDoc.data?.shortName, projectDoc.data?.name, projectId);
    } catch (error) {
      // We can filter for a now-deleted project, so an error here is not unexpected and fully supported
      console.error('Error fetching project name:', error);
    }
  }

  private buildRows(reports: ServalBuildReportDto[]): ServalBuildRow[] {
    const rows: ServalBuildRow[] = reports.map((report: ServalBuildReportDto) => {
      const sfProjectId: string | undefined = report.project?.sfProjectId;
      const servalCreationDate: Date | undefined = report.timeline.servalCreated;
      const servalFinishDate: Date | undefined = report.timeline.servalFinished;
      if (report.timeline.requestTime == null) {
        console.error(
          'Row has no user request time or serval creation date. This should be impossible because build records are based either on Serval build data or on SF user request events.'
        );
      }
      // Use SF timestamps if available, with fallback to Serval timestamps
      const effectiveStart: Date | undefined = report.timeline.sfUserRequested ?? servalCreationDate;
      const effectiveEnd: Date | undefined = report.timeline.sfAcknowledgedCompletion ?? servalFinishDate;
      const durationMs: number | undefined = ServalBuildsComponent.calculateDurationMs(effectiveStart, effectiveEnd);
      const projectNameDisplay: string = buildProjectDisplayName(
        report.project?.shortName,
        report.project?.name,
        sfProjectId
      );
      const projectLink: string | undefined = ServalBuildsComponent.servalAdminProjectLinkFor(sfProjectId);
      // The target project's entry among the training ranges is not a source; fold it in as chapter detail.
      const trainingBooks: ProjectBooks[] = toProjectBooks(
        trainingSourceRangesWithTargetDetail(
          report.config.trainingScriptureRanges ?? [],
          r => r.sfProjectId,
          sfProjectId
        )
      );
      const translationBooks: ProjectBooks[] = toProjectBooks(report.config.translationScriptureRanges);
      const draftingEngine: DraftingEngine | undefined = buildDraftingEngine(report.build);

      return {
        report: report,
        trainingBooks: trainingBooks,
        translationBooks: translationBooks,
        projectNameDisplay: projectNameDisplay,
        durationMs: durationMs,
        projectServalAdminUrl: projectLink,
        draftingEngine: draftingEngine,
        draftingEngineName: buildShortEnglishName(report.build),
        developerOptions: buildDeveloperOptionNames(report.build),
        projectDeleted: sfProjectId == null
      };
    });
    return rows.sort((left: ServalBuildRow, right: ServalBuildRow) => {
      const leftTime: number | undefined = left.report.timeline.requestTime?.getTime();
      const rightTime: number | undefined = right.report.timeline.requestTime?.getTime();
      if (leftTime == null && rightTime == null) return 0;
      if (leftTime == null) return 1;
      if (rightTime == null) return -1;
      return rightTime - leftTime;
    });
  }

  protected onIncludeDeletedChange(includeDeleted: boolean): void {
    this.includeDeleted = includeDeleted;
    this.applyFiltersAndStats();
  }

  private applyFiltersAndStats(): void {
    const searchId: number = ++this.searchId;
    void this.applyFilteredRowsAndStats(searchId);
  }

  private async applyFilteredRowsAndStats(searchId: number): Promise<void> {
    const rows: ServalBuildRow[] = await this.filteredRows();
    if (searchId !== this.searchId) {
      // Discard preempted search.
      return;
    }

    this.rows = rows;
    this.updateSummaryStats();
  }

  private async filteredRows(): Promise<ServalBuildRow[]> {
    const rows: ServalBuildRow[] =
      this.includeDeleted === true
        ? [...this.allRows]
        : this.allRows.filter((row: ServalBuildRow) => !row.projectDeleted);

    const normalizedSearchTerm: string = this.normalizeSearchTerm(this.searchControl.value);
    if (!isPopulatedString(normalizedSearchTerm)) {
      return rows;
    }

    const matchedRows: ServalBuildRow[] = (
      await Promise.all(
        rows.map(async (row: ServalBuildRow) => {
          if (await this.matchesSearch(row, normalizedSearchTerm)) return row;
          return undefined;
        })
      )
    ).filter(notNull);
    return matchedRows;
  }

  /** Does a row match a search? */
  private async matchesSearch(row: ServalBuildRow, normalizedSearchTerm: string): Promise<boolean> {
    const data: string[] = await this.searchableData(row);
    return data.some((data: string) => data.includes(normalizedSearchTerm));
  }

  /** Returns the tokens of a row that can be searched. */
  private async searchableData(row: ServalBuildRow): Promise<string[]> {
    const requesterId: string | undefined = row.report.requesterSFUserId;
    const requesterIdentity: RequesterInfo = await firstValueFrom(this.requesterIdentity(requesterId));
    const result: string[] = [
      row.report.build?.additionalInfo?.buildId,
      row.report.draftGenerationRequestId,
      row.report.project?.sfProjectId,
      row.report.project?.shortName,
      row.report.project?.name,
      row.report.project?.ptProjectId,
      row.report.build?.executionData?.sourceLanguageTag,
      row.report.build?.executionData?.targetLanguageTag,
      requesterId,
      requesterIdentity?.name,
      requesterIdentity?.displayName,
      requesterIdentity?.email,
      ...this.referenceProjectSearchTerms(row.trainingBooks),
      ...this.referenceProjectSearchTerms(row.translationBooks)
    ]
      .filter(isPopulatedString)
      .map((data: string) => this.normalizeSearchTerm(data));
    return result;
  }

  /** Returns the tokens of a translation source or training project that can be searched. */
  private referenceProjectSearchTerms(references: ProjectBooks[]): string[] {
    return references.flatMap((reference: ProjectBooks) => {
      const bookIds: string[] = reference.booksAndChapters.map(
        (bookAndChapters: BookAndChapters) => bookAndChapters.bookId
      );
      const terms: Array<string | undefined> = [reference.shortName, reference.projectName, ...bookIds];
      return terms.filter(isPopulatedString);
    });
  }

  private normalizeSearchTerm(value: string): string {
    return value.trim().toLowerCase();
  }

  private updateSummaryStats(): void {
    this.summaryStats = buildSummary(this.rows);
    this.summaryDisplayItems = this.buildSummaryDisplayItems(this.summaryStats);
  }

  private buildSummaryDisplayItems(summary: ServalBuildSummary | undefined): SummaryDisplayItem[] {
    if (summary == null) return [];

    const items: SummaryDisplayItem[] = [];

    const buildsItem: SummaryDisplayItem = {
      label: 'Builds',
      value: this.formatCount(summary.totalBuilds),
      prominence: 'top'
    };
    items.push(buildsItem);

    const projectsItem: SummaryDisplayItem = {
      label: 'Projects',
      value: this.formatCount(summary.totalProjects),
      prominence: 'top'
    };
    items.push(projectsItem);

    const buildsPerProjectItem: SummaryDisplayItem = {
      label: 'Builds per project',
      value: this.formatAverage(summary.buildsPerProject),
      prominence: 'top'
    };
    items.push(buildsPerProjectItem);

    const meanDurationItem: SummaryDisplayItem = {
      label: 'Mean successful duration',
      value: this.formatDurationHoursFromMs(summary.meanDurationMs),
      prominence: 'top'
    };
    items.push(meanDurationItem);

    const maxDurationItem: SummaryDisplayItem = {
      label: 'Max all durations',
      value: this.formatDurationHoursFromMs(summary.maxDurationMs),
      prominence: 'top'
    };
    items.push(maxDurationItem);

    const requestersItem: SummaryDisplayItem = {
      label: 'Requesting users',
      value: this.formatCount(summary.totalRequesters),
      prominence: 'hidden'
    };
    items.push(requestersItem);

    const averageRequestersItem: SummaryDisplayItem = {
      label: 'Average requesters per project',
      value: this.formatAverage(summary.averageRequestersPerProject),
      prominence: 'hidden'
    };
    items.push(averageRequestersItem);

    const percentTimeOnSFItem: SummaryDisplayItem = {
      label: '% time on SF',
      explanation:
        'Percentage of time that successful builds are being processed in SF before being sent to Serval, and in SF after hearing back from Serval. This is time that the build is waiting for SF rather than for Serval. It will also include network time in between, as well as any amount of time that it takes Serval to start timing, and after Serval stops timing until Serval sends the completion notice. Excludes builds known only from SF events.',
      value: this.formatPercentage(summary.percentTimeOnSF),
      prominence: 'hidden'
    };
    items.push(percentTimeOnSFItem);

    const averageGapItem: SummaryDisplayItem = {
      label: 'Average time between project builds',
      explanation:
        'For projects with more than one build, the average length of time after a build completion is acknowledged until the next build is requested for the same project.',
      value: this.formatDurationHoursFromMs(summary.averageInterBuildTimeMs),
      prominence: 'hidden'
    };
    items.push(averageGapItem);

    const completedItem: SummaryDisplayItem = {
      label: 'Completed (successful) builds',
      explanation: 'Excludes builds known only from SF events.',
      value: this.formatCount(summary.completedBuilds),
      prominence: 'hidden'
    };
    items.push(completedItem);

    const faultedItem: SummaryDisplayItem = {
      label: 'Faulted builds',
      explanation: 'Excludes builds known only from SF events.',
      value: this.formatCount(summary.faultedBuilds),
      prominence: 'hidden'
    };
    items.push(faultedItem);

    const inProgressItem: SummaryDisplayItem = {
      label: 'In-progress builds',
      explanation: 'Builds with status UserRequested, SubmittedToServal, Pending, or Active.',
      value: this.formatCount(summary.inProgressBuilds),
      prominence: 'hidden'
    };
    items.push(inProgressItem);

    const problemsItem: SummaryDisplayItem = {
      label: 'Builds with problems',
      explanation: 'Builds that SF flagged a problem for.',
      value: this.formatCount(summary.buildsWithProblems),
      prominence: 'hidden'
    };
    items.push(problemsItem);

    const averageTrainingBooksItem: SummaryDisplayItem = {
      label: 'Average training books per build',
      explanation: 'Excludes builds known only from SF events.',
      value: this.formatAverage(summary.averageTrainingBooksPerBuild),
      prominence: 'hidden'
    };
    items.push(averageTrainingBooksItem);

    const totalUniqueTrainingBooksItem: SummaryDisplayItem = {
      label: 'Total unique training books',
      explanation:
        'A book is only counted once even if used in multiple projects. For example, if two projects use GEN, and one project uses EXO, that is 2 unique books: GEN and EXO.',
      value: this.formatCount(summary.totalUniqueTrainingBooks),
      prominence: 'hidden'
    };
    items.push(totalUniqueTrainingBooksItem);

    const totalTrainingBooksItem: SummaryDisplayItem = {
      label: 'Total training books',
      explanation:
        'The same book used in multiple projects is counted multiple times. For example, if two projects use GEN, and one project uses EXO, that is 3 total books: GEN, GEN, and EXO.',
      value: this.formatCount(summary.totalTrainingBooks),
      prominence: 'hidden'
    };
    items.push(totalTrainingBooksItem);

    const averageTranslationBooksItem: SummaryDisplayItem = {
      label: 'Average translation books per build',
      explanation: 'Excludes builds known only from SF events.',
      value: this.formatAverage(summary.averageTranslationBooksPerBuild),
      prominence: 'hidden'
    };
    items.push(averageTranslationBooksItem);

    const totalUniqueTranslationBooksItem: SummaryDisplayItem = {
      label: 'Total unique translation books',
      explanation:
        'A book is only counted once even if used in multiple projects. For example, if two projects use GEN, and one project uses EXO, that is 2 unique books: GEN and EXO.',
      value: this.formatCount(summary.totalUniqueTranslationBooks),
      prominence: 'hidden'
    };
    items.push(totalUniqueTranslationBooksItem);

    const totalTranslationBooksItem: SummaryDisplayItem = {
      label: 'Total translation books',
      explanation:
        'The same book used in multiple projects is counted multiple times. For example, if two projects use GEN, and one project uses EXO, that is 3 total books: GEN, GEN, and EXO.',
      value: this.formatCount(summary.totalTranslationBooks),
      prominence: 'hidden'
    };
    items.push(totalTranslationBooksItem);

    const buildsServalDidNotKnowAboutItem: SummaryDisplayItem = {
      label: 'Builds Serval did not know about',
      explanation: 'Number of builds that we had SF event metrics for, but we did not have Serval information for.',
      value: this.formatCount(summary.buildsServalDidNotKnowAbout),
      prominence: 'hidden'
    };
    items.push(buildsServalDidNotKnowAboutItem);

    const buildsSfDidNotKnowAboutItem: SummaryDisplayItem = {
      label: 'Builds SF did not know about',
      explanation: 'Number of builds that we had Serval information for, but we did not have SF event metrics for.',
      value: this.formatCount(summary.buildsSfDidNotKnowAbout),
      prominence: 'hidden'
    };
    items.push(buildsSfDidNotKnowAboutItem);

    const unconsideredBuildsItem: SummaryDisplayItem = {
      label: 'Unconsidered builds',
      explanation: 'Builds not included in the above figures, that were not associated with a SF project.',
      value: this.formatCount(summary.unconsideredBuilds),
      prominence: 'hidden'
    };
    items.push(unconsideredBuildsItem);

    return items;
  }

  private formatCount(value: number | undefined): string {
    if (value == null) return 'n/a';
    return value.toLocaleString(this.i18n.localeCode);
  }

  private formatAverage(value: number | undefined): string {
    if (value == null) return 'n/a';
    return value.toLocaleString(this.i18n.localeCode, { minimumFractionDigits: 1, maximumFractionDigits: 1 });
  }

  private formatDurationHoursFromMs(milliseconds: number | undefined): string {
    if (milliseconds == null) return 'n/a';
    return this.formatDurationHours(milliseconds);
  }

  private formatPercentage(value: number | undefined): string {
    if (value == null) return 'n/a';
    return `${Math.round(value)}%`;
  }

  /** If the Serval build request has a beginning date outside of the date range. */
  private didReportBeginOutOfDateRange(report: ServalBuildReportDto, range: NormalizedDateRange | undefined): boolean {
    if (range == null) return false;
    const beginDate: Date | undefined = report.timeline.requestTime;
    if (beginDate == null) return false;
    if (Number.isNaN(beginDate.getTime())) return false;
    return beginDate < range.start || beginDate > range.end;
  }

  private static calculateDurationMs(startDate: Date | undefined, finishDate: Date | undefined): number | undefined {
    if (startDate == null || finishDate == null) return undefined;
    return finishDate.getTime() - startDate.getTime();
  }

  private static durationMinutes(startDate: Date | undefined, finishDate: Date | undefined): number | undefined {
    const durationMs: number | undefined = ServalBuildsComponent.calculateDurationMs(startDate, finishDate);
    if (durationMs == null) return undefined;
    return durationMs / 1000 / 60;
  }

  /** Formats a Date object into a string with the format "YYYY-MM-DD HH:mm:ss TZ", to be used for comparative vertical
   * display, and in the viewer's timezone. */
  protected formatDateTime(date: Date | undefined): string | undefined {
    if (date == null) return undefined;
    const year = date.getFullYear().toString();
    const month = (date.getMonth() + 1).toString().padStart(2, '0');
    const day = date.getDate().toString().padStart(2, '0');
    const hour = date.getHours().toString().padStart(2, '0');
    const minute = date.getMinutes().toString().padStart(2, '0');
    const second = date.getSeconds().toString().padStart(2, '0');

    const tzFormatter = new Intl.DateTimeFormat(this.i18n.localeCode, { timeZoneName: 'short' });
    const tzParts: Intl.DateTimeFormatPart | undefined = tzFormatter
      .formatToParts(date)
      .find(p => p.type === 'timeZoneName');
    const timeZoneName = tzParts?.value ?? 'UNK';
    return `${year}-${month}-${day} ${hour}:${minute}:${second} ${timeZoneName}`;
  }

  /** Formats a Date object into a localized string. Includes date part but not time part. This Serval Administration
   * method is not trying to be as broad in locale support as i18n.service.ts formatDate(). */
  protected localizedDate(date: Date | undefined): string | undefined {
    if (date == null) return undefined;
    return date.toLocaleString([this.i18n.localeCode, I18nService.defaultLocale.canonicalTag], {
      month: 'numeric',
      year: 'numeric',
      day: 'numeric'
    });
  }

  private formatDurationHours(milliseconds: number): string {
    const hours = milliseconds / 1000 / 60 / 60;
    return `${hours.toFixed(1)} h`;
  }

  private static createSpreadsheetRows(rows: ServalBuildRow[]): SpreadsheetRow[] {
    return rows.map((row: ServalBuildRow) => {
      const trainingBooksList = ServalBuildsComponent.formatProjectBooks(row.trainingBooks);
      const translationBooksList = ServalBuildsComponent.formatProjectBooks(row.translationBooks);
      // The engine id, followed by any developer options, such as "NmtWithLlmPostProcessing+fast"
      const draftingEngine: string | undefined =
        row.draftingEngine == null ? undefined : [row.draftingEngine, ...(row.developerOptions ?? [])].join('+');
      const servalCreated: Date | undefined = row.report.timeline.servalCreated;
      const servalFinish: Date | undefined = row.report.timeline.servalFinished;
      // Use SF timestamps if available, with fallback to Serval timestamps
      const effectiveStart: Date | undefined = row.report.timeline.sfUserRequested ?? servalCreated;
      const effectiveEnd: Date | undefined = row.report.timeline.sfAcknowledgedCompletion ?? servalFinish;
      const durationMinutes: string =
        ServalBuildsComponent.durationMinutes(effectiveStart, effectiveEnd)?.toFixed(0) ?? '';

      return {
        draftGenerationRequestId: row.report.draftGenerationRequestId,
        servalBuildId: row.report.build?.additionalInfo?.buildId,
        draftingEngine: draftingEngine,
        startTime: effectiveStart?.toISOString(),
        endTime: effectiveEnd?.toISOString(),
        durationMinutes: durationMinutes,
        status: ServalBuildsComponent.formatStatusLabel(row.report.status),
        sfProjectId: row.report.project?.sfProjectId ?? '',
        projectName: row.projectNameDisplay,
        targetLanguageCode: row.report.build?.executionData?.targetLanguageTag,
        sfUserId: row.report.requesterSFUserId,
        trainingBooks: trainingBooksList,
        translationBooks: translationBooksList
      };
    });
  }

  static formatProjectBooks(projectBooks: ProjectBooks[]): string {
    return projectBooks
      .map((pb: ProjectBooks) => {
        const prefix: string = pb.shortName != null ? `${pb.sfProjectId} ${pb.shortName}` : pb.sfProjectId;
        const bookEntries: string = ServalBuildsComponent.formatBookEntries(pb.booksAndChapters);
        return `${prefix}: ${bookEntries}`;
      })
      .join('. ');
  }

  static determineBuildInputs(projectBooks: ProjectBooks[] | null | undefined): BuildInputItem[] {
    if (projectBooks == null) {
      return [];
    }

    const result: BuildInputItem[] = projectBooks.map((projectBooksEntry: ProjectBooks) => {
      const projectName: string | undefined = isPopulatedString(projectBooksEntry.projectName)
        ? projectBooksEntry.projectName
        : undefined;
      const shortName: string | undefined = isPopulatedString(projectBooksEntry.shortName)
        ? projectBooksEntry.shortName
        : undefined;

      return {
        sfProjectId: projectBooksEntry.sfProjectId,
        projectLink: ServalBuildsComponent.servalAdminProjectLinkFor(projectBooksEntry.sfProjectId),
        projectName: projectName,
        shortName: shortName,
        booksDisplay: ServalBuildsComponent.formatBookEntries(projectBooksEntry.booksAndChapters)
      };
    });
    return result;
  }

  /**
   * Formats a BookAndChapters array into a compact display string, e.g. "GEN-LEV; NUM 10-11, 16-19". Contiguous
   * full books (including those whose chapters reach the canonical count) collapse into an ID range.
   */
  static formatBookEntries(booksAndChapters: BookAndChapters[]): string {
    const tokens = booksAndChapters.map(entry =>
      entry.chapters == null || entry.chapters.length === 0
        ? entry.bookId
        : `${entry.bookId}${new ChapterSet(entry.chapters).toString()}`
    );
    return formatScriptureRangeTokensCompact(tokens);
  }

  /** (The return type is string if the input is a type string (at compile time), or undefined
   * if the input is of type undefined (at compile time).) */
  static servalAdminProjectLinkFor<T extends string | undefined>(
    sfProjectId: T
  ): T extends string ? string : undefined {
    if (sfProjectId == null) return undefined as T extends string ? string : undefined;
    return `/serval-administration/${sfProjectId}` as T extends string ? string : undefined;
  }

  /** Formats a language code with its display name, e.g. "es (Spanish)". Falls back to just the code. */
  protected formatLanguageWithName(langCode: string | undefined): string {
    if (langCode == null) return 'Unknown';
    const languageName: string | undefined = this.i18n.getLanguageDisplayName(langCode);
    if (languageName != null && languageName !== langCode) {
      return `${langCode} (${languageName})`;
    }
    return langCode;
  }

  problems(
    row: ServalBuildRow,
    source: BuildReportProblemSource,
    severity: BuildReportProblemSeverity
  ): BuildReportProblem[] {
    return row.report.problems.filter((p: BuildReportProblem) => p.source === source && p.severity === severity);
  }

  hasAnyProblems(row: ServalBuildRow): boolean {
    return row.report.problems.length > 0;
  }

  /** Problems grouped by source and severity, most severe first. Sections with no problems are omitted. */
  problemSections(row: ServalBuildRow): ServalBuildProblemsDialogSection[] {
    const sections: ServalBuildProblemsDialogSection[] = [
      { heading: 'SF errors', problems: this.problems(row, 'local', 'error') },
      { heading: 'SF warnings', problems: this.problems(row, 'local', 'warning') },
      { heading: 'SF information', problems: this.problems(row, 'local', 'info') },
      { heading: 'Serval errors', problems: this.problems(row, 'serval', 'error') },
      { heading: 'Serval warnings', problems: this.problems(row, 'serval', 'warning') },
      { heading: 'Serval information', problems: this.problems(row, 'serval', 'info') }
    ];
    return sections.filter((section: ServalBuildProblemsDialogSection) => section.problems.length > 0);
  }

  renderProblemMessagesForCard(problems: BuildReportProblem[]): string[] {
    const messages: string[] = problems.map((problem: BuildReportProblem) => problem.message);
    // Limit the number of problems to show in the card.
    if (messages.length <= this.problemPreviewLimit) {
      return messages;
    }

    return [...messages.slice(0, this.problemPreviewLimit), '…'];
  }

  showAllProblems(row: ServalBuildRow): void {
    const servalBuildId: string = row.report.build?.additionalInfo?.buildId ?? 'unknown';
    const sections: ServalBuildProblemsDialogSection[] = this.problemSections(row);

    this.dialogService.openMatDialog(ServalBuildProblemsDialog, {
      data: { servalBuildId: servalBuildId, sections: sections }
    });
  }

  problemsBadgeTooltip(row: ServalBuildRow): string {
    return row.report.problems.map((p: BuildReportProblem) => p.message).join('. ');
  }
}
