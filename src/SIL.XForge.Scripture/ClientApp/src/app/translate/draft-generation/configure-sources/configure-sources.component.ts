import { KeyValuePipe } from '@angular/common';
import { Component, DestroyRef, EventEmitter, OnInit, QueryList, ViewChildren } from '@angular/core';
import { MatButton } from '@angular/material/button';
import { MatCard, MatCardActions, MatCardContent, MatCardHeader, MatCardTitle } from '@angular/material/card';
import { MatDivider } from '@angular/material/divider';
import { MatIcon } from '@angular/material/icon';
import { MatProgressSpinner } from '@angular/material/progress-spinner';
import { Router } from '@angular/router';
import { TranslocoModule } from '@ngneat/transloco';
import { SFProjectProfile } from 'realtime-server/lib/esm/scriptureforge/models/sf-project';
import { TrainingData } from 'realtime-server/lib/esm/scriptureforge/models/training-data';
import { filter, Subscription } from 'rxjs';
import { ActivatedProjectService } from 'xforge-common/activated-project.service';
import { isNetworkError } from 'xforge-common/command.service';
import { DataLoadingComponent } from 'xforge-common/data-loading-component';
import { DialogService } from 'xforge-common/dialog.service';
import { ErrorReportingService } from 'xforge-common/error-reporting.service';
import { ExternalUrlService } from 'xforge-common/external-url.service';
import { FileService } from 'xforge-common/file.service';
import { I18nKeyForComponent, I18nService } from 'xforge-common/i18n.service';
import { ElementState } from 'xforge-common/models/element-state';
import { FileType } from 'xforge-common/models/file-offline-data';
import { NoticeService } from 'xforge-common/notice.service';
import { OnlineStatusService } from 'xforge-common/online-status.service';
import { SFUserProjectsService } from 'xforge-common/user-projects.service';
import { quietTakeUntilDestroyed } from 'xforge-common/util/rxjs-util';
import { hasData, notNull } from '../../../../type-utils';
import { DraftSourceConfiguration } from '../../../core/models/draft-source-configuration';
import { SelectableProject, SelectableProjectWithLanguageCode } from '../../../core/models/selectable-project';
import { SFProjectProfileDoc } from '../../../core/models/sf-project-profile-doc';
import { TrainingDataDoc } from '../../../core/models/training-data-doc';
import { ParatextService } from '../../../core/paratext.service';
import { SFProjectService } from '../../../core/sf-project.service';
import { ProjectSelectComponent } from '../../../project-select/project-select.component';
import { ConfirmOnLeave } from '../../../shared/project-router.guard';
import { projectLabel } from '../../../shared/utils';
import { isSFProjectSyncing } from '../../../sync/sync.component';
import {
  DraftSourcesAsSelectableProjectArrays,
  projectToDraftSources,
  translateSourceToSelectableProjectWithLanguageTag
} from '../draft-utils';
import { LanguageCodesConfirmationComponent } from '../language-codes-confirmation/language-codes-confirmation.component';
import { TrainingDataMultiSelectComponent } from '../training-data/training-data-multi-select.component';
import { TrainingDataService } from '../training-data/training-data.service';
import { NoticeComponent } from '../../../shared/notice/notice.component';

/** Status for a project, which may or may not be at SF. */
export interface ProjectStatus {
  shortName: string;
  knownToBeOnSF: boolean;
  isSyncing?: boolean;
  lastSyncSuccessful?: boolean;
}

/** Enables user to configure settings for drafting. */
@Component({
  selector: 'app-configure-sources',
  imports: [
    KeyValuePipe,
    MatButton,
    MatIcon,
    MatCard,
    MatCardActions,
    MatCardHeader,
    MatCardContent,
    MatCardTitle,
    TranslocoModule,
    MatProgressSpinner,
    LanguageCodesConfirmationComponent,
    TrainingDataMultiSelectComponent,
    ProjectSelectComponent,
    MatDivider,
    NoticeComponent
  ],
  templateUrl: './configure-sources.component.html',
  styleUrl: './configure-sources.component.scss'
})
export class ConfigureSourcesComponent extends DataLoadingComponent implements OnInit, ConfirmOnLeave {
  // Expose ElementState enum to template.
  ElementState = ElementState;

  @ViewChildren(ProjectSelectComponent) projectSelects?: QueryList<ProjectSelectComponent>;

  trainingSources: (SelectableProjectWithLanguageCode | undefined)[] = [];
  trainingTargets: SFProjectProfile[] = [];
  draftingSources: (SelectableProjectWithLanguageCode | undefined)[] = [];
  availableTrainingFiles: Readonly<TrainingData>[] = [];

  projects?: SelectableProject[];
  resources?: SelectableProject[];
  // Projects that can be an already selected value, but not necessarily given as an option in the menu
  nonSelectableProjects: SelectableProject[] = [];

  languageCodeConfirmationMessageIfUserTriesToContinue: I18nKeyForComponent<'draft_sources'> | null = null;
  clearLanguageCodeConfirmationCheckbox = new EventEmitter<void>();

  /** Whether some projects are syncing currently. */
  syncStatus: Map<string, ProjectStatus> = new Map<string, ProjectStatus>();

  /** SF projects and resources that the current user is on at SF. */
  userConnectedProjectsAndResources: SFProjectProfileDoc[] = [];

  protected changesMade = false;

  private controlStates = new Map<string, ElementState>();
  private trainingDataSubscription?: Subscription;
  private savedTrainingFiles?: Readonly<TrainingData>[];

  constructor(
    private readonly activatedProjectService: ActivatedProjectService,
    private readonly destroyRef: DestroyRef,
    private readonly paratextService: ParatextService,
    private readonly dialogService: DialogService,
    private readonly projectService: SFProjectService,
    private readonly userProjectsService: SFUserProjectsService,
    private readonly trainingDataService: TrainingDataService,
    private readonly router: Router,
    private readonly onlineStatus: OnlineStatusService,
    readonly urls: ExternalUrlService,
    readonly i18n: I18nService,
    noticeService: NoticeService,
    private readonly errorReportingService: ErrorReportingService,
    private readonly fileService: FileService
  ) {
    super(noticeService, 'DraftSourcesComponent');
  }

  ngOnInit(): void {
    this.activatedProjectService.changes$.pipe(quietTakeUntilDestroyed(this.destroyRef)).subscribe(projectDoc => {
      if (projectDoc?.data != null) {
        const { trainingSources, trainingTargets, draftingSources } = projectToDraftSources(projectDoc.data);
        if (trainingSources.length > 2) throw new Error('More than 2 training sources is not supported');
        if (draftingSources.length > 1) throw new Error('More than 1 drafting source is not supported');
        if (trainingTargets.length !== 1) throw new Error('Exactly 1 training target is required');

        this.trainingSources = trainingSources.map(translateSourceToSelectableProjectWithLanguageTag);

        this.trainingTargets = trainingTargets;
        this.draftingSources = draftingSources.map(translateSourceToSelectableProjectWithLanguageTag);
        this.nonSelectableProjects = [...this.trainingSources.filter(notNull), ...this.draftingSources.filter(notNull)];

        if (this.draftingSources.length < 1) this.draftingSources.push(undefined);
        if (this.trainingSources.length < 1) this.trainingSources.push(undefined);

        this.initializeTrainingFiles(projectDoc);
      }
    });

    this.userProjectsService.projectDocs$
      .pipe(quietTakeUntilDestroyed(this.destroyRef))
      .subscribe((projects?: SFProjectProfileDoc[]) => {
        if (projects == null) return;
        this.userConnectedProjectsAndResources = projects.filter(project => project.data != null);
      });

    this.onlineStatus.onlineStatus$
      .pipe(
        quietTakeUntilDestroyed(this.destroyRef),
        filter(isOnline => isOnline)
      )
      .subscribe(() => this.loadProjects());
  }

  private initializeTrainingFiles(projectDoc: SFProjectProfileDoc): void {
    // Subscribe to non-deleted training data files for the project
    this.trainingDataSubscription?.unsubscribe();
    this.trainingDataSubscription = this.trainingDataService
      .getTrainingData(projectDoc.id, this.destroyRef)
      .pipe(quietTakeUntilDestroyed(this.destroyRef, { logWarnings: false }))
      .subscribe(activeFiles => {
        const removedFiles =
          this.savedTrainingFiles?.filter(saved => !this.availableTrainingFiles.includes(saved)) ?? [];
        const addedFiles = this.availableTrainingFiles.filter(selected => !this.savedTrainingFiles?.includes(selected));

        this.savedTrainingFiles = activeFiles;
        this.availableTrainingFiles = this.savedTrainingFiles
          .filter(d => removedFiles.findIndex(f => f.dataId === d.dataId) === -1)
          .concat(addedFiles);
      });
  }

  get appOnline(): boolean {
    return this.onlineStatus.isOnline;
  }

  get loading(): boolean {
    return !this.isLoaded;
  }

  preHyphenate(text: string): string {
    return text === '' ? '' : ' - ' + text;
  }

  get referenceLanguageDisplay(): string {
    const uniqueTags = Array.from(new Set(this.trainingSources.filter(notNull).map(p => p.languageTag)));
    const displayNames = uniqueTags.map(tag => this.languageNameAndCode(tag));
    return this.i18n.enumerateList(displayNames);
  }

  get sourceLanguageDisplay(): string {
    const definedSources = this.draftingSources.filter(notNull);

    if (definedSources.length > 1) throw new Error('Multiple drafting sources not supported');
    else if (definedSources.length < 1) return '';
    else return this.languageNameAndCode(definedSources[0].languageTag);
  }

  get targetLanguageDisplay(): string {
    if (this.trainingTargets.length !== 1) throw new Error('Multiple training targets not supported');

    return this.languageNameAndCode(this.trainingTargets[0]!.writingSystem.tag);
  }

  get sourceLanguageForTrainingDataMessage(): string | null {
    const trainingCodes = this.trainingSources.filter(notNull).map(s => this.languageNameAndCode(s.languageTag));
    const draftingCodes = this.draftingSources.filter(notNull).map(s => this.languageNameAndCode(s.languageTag));
    const sourceSideLanguages = Array.from(new Set([...trainingCodes, ...draftingCodes]));
    if (sourceSideLanguages.length === 1) return sourceSideLanguages[0];
    else return null;
  }

  /**
   * Takes a language code and returns a string in the format "Language Name (code)", unless the name is unavailable,
   * in which case it returns the code.
   */
  languageNameAndCode(code: string): string {
    const displayName = this.i18n.getLanguageDisplayName(code);
    return displayName == null || displayName === code ? code : `${displayName} (${code})`;
  }

  get currentProjectShortName(): string {
    return this.activatedProjectService.projectDoc?.data?.shortName ?? '';
  }

  parentheses(value?: string): string {
    return value ? `(${value})` : '';
  }

  onTrainingDataSelect(newTrainingFiles: TrainingData[]): void {
    this.availableTrainingFiles = newTrainingFiles;
    this.changesMade = true;
  }

  async loadProjects(): Promise<void> {
    this.loadingStarted();
    try {
      const [projects, resources] = await Promise.all([
        this.paratextService.getProjects(),
        this.paratextService.getResources()
      ]);
      this.projects = projects;
      this.resources = resources?.filter(r => !['ESVUK', 'ESVUS11', 'ESVUS16'].includes(r.shortName));
    } catch (error) {
      if (!isNetworkError(error)) {
        this.errorReportingService.silentError(
          'Error occurred getting projects and resources',
          ErrorReportingService.normalizeError(error)
        );
      }
    } finally {
      this.loadingFinished();
    }
  }

  get draftSourcesAsArray(): DraftSourcesAsSelectableProjectArrays {
    return {
      draftingSources: this.draftingSources.filter(notNull),
      trainingSources: this.trainingSources.filter(notNull),
      trainingTargets: this.trainingTargets
        .filter(notNull)
        .map(t => translateSourceToSelectableProjectWithLanguageTag(t))
    };
  }

  projectPlaceholder(project: SelectableProject | undefined): string {
    return project == null ? '' : projectLabel(project);
  }

  /** Returns all Paratext IDs that should not be selectable as a draft source.
   * @param draftSources The array of draftSources currently selected (specific to training or drafting).
   * @param selectedId The currently selected paratextId that should be visible in the list of sources.
   */
  getHiddenParatextIds(draftSources: ({ paratextId: string } | undefined)[], selectedId?: string): string[] {
    return [...draftSources, ...this.trainingTargets]
      .filter(p => p != null && p.paratextId !== selectedId)
      .map(p => p!.paratextId);
  }

  sourceSelected(
    array: (SelectableProject | SFProjectProfile | undefined)[],
    index: number,
    paratextId: string | undefined
  ): void {
    // When still loading projects, the project selectors will temporarily set the value to null
    if (!this.isLoaded) return;

    const selectedProject: SelectableProject | null =
      this.projects?.find(p => p.paratextId === paratextId) ??
      this.resources?.find(r => r.paratextId === paratextId) ??
      this.nonSelectableProjects.find(p => p.paratextId === paratextId) ??
      null;

    // The project select component will "select" the project we programmatically set, so prevent mistakenly indicating
    // that the user made a change
    if (selectedProject?.paratextId === array[index]?.paratextId) return;

    this.changesMade = true;

    if (selectedProject != null) {
      array[index] = selectedProject;
      this.clearLanguageCodeConfirmationCheckbox.emit();
    } else {
      array[index] = undefined;
    }
  }

  get allowAddingATrainingSource(): boolean {
    return this.trainingSources.length < 2 && this.trainingSources.every(notNull);
  }

  get allProjectsSavedAndSynced(): boolean {
    return (
      this.getControlState('projectSettings') === ElementState.Submitted &&
      Array.from(this.syncStatus.values()).every(entry => entry.isSyncing === false)
    );
  }

  cancel(): void {
    this.navigateToDrafting();
  }

  async confirmLeave(): Promise<boolean> {
    if (this.changesMade && this.getControlState('projectSettings') == null) {
      const confirmed = await this.dialogService.confirm(
        this.i18n.translate('draft_sources.discard_changes_confirmation'),
        this.i18n.translate('draft_sources.leave_and_discard'),
        this.i18n.translate('draft_sources.stay_on_page')
      );
      if (confirmed) {
        // Remove from the local cache any files that were not uploaded
        const addedFiles = this.availableTrainingFiles.filter(selected => !this.savedTrainingFiles?.includes(selected));
        addedFiles.forEach(
          async f =>
            await this.fileService.findOrUpdateCache(FileType.TrainingData, TrainingDataDoc.COLLECTION, f.dataId)
        );
      }

      return confirmed;
    }

    return Promise.resolve(true);
  }

  navigateToDrafting(): void {
    void this.router.navigate(['/projects', this.activatedProjectService.projectId, 'draft-generation']);
  }

  async save(): Promise<void> {
    const currentProjectDoc: SFProjectProfileDoc | undefined = this.activatedProjectService.projectDoc;
    if (!hasData(currentProjectDoc)) throw new Error('Project doc or data is null');

    const definedSources: SelectableProjectWithLanguageCode[] = this.draftingSources.filter(notNull);
    const definedReferences: SelectableProjectWithLanguageCode[] = this.trainingSources.filter(notNull);

    let messageKey: I18nKeyForComponent<'draft_sources'> | undefined;
    if (this.projectSelects?.some(select => select.paratextIdControl.invalid)) {
      messageKey = 'invalid_project_selection';
    } else if (definedSources.length === 0 && definedReferences.length === 0) {
      messageKey = 'select_at_least_one_source_and_reference';
    } else if (definedSources.length === 0) messageKey = 'select_at_least_one_source';
    else if (definedReferences.length === 0) messageKey = 'select_at_least_one_reference';
    else if (this.languageCodeConfirmationMessageIfUserTriesToContinue) {
      messageKey = this.languageCodeConfirmationMessageIfUserTriesToContinue;
    }
    if (messageKey) {
      void this.dialogService.message(this.i18n.translate(`draft_sources.${messageKey}`));
      return;
    }

    const removedFiles = this.savedTrainingFiles?.filter(saved => !this.availableTrainingFiles.includes(saved)) ?? [];
    const addedFiles = this.availableTrainingFiles.filter(selected => !this.savedTrainingFiles?.includes(selected));

    const removals: Promise<void>[] = removedFiles.map(f => this.trainingDataService.deleteTrainingDataAsync(f));
    const additions: Promise<void>[] = addedFiles.map(f => this.trainingDataService.createTrainingDataAsync(f));
    await Promise.all([...removals, ...additions]);

    const draftSourceConfiguration: DraftSourceConfiguration = sourceArraysToSettingsChange(
      definedReferences,
      definedSources,
      this.trainingTargets,
      this.availableTrainingFiles.map(td => td.dataId),
      currentProjectDoc.data.paratextId
    );
    await this.checkUpdateStatus(
      'projectSettings',
      this.projectService.onlineUpdateDraftSources(currentProjectDoc.id, draftSourceConfiguration)
    );
    this.monitorSyncStatus();
  }

  private async checkUpdateStatus(setting: string, updatePromise: Promise<void>): Promise<void> {
    this.controlStates.set(setting, ElementState.Submitting);
    try {
      await updatePromise;
      this.controlStates.set(setting, ElementState.Submitted);
    } catch (error) {
      this.controlStates.set(setting, ElementState.Error);
      if (isNetworkError(error)) return;
      console.error('Error updating project settings', error);
      throw error;
    }
  }

  private monitorSyncStatus(): void {
    this.syncStatus.clear();
    const chosenProjects: SelectableProject[] = [
      ...this.trainingSources.filter(source => source != null),
      ...this.trainingTargets.filter(target => target != null),
      ...this.draftingSources.filter(source => source != null)
    ];

    for (const givenProject of chosenProjects) {
      const projectDoc: SFProjectProfileDoc | undefined = this.userConnectedProjectsAndResources.find(
        p => p.data?.paratextId === givenProject.paratextId
      );
      if (projectDoc == null || projectDoc.data == null) {
        // If the user isn't on the project yet, it may still be being created. Tho when we don't show the sync status
        // until the project setting is saved, this might not ever be used.

        const status: ProjectStatus = { shortName: givenProject.shortName, knownToBeOnSF: false };
        this.syncStatus.set(givenProject.paratextId, status);
      } else {
        const projectStatus: ProjectStatus | undefined = this.syncStatus.get(projectDoc.data.paratextId);
        if (projectStatus == null || projectStatus.knownToBeOnSF === false) {
          const updateSyncStatusForProject = (projectDoc: SFProjectProfileDoc): void => {
            if (projectDoc.data == null) throw new Error('Project doc data is null');
            const status: ProjectStatus = {
              shortName: projectDoc.data.shortName,
              knownToBeOnSF: true,
              isSyncing: isSFProjectSyncing(projectDoc.data),
              lastSyncSuccessful: projectDoc.data.sync.lastSyncSuccessful === true
            };
            this.syncStatus.set(projectDoc.data.paratextId, status);
          };

          updateSyncStatusForProject(projectDoc);
          projectDoc.remoteChanges$.pipe(quietTakeUntilDestroyed(this.destroyRef)).subscribe(() => {
            updateSyncStatusForProject(projectDoc);
          });
        }
      }
    }
  }

  getControlState(setting: string): ElementState | undefined {
    return this.controlStates.get(setting);
  }
}

/** Convert some arrays of drafting sources to a settings object that can be applied to a SF project. */
export function sourceArraysToSettingsChange(
  trainingSources: SelectableProject[],
  /** It may not make sense for drafting to have no drafting source. But for specifying project settings, allow an
   * empty setting for drafting source. */
  draftingSources: SelectableProject[],
  trainingTargets: SelectableProject[],
  selectedTrainingFileIds: string[],
  currentProjectParatextId: string
): DraftSourceConfiguration {
  // Extra precaution on array lengths for now in case the type system is being bypassed.
  if (draftingSources.length > 1) {
    throw new Error('Drafting sources array must contain 0 or 1 source');
  }
  if (trainingSources.length > 2) {
    throw new Error('Training sources array must contain 0, 1, or 2 sources');
  }
  if (trainingTargets.length !== 1 || trainingTargets[0] == null) {
    throw new Error('Training targets array must contain exactly 1 project');
  }

  const trainingTargetParatextId = trainingTargets[0].paratextId;
  if (currentProjectParatextId !== trainingTargetParatextId) {
    throw new Error('Training target must be the current project');
  }

  return {
    draftingSourcesParatextIds: draftingSources.map(s => s.paratextId),
    trainingSourcesParatextIds: trainingSources.map(s => s.paratextId),
    selectedTrainingDataFiles: selectedTrainingFileIds
  };
}
