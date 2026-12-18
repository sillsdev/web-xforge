import { CdkScrollable } from '@angular/cdk/scrolling';
import { AsyncPipe } from '@angular/common';
import { HttpErrorResponse, HttpStatusCode } from '@angular/common/http';
import { Component, DestroyRef, Inject, OnInit } from '@angular/core';
import { FormControl, FormGroup, FormsModule, ReactiveFormsModule, Validators } from '@angular/forms';
import { MatButton } from '@angular/material/button';
import {
  MAT_DIALOG_DATA,
  MatDialogActions,
  MatDialogContent,
  MatDialogRef,
  MatDialogTitle
} from '@angular/material/dialog';
import { MatProgressBar } from '@angular/material/progress-bar';
import { TranslocoModule } from '@ngneat/transloco';
import { map, repeat, take, timer } from 'rxjs';
import { AuthService } from 'xforge-common/auth.service';
import { OnlineStatusService } from 'xforge-common/online-status.service';
import { SFUserProjectsService } from 'xforge-common/user-projects.service';
import { filterNullish, quietTakeUntilDestroyed } from 'xforge-common/util/rxjs-util';
import { ParatextProject } from '../../../../core/models/paratext-project';
import { SelectableProject } from '../../../../core/models/selectable-project';
import { SFProjectDoc } from '../../../../core/models/sf-project-doc';
import { ParatextService } from '../../../../core/paratext.service';
import { PermissionsService } from '../../../../core/permissions.service';
import { SFProjectService } from '../../../../core/sf-project.service';
import { ProjectSelectComponent } from '../../../../project-select/project-select.component';
import { SyncProgressComponent } from '../../../../sync/sync-progress/sync-progress.component';
import { NoticeComponent } from '../../../../shared/notice/notice.component';
export interface EditorTabAddResourceDialogData {
  excludedParatextIds: string[];
}

@Component({
  selector: 'app-editor-tab-add-resource-dialog',
  templateUrl: './editor-tab-add-resource-dialog.component.html',
  styleUrls: ['./editor-tab-add-resource-dialog.component.scss'],
  imports: [
    MatProgressBar,
    SyncProgressComponent,
    TranslocoModule,
    MatDialogTitle,
    CdkScrollable,
    MatDialogContent,
    FormsModule,
    ReactiveFormsModule,
    ProjectSelectComponent,
    MatDialogActions,
    MatButton,
    AsyncPipe,
    NoticeComponent
  ]
})
export class EditorTabAddResourceDialogComponent implements OnInit {
  projects?: ParatextProject[];
  resources?: SelectableProject[];

  selectedProjectDoc?: SFProjectDoc;

  projectLoadingFailed = false;
  resourceLoadingFailed = false;
  requestedParatextCredentialUpdate = false;

  isLoading = false;
  isSyncActive = false;
  projectFetchFailed = false;
  syncFailed = false;

  // Placed after 'Loading' when syncing
  animatedEllipsis$ = timer(500, 300).pipe(
    quietTakeUntilDestroyed(this.destroyRef),
    map(i => '.'.repeat(i % 4)),
    take(4),
    repeat()
  );

  form = new FormGroup({
    sourceParatextId: new FormControl<string | undefined>(undefined, Validators.required)
  });

  constructor(
    private readonly destroyRef: DestroyRef,
    private readonly authService: AuthService,
    readonly onlineStatus: OnlineStatusService,
    private readonly paratextService: ParatextService,
    private readonly projectService: SFProjectService,
    private readonly permissionsService: PermissionsService,
    private readonly userProjectsService: SFUserProjectsService,
    private readonly dialogRef: MatDialogRef<EditorTabAddResourceDialogComponent, SFProjectDoc>,
    @Inject(MAT_DIALOG_DATA) readonly dialogData: EditorTabAddResourceDialogData
  ) {
    // Refresh the cached projects when the user's project subscription changes
    this.userProjectsService.projectDocs$
      .pipe(filterNullish(), quietTakeUntilDestroyed(this.destroyRef))
      .subscribe(async () => {
        if (this.isLoading) return;
        await this.getProjectsAndResources();
      });
  }

  get appOnline(): boolean {
    return this.onlineStatus.isOnline && this.onlineStatus.isBrowserOnline;
  }

  ngOnInit(): void {
    void this.getProjectsAndResources();
  }

  onProjectSelected(_selectableProject: SelectableProject): void {
    this.resetErrors();
  }

  async confirmSelection(): Promise<void> {
    this.resetErrors();
    const paratextId: string | null | undefined = this.form.value.sourceParatextId;

    try {
      if (paratextId != null) {
        this.isLoading = true;

        // If the Paratext project has a SF project id, add the user to that project if they are not already
        const project = this.projects?.find(p => p.paratextId === paratextId);
        if (!this.appOnline) {
          return;
        }
        if (project?.projectId != null) {
          // Add the user to the project if they are not already connected to it
          if (!project.isConnected) {
            await this.projectService.onlineAddCurrentUser(project.projectId);
          }
          this.selectedProjectDoc =
            project?.projectId != null ? await this.projectService.get(project.projectId) : undefined;
        } else {
          // Load the project or resource, creating it if it is not present
          const projectId: string | undefined = this.appOnline
            ? await this.projectService.onlineCreateResourceProject(paratextId)
            : undefined;
          this.selectedProjectDoc =
            projectId != null && this.appOnline ? await this.projectService.get(projectId) : undefined;
        }

        if (this.selectedProjectDoc != null) {
          if (this.permissionsService.canSync(this.selectedProjectDoc)) {
            if (!this.selectedProjectDoc.data?.texts.length) {
              this.isSyncActive = true;
              await this.projectService.onlineSync(this.selectedProjectDoc.id);
            } else {
              this.projectService
                .onlineSync(this.selectedProjectDoc.id)
                .catch(_ => console.warn('Syncing to resource project failed'));
              this.dialogRef.close(this.selectedProjectDoc);
            }
          } else {
            this.dialogRef.close(this.selectedProjectDoc);
          }
        } else {
          this.projectFetchFailed = true;
        }
      }
    } catch {
      try {
        if (this.appOnline) {
          this.isSyncActive = false;
          this.syncFailed = true;
          this.cancelSync();
        }
      } catch {}
    } finally {
      if (!this.appOnline) {
        this.syncFailed = true;
        this.isSyncActive = false;
      }

      this.isLoading = false;
    }
  }

  onCancel(): void {
    this.cancelSync();

    // Return undefined to cancel tab creation
    this.dialogRef.close(undefined);
  }

  onSyncProgress(isActive: boolean): void {
    this.isSyncActive = isActive;

    // Wait for sync to complete before closing dialog
    if (!isActive && this.selectedProjectDoc?.data?.texts?.length) {
      this.dialogRef.close(this.selectedProjectDoc);
    }
  }

  private async getProjectsAndResources(): Promise<void> {
    this.isLoading = true;

    let paratextTokenExpired = false;
    await Promise.all([
      this.paratextService
        .getProjects()
        .then(projects => {
          this.projectLoadingFailed = false;
          this.projects = this.filterConnectable(projects);
        })
        .catch(err => {
          this.projectLoadingFailed = true;
          if (err instanceof HttpErrorResponse && err.status === HttpStatusCode.Unauthorized) {
            paratextTokenExpired = true;
          }
        }),
      this.paratextService
        .getResources()
        .then(resources => {
          this.resourceLoadingFailed = false;
          this.resources = resources;
        })
        .catch(err => {
          this.resourceLoadingFailed = true;
          if (err instanceof HttpErrorResponse && err.status === HttpStatusCode.Unauthorized) {
            paratextTokenExpired = true;
          }
        })
    ]).then(() => {
      this.isLoading = false;

      // We only prompt the user once to refresh their Paratext tokens
      if (paratextTokenExpired && !this.requestedParatextCredentialUpdate) {
        this.authService.requestParatextCredentialUpdate();
        this.requestedParatextCredentialUpdate = true;
      }
    });
  }

  private cancelSync(): void {
    if (this.selectedProjectDoc?.id != null && this.isSyncActive) {
      void this.projectService.onlineCancelSync(this.selectedProjectDoc.id);
    }

    this.isSyncActive = false;
  }

  private resetErrors(): void {
    this.projectLoadingFailed = false;
    this.resourceLoadingFailed = false;
    this.projectFetchFailed = false;
    this.syncFailed = false;
  }

  /**
   * From the given paratext projects, returns those that either:
   * - already have a corresponding SF project
   * - or have current user as admin on the PT project
   */
  private filterConnectable(projects: ParatextProject[] | undefined): ParatextProject[] | undefined {
    return projects?.filter(project => project.projectId != null || project.isConnectable);
  }
}
