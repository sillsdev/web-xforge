using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Hangfire;
using Microsoft.Extensions.Logging;
using SIL.XForge.DataAccess;
using SIL.XForge.Models;
using SIL.XForge.Realtime;
using SIL.XForge.Scripture.Models;
using SIL.XForge.Services;
using SIL.XForge.Utils;

namespace SIL.XForge.Scripture.Services;

/// <inheritdoc />
public class ManagingOrganizationReportService(
    IBackgroundJobClient backgroundJobClient,
    IHangfireJobService hangfireJobService,
    ILogger<ManagingOrganizationReportService> logger,
    IParatextService paratextService,
    IRealtimeService realtimeService,
    IRepository<UserSecret> userSecrets
) : IManagingOrganizationReportService
{
    /// <summary>
    /// The order in which project members are tried. Administrators are tried first, as they are the most likely to
    /// be registered members of the project in the Registry.
    /// </summary>
    private static readonly string[] MemberRoleOrder =
    [
        SFProjectRole.Administrator,
        SFProjectRole.Translator,
        SFProjectRole.Consultant,
        SFProjectRole.PTObserver,
    ];

    public string StartReport(string curUserId, string[] systemRoles)
    {
        EnsureIsAdministrator(systemRoles);
        return backgroundJobClient.Enqueue<IManagingOrganizationReportService>(r =>
            r.CreateReportAsync(curUserId, CancellationToken.None)
        );
    }

    public async Task<ManagingOrganizationReport> CreateReportAsync(string curUserId, CancellationToken token)
    {
        // This covers every project, with a Registry call per member tried, so the job can run for a long time
        List<SFProject> projects = [.. realtimeService.QuerySnapshots<SFProject>().OrderBy(p => p.ShortName)];
        int projectCount = projects.Count;
        logger.LogInformation(
            "User {UserId} started a managing organization report for {Count} projects",
            curUserId,
            projectCount
        );

        var report = new ManagingOrganizationReport();
        foreach (SFProject project in projects)
        {
            token.ThrowIfCancellationRequested();

            // Resources have no managing organization
            if (paratextService.IsResource(project.ParatextId))
            {
                continue;
            }

            report.Rows.Add(await GetReportRowAsync(project, token));
        }

        int foundCount = report.Rows.Count(r => r.Status == ManagingOrganizationLookupStatus.Found);
        int rowCount = report.Rows.Count;
        logger.LogInformation(
            "Managing organization report finished: {Found} of {Count} projects found",
            foundCount,
            rowCount
        );
        return report;
    }

    public ManagingOrganizationReportJobStatus GetReportStatus(string curUserId, string[] systemRoles, string jobId)
    {
        EnsureIsAdministrator(systemRoles);

        HangfireJobInfo<ManagingOrganizationReport>? jobInfo =
            hangfireJobService.GetJobInfo<ManagingOrganizationReport>(jobId);
        if (jobInfo?.MethodName != nameof(CreateReportAsync) || jobInfo.Arguments.Count == 0)
        {
            throw new DataNotFoundException("The job does not exist.");
        }

        // Only allow the user who started the job to see the report
        if (jobInfo.Arguments[0] as string != curUserId)
        {
            throw new ForbiddenException();
        }

        return jobInfo.State switch
        {
            BackgroundJobState.Succeeded => new ManagingOrganizationReportJobStatus
            {
                Finished = true,
                Succeeded = true,
                Report = jobInfo.Result,
            },
            BackgroundJobState.Failed or BackgroundJobState.Deleted => new ManagingOrganizationReportJobStatus
            {
                Finished = true,
            },
            _ => new ManagingOrganizationReportJobStatus { Finished = false },
        };
    }

    private async Task<ManagingOrganizationReportRow> GetReportRowAsync(SFProject project, CancellationToken token)
    {
        var row = new ManagingOrganizationReportRow
        {
            SFProjectId = project.Id,
            ParatextId = project.ParatextId,
            ShortName = project.ShortName,
            Name = project.Name,
            DraftingEnabled = project.TranslateConfig.PreTranslate,
        };

        List<UserSecret> members = await GetMembersWithParatextLoginAsync(project, token);
        if (members.Count == 0)
        {
            row.Status = ManagingOrganizationLookupStatus.NoMemberWithLogin;
            return row;
        }

        // The Registry returns every managing organization whichever member asks, so the first member whose lookup
        // succeeds is enough
        bool everyLookupWasNotFound = true;
        foreach (UserSecret member in members)
        {
            try
            {
                ManagingParty managingParty = await paratextService.GetManagingPartyAsync(
                    member,
                    project.ParatextId,
                    token
                );
                row.ManagingOrganizationIds = [.. managingParty.OrganizationIds];
                row.IndependentTranslatorProject = managingParty.IndependentTranslatorProject;
                row.Status = ManagingOrganizationLookupStatus.Found;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // The member's login may have expired, or they may not be a member of the project in the Registry.
                // Try the next member.
                everyLookupWasNotFound &= e is HttpRequestException { StatusCode: HttpStatusCode.NotFound };
                string errorType = e.GetType().Name;
                logger.LogInformation(
                    "Could not get the managing organization of project {ProjectId} as user {UserId}: {Error}",
                    project.Id,
                    member.Id,
                    errorType
                );
                continue;
            }

            await AddAffiliationsAsync(row, member, project, token);
            return row;
        }

        row.Status = everyLookupWasNotFound
            ? ManagingOrganizationLookupStatus.NotInRegistry
            : ManagingOrganizationLookupStatus.Failed;
        return row;
    }

    /// <summary>
    /// Adds the project's other affiliated organizations to the row. A failure here does not affect the managing
    /// organizations already found, so it is only recorded in
    /// <see cref="ManagingOrganizationReportRow.AffiliationsRetrieved"/>.
    /// </summary>
    private async Task AddAffiliationsAsync(
        ManagingOrganizationReportRow row,
        UserSecret member,
        SFProject project,
        CancellationToken token
    )
    {
        try
        {
            ProjectAffiliations affiliations = await paratextService.GetProjectAffiliationsAsync(
                member,
                project.ParatextId,
                token
            );
            row.RightsHolderIds = [.. affiliations.RightsHolderIds];
            row.RightsAdminId = affiliations.RightsAdminId;
            row.Contributors = [.. affiliations.Contributors];
            row.AffiliationsRetrieved = true;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            string errorType = e.GetType().Name;
            logger.LogInformation(
                "Could not get the affiliated organizations of project {ProjectId} as user {UserId}: {Error}",
                project.Id,
                member.Id,
                errorType
            );
        }
    }

    private async Task<List<UserSecret>> GetMembersWithParatextLoginAsync(SFProject project, CancellationToken token)
    {
        IEnumerable<string> memberIds = project
            .UserRoles.Where(ur => MemberRoleOrder.Contains(ur.Value))
            .OrderBy(ur => Array.IndexOf(MemberRoleOrder, ur.Value))
            .Select(ur => ur.Key);

        List<UserSecret> members = [];
        foreach (string memberId in memberIds)
        {
            Attempt<UserSecret?> attempt = await userSecrets.TryGetAsync(memberId, token);
            if (attempt.TryResult(out UserSecret? userSecret) && userSecret.ParatextTokens != null)
            {
                members.Add(userSecret);
            }
        }

        return members;
    }

    private static void EnsureIsAdministrator(string[] systemRoles)
    {
        if (!(systemRoles.Contains(SystemRole.SystemAdmin) || systemRoles.Contains(SystemRole.ServalAdmin)))
        {
            throw new ForbiddenException();
        }
    }
}
