import { DestroyRef, Injectable } from '@angular/core';
import { BehaviorSubject, Observable } from 'rxjs';
import { quietTakeUntilDestroyed } from 'xforge-common/util/rxjs-util';
import { SFProjectProfileDoc } from '../app/core/models/sf-project-profile-doc';
import { SFProjectService } from '../app/core/sf-project.service';
import { compareProjectsForSorting } from '../app/shared/utils';
import { environment } from '../environments/environment';
import { AuthService, LoginResult } from './auth.service';
import { UserDoc } from './models/user-doc';
import { UserService } from './user.service';

/** Service that maintains an up-to-date set of SF project docs that the current user has access to. */
@Injectable({
  providedIn: 'root'
})
export class SFUserProjectsService {
  private _projectDocs: Map<string, SFProjectProfileDoc> = new Map();
  private _projectDocs$ = new BehaviorSubject<SFProjectProfileDoc[] | undefined>(undefined);

  constructor(
    private readonly userService: UserService,
    private readonly projectService: SFProjectService,
    private readonly authService: AuthService,
    private destroyRef: DestroyRef
  ) {
    void this.setup();
  }

  /** List of SF project docs the user is on. Or undefined if the information is not yet available. */
  get projectDocs$(): Observable<SFProjectProfileDoc[] | undefined> {
    return this._projectDocs$;
  }

  get projectDocs(): SFProjectProfileDoc[] | undefined {
    return this._projectDocs$.getValue();
  }

  private async setup(): Promise<void> {
    this.authService.loggedInState$
      .pipe(quietTakeUntilDestroyed(this.destroyRef))
      .subscribe(async (state: LoginResult) => {
        if (!state.loggedIn) {
          return;
        }
        const userDoc = await this.userService.getCurrentUser();
        void this.updateProjectList(userDoc);
        userDoc.remoteChanges$
          .pipe(quietTakeUntilDestroyed(this.destroyRef))
          .subscribe(() => void this.updateProjectList(userDoc));
      });
  }

  /** Updates our provided set of SF project docs for the current user based on the userdoc's list of SF projects the
   * user is on. */
  private async updateProjectList(userDoc: UserDoc): Promise<void> {
    const currentProjectIds: string[] = this.getProjectIds(userDoc);

    let removedProjectsCount = 0;
    for (const [id, projectDoc] of this._projectDocs) {
      if (!currentProjectIds.includes(id)) {
        removedProjectsCount++;
        void projectDoc.dispose();
        this._projectDocs.delete(id);
      }
    }

    const docFetchPromises: Promise<SFProjectProfileDoc>[] = [];
    for (const id of currentProjectIds) {
      if (!this._projectDocs.has(id)) {
        docFetchPromises.push(this.projectService.getProfile(id));
      }
    }

    if (removedProjectsCount === 0 && docFetchPromises.length === 0) {
      if (currentProjectIds.length === 0) {
        // Provide an initial empty set of projects if the user has no projects.
        this._projectDocs$.next([]);
      }
      return;
    }

    const newProjectDocs: SFProjectProfileDoc[] = await Promise.all(docFetchPromises);
    // The user may have been removed from a project while its doc was being fetched. The update triggered by that removal
    // could not remove the project from the list, because it was not in the list yet.
    const latestProjectIds: string[] = this.getProjectIds(userDoc);
    for (const newProjectDoc of newProjectDocs) {
      if (latestProjectIds.includes(newProjectDoc.id)) {
        this._projectDocs.set(newProjectDoc.id, newProjectDoc);
      } else {
        void newProjectDoc.dispose();
      }
    }
    const projects = Array.from(this._projectDocs.values()).sort((a, b) =>
      a.data == null || b.data == null ? 0 : compareProjectsForSorting(a.data, b.data)
    );
    this._projectDocs$.next(projects);
  }

  private getProjectIds(userDoc: UserDoc): string[] {
    return userDoc.data?.sites[environment.siteId].projects ?? [];
  }
}
