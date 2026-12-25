import { HttpClient } from '@angular/common/http';
import { Injectable } from '@angular/core';
import { SFProjectProfile } from 'realtime-server/lib/esm/scriptureforge/models/sf-project';
import { lastValueFrom, Observable } from 'rxjs';
import { CommandService } from 'xforge-common/command.service';
import { ProjectService } from 'xforge-common/project.service';
import { RealtimeService } from 'xforge-common/realtime.service';
import { RetryingRequestService } from 'xforge-common/retrying-request.service';
import { PARATEXT_API_NAMESPACE } from 'xforge-common/url-constants';
import { SFProjectProfileDoc } from '../core/models/sf-project-profile-doc';
import { SF_PROJECT_ROLES } from '../core/models/sf-project-role-info';

/** An organization that contributes to a project, as recorded in its Paratext Registry metadata. */
export interface ProjectContributor {
  organizationId: string;
  content: boolean;
  publication: boolean;
  management: boolean;
  qualityAssurance: boolean;
  finance: boolean;
}

/** The managing and other affiliated organizations of one project, as reported by the Paratext Registry. */
export interface ManagingOrganizationReportRow {
  sfProjectId: string;
  paratextId: string;
  shortName: string;
  name: string;
  draftingEnabled: boolean;
  managingOrganizationIds: string[];
  independentTranslatorProject: boolean | null;
  affiliationsRetrieved: boolean;
  rightsHolderIds: string[];
  rightsAdminId: string | null;
  contributors: ProjectContributor[];
  status: string;
}

/** The status of a background job that creates the managing organization report. */
export interface ManagingOrganizationReportJobStatus {
  finished: boolean;
  succeeded: boolean;
  report: { rows: ManagingOrganizationReportRow[] } | null;
}

const MANAGING_ORGANIZATION_REPORT_URL = `${PARATEXT_API_NAMESPACE}/managing-organization-report`;

@Injectable({
  providedIn: 'root'
})
export class ServalAdministrationService extends ProjectService<SFProjectProfile, SFProjectProfileDoc> {
  protected readonly collection = SFProjectProfileDoc.COLLECTION;

  constructor(
    realtimeService: RealtimeService,
    commandService: CommandService,
    protected readonly retryingRequestService: RetryingRequestService,
    private readonly httpClient: HttpClient
  ) {
    super(realtimeService, commandService, retryingRequestService, SF_PROJECT_ROLES);
  }

  /**
   * Downloads a project zip file as a blob
   * @param projectId The Scripture Forge project identifier.
   * @returns An observable.
   */
  downloadProject(projectId: string): Observable<Blob> {
    return this.httpClient.get(`${PARATEXT_API_NAMESPACE}/projects/${projectId}/download`, {
      responseType: 'blob' // Set responseType to 'blob' to handle binary data
    });
  }

  /**
   * Starts a background job that looks up the managing organization of each project, excluding Paratext resources.
   * @returns A promise containing the background job identifier.
   */
  startManagingOrganizationReport(): Promise<string> {
    // The job id is returned as plain text
    return lastValueFrom(this.httpClient.post(MANAGING_ORGANIZATION_REPORT_URL, null, { responseType: 'text' }));
  }

  /**
   * Gets the status of a managing organization report job, including the report once it has finished.
   * @param jobId The background job identifier.
   * @returns A promise containing the job status.
   */
  getManagingOrganizationReportStatus(jobId: string): Promise<ManagingOrganizationReportJobStatus> {
    return lastValueFrom(
      this.httpClient.get<ManagingOrganizationReportJobStatus>(
        `${MANAGING_ORGANIZATION_REPORT_URL}/${encodeURIComponent(jobId)}`
      )
    );
  }

  /**
   * Starts a job to retrieve the pre-translation status for a project.
   * @param projectId The Scripture Forge project identifier.
   * @returns An promise.
   */
  onlineRetrievePreTranslationStatus(projectId: string): Promise<void> {
    return this.onlineInvoke<void>('retrievePreTranslationStatus', { projectId });
  }

  /**
   * Gets a project document by its Paratext ID.
   * @param paratextId The Paratext project identifier.
   * @returns A promise containing the project document, or undefined if not found.
   */
  async getByParatextId(paratextId: string): Promise<SFProjectProfileDoc | undefined> {
    const query = await this.realtimeService.onlineQuery<SFProjectProfileDoc>(SFProjectProfileDoc.COLLECTION, {
      paratextId
    });
    return query.docs.length > 0 ? query.docs[0] : undefined;
  }
}
