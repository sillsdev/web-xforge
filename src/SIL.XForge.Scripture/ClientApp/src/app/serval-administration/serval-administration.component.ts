import { Component, OnInit } from '@angular/core';
import { MatTab, MatTabContent, MatTabGroup } from '@angular/material/tabs';
import { ActivatedRoute, Router } from '@angular/router';
import { MobileNotSupportedComponent } from '../shared/mobile-not-supported/mobile-not-supported.component';
import { DraftJobsComponent } from './draft-jobs.component';
import { ManagingOrganizationReportComponent } from './managing-organization-report.component';
import { OnboardingRequestsComponent } from './onboarding-requests/onboarding-requests.component';
import { ServalBuildsComponent } from './serval-builds.component';
import { ServalProjectsComponent } from './serval-projects.component';

/**
 * Represents the possible valid query params for the Serval Administration page
 */
export interface ServalAdminParams {
  tab?: string;
  q?: string;
  projectId?: string;
}

/**
 * Main serval administration component with tabbed interface.
 * Supports URL parameters for filtering by project ID and selecting specific tabs.
 */
@Component({
  selector: 'app-serval-administration',
  templateUrl: './serval-administration.component.html',
  styleUrls: ['./serval-administration.component.scss'],
  imports: [
    ServalProjectsComponent,
    MobileNotSupportedComponent,
    DraftJobsComponent,
    OnboardingRequestsComponent,
    ServalBuildsComponent,
    ManagingOrganizationReportComponent,
    MatTabGroup,
    MatTab,
    MatTabContent
  ]
})
export class ServalAdministrationComponent implements OnInit {
  selectedTabIndex = 0;

  constructor(
    private readonly route: ActivatedRoute,
    private readonly router: Router
  ) {}

  private readonly availableTabs = [
    'projects',
    'draft-jobs',
    'serval-builds',
    'onboarding-requests',
    'managing-organizations'
  ];

  ngOnInit(): void {
    this.route.queryParams.subscribe(params => {
      const tab = params['tab'];
      this.selectedTabIndex = this.availableTabs.includes(tab) ? this.availableTabs.indexOf(tab) : 0;
    });
  }

  onTabChange(index: number): void {
    this.selectedTabIndex = index;

    void this.router.navigate([], {
      relativeTo: this.route,
      queryParams: { tab: this.availableTabs[index] },
      queryParamsHandling: 'merge'
    });
  }
}
