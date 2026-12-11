import { Component, OnDestroy } from '@angular/core';
import { MatButton } from '@angular/material/button';
import { MatProgressSpinner } from '@angular/material/progress-spinner';
import { saveAs } from 'file-saver';
import Papa from 'papaparse';
import {
  ManagingOrganizationReportRow,
  ProjectContributor,
  ServalAdministrationService
} from './serval-administration.service';

/** How often to check whether the report has finished. */
export const REPORT_POLL_INTERVAL_MS = 10_000;

/**
 * Creates a spreadsheet of the Paratext Registry managing organization of each project, excluding Paratext resources.
 * The organization names are not included, as Scripture Forge cannot read them; the Paratext team maps the ids.
 */
@Component({
  selector: 'app-managing-organization-report',
  templateUrl: './managing-organization-report.component.html',
  styleUrls: ['./managing-organization-report.component.scss'],
  imports: [MatButton, MatProgressSpinner]
})
export class ManagingOrganizationReportComponent implements OnDestroy {
  state: 'idle' | 'running' | 'finished' | 'failed' = 'idle';
  rows: ManagingOrganizationReportRow[] = [];
  private pollTimer?: ReturnType<typeof setTimeout>;

  constructor(private readonly servalAdministrationService: ServalAdministrationService) {}

  get foundCount(): number {
    return this.rows.filter(r => r.status === 'found').length;
  }

  /** The number of distinct organization ids in the report, which the Paratext team maps to names. */
  get organizationCount(): number {
    return new Set(
      this.rows.flatMap(r => [
        ...r.managingOrganizationIds,
        ...r.rightsHolderIds,
        ...(r.rightsAdminId == null ? [] : [r.rightsAdminId]),
        ...r.contributors.map(c => c.organizationId)
      ])
    ).size;
  }

  ngOnDestroy(): void {
    clearTimeout(this.pollTimer);
  }

  async createReport(): Promise<void> {
    this.state = 'running';
    this.rows = [];
    try {
      const jobId: string = await this.servalAdministrationService.startManagingOrganizationReport();
      this.schedulePoll(jobId);
    } catch {
      this.state = 'failed';
    }
  }

  downloadCsv(): void {
    const csv: string = Papa.unparse(this.csvRows());
    const date: string = new Date().toISOString().slice(0, 10);
    saveAs(new Blob([csv], { type: 'text/csv;charset=utf-8' }), `managing_organizations_${date}.csv`);
  }

  /** The report rows, flattened into spreadsheet columns. */
  csvRows(): Record<string, string | boolean>[] {
    return this.rows.map(r => ({
      sfProjectId: r.sfProjectId,
      paratextId: r.paratextId,
      shortName: r.shortName,
      name: r.name,
      draftingEnabled: r.draftingEnabled,
      managingOrganizationIds: r.managingOrganizationIds.join(';'),
      independentTranslatorProject: r.independentTranslatorProject ?? '',
      affiliationsRetrieved: r.affiliationsRetrieved,
      rightsHolderIds: r.rightsHolderIds.join(';'),
      rightsAdminId: r.rightsAdminId ?? '',
      financeContributorIds: r.contributors
        .filter(c => c.finance)
        .map(c => c.organizationId)
        .join(';'),
      contributors: r.contributors.map(formatContributor).join(';'),
      status: r.status
    }));
  }

  private schedulePoll(jobId: string): void {
    this.pollTimer = setTimeout(() => void this.poll(jobId), REPORT_POLL_INTERVAL_MS);
  }

  private async poll(jobId: string): Promise<void> {
    try {
      const status = await this.servalAdministrationService.getManagingOrganizationReportStatus(jobId);
      if (!status.finished) {
        this.schedulePoll(jobId);
        return;
      }
      if (!status.succeeded || status.report == null) {
        this.state = 'failed';
        return;
      }
      this.rows = status.report.rows;
      this.state = 'finished';
      this.downloadCsv();
    } catch {
      this.state = 'failed';
    }
  }
}

/**
 * Formats a contributor as its organization id followed by every contribution flag marked yes or no, e.g.
 * "org01 (content: no, publication: no, management: yes, qa: no, finance: yes)".
 */
function formatContributor(contributor: ProjectContributor): string {
  const yesNo = (value: boolean): string => (value ? 'yes' : 'no');
  const flags: string[] = [
    `content: ${yesNo(contributor.content)}`,
    `publication: ${yesNo(contributor.publication)}`,
    `management: ${yesNo(contributor.management)}`,
    `qa: ${yesNo(contributor.qualityAssurance)}`,
    `finance: ${yesNo(contributor.finance)}`
  ];
  return `${contributor.organizationId} (${flags.join(', ')})`;
}
