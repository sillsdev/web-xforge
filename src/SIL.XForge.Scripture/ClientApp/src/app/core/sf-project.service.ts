import { DestroyRef, Injectable } from '@angular/core';
import { Canon, VerseRef } from '@sillsdev/scripture';
import { isEqual } from 'lodash-es';
import { Operation } from 'realtime-server/lib/esm/common/models/project-rights';
import { obj } from 'realtime-server/lib/esm/common/utils/obj-path';
import { AudioTiming } from 'realtime-server/lib/esm/scriptureforge/models/audio-timing';
import { BiblicalTerm } from 'realtime-server/lib/esm/scriptureforge/models/biblical-term';
import { getNoteThreadDocId, NoteStatus, NoteThread } from 'realtime-server/lib/esm/scriptureforge/models/note-thread';
import {
  SF_PROJECTS_COLLECTION,
  SFProject,
  SFProjectProfile
} from 'realtime-server/lib/esm/scriptureforge/models/sf-project';
import { SF_PROJECT_RIGHTS, SFProjectDomain } from 'realtime-server/lib/esm/scriptureforge/models/sf-project-rights';
import { SFProjectRole } from 'realtime-server/lib/esm/scriptureforge/models/sf-project-role';
import { getSFProjectUserConfigDocId } from 'realtime-server/lib/esm/scriptureforge/models/sf-project-user-config';
import { TextAudio } from 'realtime-server/lib/esm/scriptureforge/models/text-audio';
import { DraftingEngine, DraftUsfmConfig } from 'realtime-server/lib/esm/scriptureforge/models/translate-config';
import { Subject } from 'rxjs';
import { CommandService } from 'xforge-common/command.service';
import { LocationService } from 'xforge-common/location.service';
import { RealtimeQuery } from 'xforge-common/models/realtime-query';
import { ProjectService } from 'xforge-common/project.service';
import { QueryParameters, QueryResults } from 'xforge-common/query-parameters';
import { RealtimeService } from 'xforge-common/realtime.service';
import { RetryingRequest, RetryingRequestService } from 'xforge-common/retrying-request.service';
import { EventMetric } from '../event-metrics/event-metric';
import { BookProgressWithChapterProgress } from '../shared/progress-service/progress.service';
import { UserFeedbackParams } from '../shared/user-feedback/user-feedback-dialog.component';
import { expandNumbers } from '../shared/utils';
import { SyncMetricsDisplay } from '../sync/sync-log/sync-metrics-display';
import { DraftApplyJobStatus } from '../translate/draft-generation/draft-import-wizard/draft-import-wizard.component';
import { DraftingEngineAvailability } from '../translate/draft-generation/drafting-engine/drafting-engine';
import { BiblicalTermDoc } from './models/biblical-term-doc';
import { DraftSourceConfiguration } from './models/draft-source-configuration';
import { InviteeStatus } from './models/invitee-status';
import { NoteThreadDoc } from './models/note-thread-doc';
import { SFProjectCreateSettings } from './models/sf-project-create-settings';
import { SFProjectDoc } from './models/sf-project-doc';
import { SFProjectProfileDoc } from './models/sf-project-profile-doc';
import { SF_PROJECT_ROLES } from './models/sf-project-role-info';
import { SFProjectSettings } from './models/sf-project-settings';
import { SFProjectUserConfigDoc } from './models/sf-project-user-config-doc';
import { ShareLinkType } from './models/share-link-type';
import { TextAudioDoc } from './models/text-audio-doc';
import { TextDoc, TextDocId } from './models/text-doc';
import { TransceleratorQuestion } from './models/transcelerator-question';
import { TranslateMetrics } from './models/translate-metrics';

@Injectable({
  providedIn: 'root'
})
export class SFProjectService extends ProjectService<SFProject, SFProjectDoc> {
  protected readonly collection = SFProjectDoc.COLLECTION;

  constructor(
    realtimeService: RealtimeService,
    commandService: CommandService,
    private readonly locationService: LocationService,
    protected readonly retryingRequestService: RetryingRequestService
  ) {
    super(realtimeService, commandService, retryingRequestService, SF_PROJECT_ROLES);
  }

  /**
   * Determines if there is a draft in the project, optionally for the specified book and chapter number.
   *
   * @param project The project.
   * @param bookNum The book number.
   * @param chapterNum The chapter number.
   * @param currentBuild If true, only return true if the current build on serval contains the scripture range.
   * @returns true if the project contains a draft for the specified scripture range or book number.
   */
  hasDraft(
    project: SFProjectProfile | undefined,
    bookNum: number | undefined = undefined,
    chapterNum: number | undefined = undefined,
    currentBuild: boolean = false
  ): boolean {
    const scriptureRange: string = (
      (currentBuild
        ? project?.translateConfig.draftConfig.currentScriptureRange
        : project?.translateConfig.draftConfig.draftedScriptureRange) ?? ''
    ).trim();
    if (scriptureRange === '') return false;

    // If no book number is specified, we are checking for the presence of any draft.
    if (bookNum == null) return true;

    const bookId: string = Canon.bookNumberToId(bookNum);
    const scriptureRanges: string[] = scriptureRange.split(';').filter(book => book.startsWith(bookId));

    // If the book is not present, there is no draft
    if (scriptureRanges.length === 0) return false;

    // If no chapter number is specified, we are checking for the draft for the specified book number
    if (chapterNum == null) return true;

    // Parse each of the occurrences of the book for the chapter number
    for (const range of scriptureRanges) {
      // If the book is present without chapters, then the chapter is present
      if (range.length === bookId.length) return true;

      // Expand the chapter range, and see if the specified chapter number is present. Invalid notation expands to
      // null and is treated as the chapter not being present.
      const chapters: number[] | null = expandNumbers(range.slice(bookId.length));
      if (chapters != null && chapters.includes(chapterNum)) return true;
    }

    // The chapter was not present in the book
    return false;
  }

  async onlineCreate(settings: SFProjectCreateSettings): Promise<string> {
    return await this.onlineInvoke<string>('create', { settings });
  }

  /**
   * Creates an SF project/resource with the given paratext id, and adds the user to it.
   * @param paratextId The paratext id of the project or resource.
   * @returns The SF project id.
   */
  async onlineCreateResourceProject(paratextId: string): Promise<string> {
    return this.onlineInvoke<string>('createResourceProject', { paratextId });
  }

  /**
   * Returns the SF project if the user has a role that allows access (i.e. a paratext role),
   * otherwise returns undefined.
   */
  async tryGetForRole(id: string, role: string): Promise<SFProjectDoc | undefined> {
    if (SF_PROJECT_RIGHTS.roleHasRight(role, SFProjectDomain.Project, Operation.View)) {
      return await this.get(id);
    }
    return undefined;
  }

  /** Returns the project profile with the project data that all project members can access. */
  getProfile(id: string): Promise<SFProjectProfileDoc> {
    return this.realtimeService.subscribe(SFProjectProfileDoc.COLLECTION, id);
  }

  getUserConfig(id: string, userId: string): Promise<SFProjectUserConfigDoc> {
    return this.realtimeService.subscribe(SFProjectUserConfigDoc.COLLECTION, getSFProjectUserConfigDocId(id, userId));
  }

  async isProjectAdmin(projectId: string, userId: string): Promise<boolean> {
    const projectDoc = await this.getProfile(projectId);
    return (
      projectDoc != null &&
      projectDoc.data != null &&
      projectDoc.data.userRoles[userId] === SFProjectRole.ParatextAdministrator
    );
  }

  /**
   * Remove project from local storage which is useful when a project is no longer accessible by a user
   */
  localDelete(projectId: string): Promise<void> {
    return this.realtimeService.offlineStore.delete(SF_PROJECTS_COLLECTION, projectId);
  }

  onlineAddTranslateMetrics(id: string, metrics: TranslateMetrics): Promise<void> {
    return this.onlineInvoke('addTranslateMetrics', { projectId: id, metrics });
  }

  getText(textId: TextDocId | string): Promise<TextDoc> {
    return this.realtimeService.subscribe(TextDoc.COLLECTION, textId instanceof TextDocId ? textId.toString() : textId);
  }

  getNoteThread(threadDataId: string): Promise<NoteThreadDoc> {
    return this.realtimeService.subscribe(NoteThreadDoc.COLLECTION, threadDataId);
  }

  getBiblicalTerm(biblicalTermId: string): Promise<BiblicalTermDoc> {
    return this.realtimeService.subscribe(BiblicalTermDoc.COLLECTION, biblicalTermId);
  }

  async createNoteThread(projectId: string, noteThread: NoteThread): Promise<void> {
    const docId: string = getNoteThreadDocId(projectId, noteThread.dataId);
    await this.realtimeService.create<NoteThreadDoc>(NoteThreadDoc.COLLECTION, docId, noteThread);
  }

  generateSharingUrl(shareKey: string, localeCode?: string): string {
    let url = `${this.locationService.origin}/join/${shareKey}`;
    if (localeCode != null) {
      url += `/${localeCode}`;
    }
    return url;
  }

  queryNoteThreads(
    sfProjectId: string,
    bookNum: number,
    chapterNum: number,
    destroyRef: DestroyRef
  ): Promise<RealtimeQuery<NoteThreadDoc>> {
    const queryParams: QueryParameters = {
      [obj<NoteThread>().pathStr(t => t.projectRef)]: sfProjectId,
      [obj<NoteThread>().pathStr(t => t.status)]: NoteStatus.Todo,
      [obj<NoteThread>().pathStr(t => t.verseRef.bookNum)]: bookNum,
      [obj<NoteThread>().pathStr(t => t.verseRef.chapterNum)]: chapterNum
    };
    return this.realtimeService.subscribeQuery(NoteThreadDoc.COLLECTION, queryParams, destroyRef);
  }

  queryAudioText(sfProjectId: string, destroyRef: DestroyRef): Promise<RealtimeQuery<TextAudioDoc>> {
    const queryParams: QueryParameters = {
      [obj<TextAudio>().pathStr(t => t.projectRef)]: sfProjectId
    };
    return this.realtimeService.subscribeQuery(TextAudioDoc.COLLECTION, queryParams, destroyRef);
  }

  queryBiblicalTerms(
    sfProjectId: string,
    bookNum: number,
    destroyRef: DestroyRef
  ): Promise<RealtimeQuery<BiblicalTermDoc>> {
    const bookStart = VerseRef.getBBBCCCVVV(bookNum, 0, 0);
    const bookEnd = VerseRef.getBBBCCCVVV(bookNum + 1, 0, 0);
    const queryParams: QueryParameters = {
      [obj<BiblicalTerm>().pathStr(t => t.projectRef)]: sfProjectId,
      [obj<BiblicalTerm>().pathStr(q => q.references)]: {
        $elemMatch: {
          $gte: bookStart,
          $lt: bookEnd
        }
      }
    };
    return this.realtimeService.subscribeQuery(BiblicalTermDoc.COLLECTION, queryParams, destroyRef);
  }

  queryBiblicalTermNoteThreads(sfProjectId: string, destroyRef: DestroyRef): Promise<RealtimeQuery<NoteThreadDoc>> {
    const parameters: QueryParameters = {
      [obj<NoteThread>().pathStr(t => t.projectRef)]: sfProjectId,
      [obj<NoteThread>().pathStr(t => t.biblicalTermId)]: { $ne: null }
    };
    return this.realtimeService.subscribeQuery(NoteThreadDoc.COLLECTION, parameters, destroyRef);
  }

  onlineSync(id: string): Promise<void> {
    return this.onlineInvoke('sync', { projectId: id });
  }

  onlineCancelSync(id: string): Promise<void> {
    return this.onlineInvoke('cancelSync', { projectId: id });
  }

  /** Gets the status of the background job that is applying a draft, as returned by applying the draft. */
  onlineGetApplyPreTranslationStatus(jobId: string): Promise<DraftApplyJobStatus | undefined> {
    return this.onlineInvoke<DraftApplyJobStatus>('getApplyPreTranslationStatus', { jobId });
  }

  onlineApplyPreTranslationToProject(
    projectId: string,
    scriptureRange: string,
    targetProjectId: string,
    timestamp: Date
  ): Promise<string> {
    return this.onlineInvoke<string>('applyPreTranslationToProject', {
      projectId,
      scriptureRange,
      targetProjectId,
      timestamp: timestamp.toISOString()
    });
  }

  onlineSetPreTranslate(projectId: string, preTranslate: boolean): Promise<void> {
    return this.onlineInvoke<void>('setPreTranslate', {
      projectId,
      preTranslate
    });
  }

  onlineUpdateSettings(id: string, settings: SFProjectSettings): Promise<void> {
    return this.onlineInvoke('updateSettings', { projectId: id, settings });
  }

  async onlineIsAlreadyInvited(id: string, email: string): Promise<boolean> {
    return await this.onlineInvoke<boolean>('isAlreadyInvited', {
      projectId: id,
      email
    });
  }

  /** Get list of email addresses that have outstanding invitations on project.
   * Caller must be an admin on the project. */
  async onlineInvitedUsers(projectId: string): Promise<InviteeStatus[]> {
    return await this.onlineInvoke<InviteeStatus[]>('invitedUsers', {
      projectId
    });
  }

  /** Get added into project with specified shareKey code. */
  async onlineJoinWithShareKey(shareKey: string): Promise<string> {
    return await this.onlineInvoke<string>('joinWithShareKey', { shareKey });
  }

  onlineInvite(id: string, email: string, locale: string, role: string): Promise<string> {
    return this.onlineInvoke('invite', { projectId: id, email, locale, role });
  }

  async onlineUninviteUser(projectId: string, emailToUninvite: string): Promise<string> {
    return await this.onlineInvoke<string>('uninviteUser', {
      projectId,
      emailToUninvite
    });
  }

  async onlineIsSourceProject(projectId: string): Promise<boolean> {
    return await this.onlineInvoke<boolean>('isSourceProject', {
      projectId
    });
  }

  async onlineGetLinkSharingKey(
    projectId: string,
    role: SFProjectRole,
    shareLinkType: ShareLinkType,
    daysBeforeExpiration: number
  ): Promise<string> {
    return await this.onlineInvoke<string>('linkSharingKey', {
      projectId,
      role,
      shareLinkType,
      daysBeforeExpiration
    });
  }

  async onlineReserveLinkSharingKey(shareKey: string, daysBeforeExpiration: number): Promise<void> {
    await this.onlineInvoke<void>('reserveLinkSharingKey', { shareKey, daysBeforeExpiration });
  }

  transceleratorQuestions(projectId: string, cancel: Subject<void>): RetryingRequest<TransceleratorQuestion[]> {
    return this.onlineRetryInvoke<TransceleratorQuestion[]>('transceleratorQuestions', cancel, { projectId });
  }

  async onlineSetRoleProjectPermissions(projectId: string, role: string, permissions: string[]): Promise<void> {
    return await this.onlineInvoke<void>('setRoleProjectPermissions', {
      projectId,
      role,
      permissions
    });
  }

  async onlineSetUserProjectPermissions(projectId: string, userId: string, permissions: string[]): Promise<void> {
    return await this.onlineInvoke<void>('setUserProjectPermissions', {
      projectId,
      userId,
      permissions
    });
  }

  async onlineCreateAudioTimingData(
    projectId: string,
    book: number,
    chapter: number,
    timingData: AudioTiming[],
    audioUrl: string
  ): Promise<void> {
    return await this.onlineInvoke('createAudioTimingData', {
      projectId,
      book,
      chapter,
      timingData,
      audioUrl
    });
  }

  async onlineDeleteAudioTimingData(projectId: string, book: number, chapter: number): Promise<void> {
    return await this.onlineInvoke('deleteAudioTimingData', {
      projectId,
      book,
      chapter
    });
  }

  async onlineSetServalConfig(projectId: string, servalConfig: string | null | undefined): Promise<void> {
    return await this.onlineInvoke<void>('setServalConfig', {
      projectId,
      servalConfig
    });
  }

  async onlineSetDraftSources(
    projectId: string,
    draftingSourcesParatextIds: string[],
    trainingSourcesParatextIds: string[]
  ): Promise<void> {
    return await this.onlineInvoke<void>('setDraftSources', {
      projectId,
      draftingSourcesParatextIds,
      trainingSourcesParatextIds
    });
  }

  onlineUpdateDraftSources(projectId: string, draftSourceConfiguration: DraftSourceConfiguration): Promise<void> {
    return this.onlineInvoke<void>('updateDraftSources', {
      projectId,
      draftSourceConfiguration
    });
  }

  async onlineSetUsfmConfig(projectId: string, config: DraftUsfmConfig): Promise<void> {
    return await this.onlineInvoke<void>('setUsfmConfig', {
      projectId,
      config
    });
  }

  async onlineSetIsValid(projectId: string, book: number, chapter: number, isValid: boolean): Promise<void> {
    return await this.onlineInvoke('setIsValid', {
      projectId,
      book,
      chapter,
      isValid
    });
  }

  async onlineEventMetrics(projectId: string, pageIndex: number, pageSize: number): Promise<QueryResults<EventMetric>> {
    return await this.onlineInvoke<QueryResults<EventMetric>>('eventMetrics', { projectId, pageIndex, pageSize });
  }

  async onlineSyncMetrics(
    projectId: string,
    pageIndex: number,
    pageSize: number
  ): Promise<QueryResults<SyncMetricsDisplay>> {
    return await this.onlineInvoke<QueryResults<SyncMetricsDisplay>>('syncMetrics', { projectId, pageIndex, pageSize });
  }

  async onlineAllEventMetricsForConstructingDraftJobs(
    eventTypes: string[],
    projectId?: string,
    startDate?: Date,
    endDate?: Date
  ): Promise<QueryResults<EventMetric>> {
    const params: any = {
      projectId: projectId ?? null,
      scopes: [3], // Drafting scope
      eventTypes
    };

    if (startDate != null && endDate != null) {
      params.fromDate = startDate.toISOString();
      params.toDate = endDate.toISOString();
    }

    return await this.onlineInvoke<QueryResults<EventMetric>>('eventMetrics', params);
  }

  /** Gets project progress by calling the backend aggregation endpoint. */
  async getProjectProgress(projectId: string): Promise<BookProgressWithChapterProgress[]> {
    return await this.onlineInvoke<BookProgressWithChapterProgress[]>('getProjectProgress', { projectId });
  }

  async onlineAddUserFeedback(projectId: string, feedbackParams: UserFeedbackParams): Promise<void> {
    return await this.onlineInvoke('addUserFeedback', { projectId, feedbackParams });
  }

  onlineSetAvailableDraftingEngines(projectId: string, draftingEngines: DraftingEngine[]): Promise<void> {
    return this.onlineInvoke('setAvailableDraftingEngines', {
      projectId,
      draftingEngines
    });
  }

  onlineSetDraftingEngine(projectId: string, draftingEngine: DraftingEngine): Promise<void> {
    return this.onlineInvoke('setDraftingEngine', {
      projectId,
      draftingEngine
    });
  }

  /**
   * Saves the parts of `availability` that differ from `previous` to the project. The available engines are saved
   * before the selected engine, because the server only accepts a selected engine that is available.
   *
   * DraftingEngineAvailabilityComponent does not call this itself. It only reports what the admin chose, because the
   * pages that show it save at different times: the Serval project page saves each change straight away, and the
   * onboarding request page saves when the request is approved. Those pages call this, and it lives here so that the
   * way to save the component's value is found beside the component.
   */
  async saveDraftingEngineAvailability(
    projectId: string,
    previous: DraftingEngineAvailability,
    availability: DraftingEngineAvailability
  ): Promise<void> {
    if (!isEqual(previous.availableEngines, availability.availableEngines)) {
      await this.onlineSetAvailableDraftingEngines(projectId, availability.availableEngines);
    }
    if (previous.selectedEngine !== availability.selectedEngine) {
      await this.onlineSetDraftingEngine(projectId, availability.selectedEngine);
    }
  }
}
