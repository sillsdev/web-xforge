import { ComponentFixture, fakeAsync, TestBed, tick } from '@angular/core/testing';
import { anything, mock, reset, verify, when } from 'ts-mockito';
import { configureTestingModule } from 'xforge-common/test-utils';
import { ManagingOrganizationReportComponent, REPORT_POLL_INTERVAL_MS } from './managing-organization-report.component';
import { ManagingOrganizationReportRow, ServalAdministrationService } from './serval-administration.service';

const mockedServalAdministrationService = mock(ServalAdministrationService);

describe('ManagingOrganizationReportComponent', () => {
  configureTestingModule(() => ({
    providers: [{ provide: ServalAdministrationService, useMock: mockedServalAdministrationService }]
  }));

  it('polls until the report has finished, then downloads it', fakeAsync(() => {
    const env = new TestEnvironment();
    when(mockedServalAdministrationService.getManagingOrganizationReportStatus('job01'))
      .thenResolve({ finished: false, succeeded: false, report: null })
      .thenResolve({ finished: true, succeeded: true, report: { rows: env.rows } });

    void env.component.createReport();
    tick();
    expect(env.component.state).toBe('running');

    tick(REPORT_POLL_INTERVAL_MS);
    expect(env.component.state).toBe('running');

    tick(REPORT_POLL_INTERVAL_MS);
    expect(env.component.state).toBe('finished');
    expect(env.component.foundCount).toBe(1);
    expect(env.component.organizationCount).toBe(4);
    expect(env.downloadSpy).toHaveBeenCalledTimes(1);
    verify(mockedServalAdministrationService.getManagingOrganizationReportStatus('job01')).twice();
  }));

  it('flattens affiliated organizations into spreadsheet columns', () => {
    const env = new TestEnvironment();
    env.component.rows = env.rows;

    const [found, failed] = env.component.csvRows();

    expect(found['managingOrganizationIds']).toBe('org01;org02');
    expect(found['rightsHolderIds']).toBe('org02');
    expect(found['rightsAdminId']).toBe('org02');
    expect(found['financeContributorIds']).toBe('org03');
    expect(found['contributors']).toBe(
      'org03 (content: no, publication: no, management: yes, qa: no, finance: yes);' +
        'org04 (content: no, publication: no, management: no, qa: no, finance: no)'
    );
    expect(found['draftingEnabled']).toBe(true);
    expect(failed['affiliationsRetrieved']).toBe(false);
    expect(failed['rightsAdminId']).toBe('');
    expect(failed['independentTranslatorProject']).toBe('');
  });

  it('shows a failure when the job fails', fakeAsync(() => {
    const env = new TestEnvironment();
    when(mockedServalAdministrationService.getManagingOrganizationReportStatus('job01')).thenResolve({
      finished: true,
      succeeded: false,
      report: null
    });

    void env.component.createReport();
    tick(REPORT_POLL_INTERVAL_MS);

    expect(env.component.state).toBe('failed');
    expect(env.downloadSpy).not.toHaveBeenCalled();
  }));

  it('shows a failure when the job cannot be started', fakeAsync(() => {
    const env = new TestEnvironment();
    when(mockedServalAdministrationService.startManagingOrganizationReport()).thenReject(new Error('Forbidden'));

    void env.component.createReport();
    tick();

    expect(env.component.state).toBe('failed');
    verify(mockedServalAdministrationService.getManagingOrganizationReportStatus(anything())).never();
  }));

  class TestEnvironment {
    readonly component: ManagingOrganizationReportComponent;
    readonly fixture: ComponentFixture<ManagingOrganizationReportComponent>;
    readonly downloadSpy: jasmine.Spy;
    readonly rows: ManagingOrganizationReportRow[] = [
      {
        sfProjectId: 'project01',
        paratextId: 'paratext01',
        shortName: 'P01',
        name: 'Project 01',
        draftingEnabled: true,
        managingOrganizationIds: ['org01', 'org02'],
        independentTranslatorProject: false,
        affiliationsRetrieved: true,
        rightsHolderIds: ['org02'],
        rightsAdminId: 'org02',
        contributors: [
          {
            organizationId: 'org03',
            content: false,
            publication: false,
            management: true,
            qualityAssurance: false,
            finance: true
          },
          {
            organizationId: 'org04',
            content: false,
            publication: false,
            management: false,
            qualityAssurance: false,
            finance: false
          }
        ],
        status: 'found'
      },
      {
        sfProjectId: 'project02',
        paratextId: 'paratext02',
        shortName: 'P02',
        name: 'Project 02',
        draftingEnabled: false,
        managingOrganizationIds: [],
        independentTranslatorProject: null,
        affiliationsRetrieved: false,
        rightsHolderIds: [],
        rightsAdminId: null,
        contributors: [],
        status: 'failed'
      }
    ];

    constructor() {
      reset(mockedServalAdministrationService);
      when(mockedServalAdministrationService.startManagingOrganizationReport()).thenResolve('job01');
      this.fixture = TestBed.createComponent(ManagingOrganizationReportComponent);
      this.component = this.fixture.componentInstance;
      this.downloadSpy = spyOn(this.component, 'downloadCsv');
      this.fixture.detectChanges();
    }
  }
});
