using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using NUnit.Framework;
using SIL.XForge.DataAccess;
using SIL.XForge.Models;
using SIL.XForge.Realtime;
using SIL.XForge.Scripture.Models;
using SIL.XForge.Scripture.Realtime;
using SIL.XForge.Services;

namespace SIL.XForge.Scripture.Services;

[TestFixture]
public class ManagingOrganizationReportServiceTests
{
    private const string HangfireJobId = "job01";
    private const string Admin01 = "admin01";
    private const string User01 = "user01";
    private const string User02 = "user02";
    private const string User03 = "user03";
    private const string Project01 = "project01";
    private const string Project02 = "project02";
    private const string ParatextId01 = "paratext01";
    private const string ParatextId02 = "paratext02";
    private const string Org01 = "org01";
    private const string Org02 = "org02";
    private const string Org03 = "org03";
    private static readonly string[] AdminRoles = [SystemRole.ServalAdmin];

    [Test]
    public void StartReport_NotAnAdministrator()
    {
        var env = new TestEnvironment();

        // SUT
        Assert.Throws<ForbiddenException>(() => env.Service.StartReport(Admin01, [SystemRole.User]));
    }

    [Test]
    public void StartReport_Administrator()
    {
        var env = new TestEnvironment();

        // SUT
        string jobId = env.Service.StartReport(Admin01, AdminRoles);

        Assert.AreEqual(HangfireJobId, jobId);
        env.BackgroundJobClient.Received(1).Create(Arg.Any<Job>(), Arg.Any<IState>());
    }

    [Test]
    public async Task CreateReportAsync_Found()
    {
        var env = new TestEnvironment();
        env.ParatextService.GetManagingPartyAsync(Arg.Any<UserSecret>(), ParatextId01, Arg.Any<CancellationToken>())
            .Returns(new ManagingParty([Org01], false));

        // SUT
        ManagingOrganizationReport report = await env.Service.CreateReportAsync(Admin01, CancellationToken.None);

        ManagingOrganizationReportRow row = TestEnvironment.GetRow(report, Project01);
        Assert.AreEqual(Project01, row.SFProjectId);
        Assert.AreEqual(ParatextId01, row.ParatextId);
        Assert.AreEqual(new[] { Org01 }, row.ManagingOrganizationIds);
        Assert.IsFalse(row.IndependentTranslatorProject);
        Assert.AreEqual(ManagingOrganizationLookupStatus.Found, row.Status);

        // The administrator is tried before the translator
        await env
            .ParatextService.Received(1)
            .GetManagingPartyAsync(Arg.Is<UserSecret>(u => u.Id == User02), ParatextId01, Arg.Any<CancellationToken>());
        await env
            .ParatextService.DidNotReceive()
            .GetManagingPartyAsync(Arg.Is<UserSecret>(u => u.Id == User01), ParatextId01, Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task CreateReportAsync_AddsAffiliations()
    {
        var env = new TestEnvironment();
        env.ParatextService.GetManagingPartyAsync(Arg.Any<UserSecret>(), ParatextId01, Arg.Any<CancellationToken>())
            .Returns(new ManagingParty([Org01], false));
        env.ParatextService.GetProjectAffiliationsAsync(
                Arg.Is<UserSecret>(u => u.Id == User02),
                ParatextId01,
                Arg.Any<CancellationToken>()
            )
            .Returns(
                new ProjectAffiliations(
                    [Org02],
                    Org02,
                    [new ProjectContributor { OrganizationId = Org03, Finance = true }]
                )
            );

        // SUT
        ManagingOrganizationReport report = await env.Service.CreateReportAsync(Admin01, CancellationToken.None);

        ManagingOrganizationReportRow row = TestEnvironment.GetRow(report, Project01);
        Assert.IsTrue(row.AffiliationsRetrieved);
        Assert.AreEqual(new[] { Org02 }, row.RightsHolderIds);
        Assert.AreEqual(Org02, row.RightsAdminId);
        ProjectContributor contributor = row.Contributors.Single();
        Assert.AreEqual(Org03, contributor.OrganizationId);
        Assert.IsTrue(contributor.Finance);
        Assert.IsFalse(contributor.Content);
    }

    [Test]
    public async Task CreateReportAsync_AffiliationsFailure()
    {
        var env = new TestEnvironment();
        env.ParatextService.GetManagingPartyAsync(Arg.Any<UserSecret>(), ParatextId01, Arg.Any<CancellationToken>())
            .Returns(new ManagingParty([Org01], false));
        env.ParatextService.GetProjectAffiliationsAsync(
                Arg.Any<UserSecret>(),
                ParatextId01,
                Arg.Any<CancellationToken>()
            )
            .Throws(new HttpRequestException("Forbidden", null, HttpStatusCode.Forbidden));

        // SUT
        ManagingOrganizationReport report = await env.Service.CreateReportAsync(Admin01, CancellationToken.None);

        // The managing organizations are still reported, and other members are not tried
        ManagingOrganizationReportRow row = TestEnvironment.GetRow(report, Project01);
        Assert.AreEqual(ManagingOrganizationLookupStatus.Found, row.Status);
        Assert.AreEqual(new[] { Org01 }, row.ManagingOrganizationIds);
        Assert.IsFalse(row.AffiliationsRetrieved);
        Assert.IsEmpty(row.Contributors);
        await env
            .ParatextService.Received(1)
            .GetManagingPartyAsync(Arg.Any<UserSecret>(), ParatextId01, Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task CreateReportAsync_IncludesProjectsWithoutDrafting()
    {
        var env = new TestEnvironment();
        env.ParatextService.GetManagingPartyAsync(
                Arg.Any<UserSecret>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new ManagingParty([Org01], false));

        // SUT
        ManagingOrganizationReport report = await env.Service.CreateReportAsync(Admin01, CancellationToken.None);

        Assert.AreEqual(2, report.Rows.Count);
        Assert.IsTrue(TestEnvironment.GetRow(report, Project01).DraftingEnabled);
        ManagingOrganizationReportRow row = TestEnvironment.GetRow(report, Project02);
        Assert.IsFalse(row.DraftingEnabled);
        Assert.AreEqual(new[] { Org01 }, row.ManagingOrganizationIds);
        Assert.AreEqual(ManagingOrganizationLookupStatus.Found, row.Status);
        await env
            .ParatextService.Received(1)
            .GetManagingPartyAsync(Arg.Any<UserSecret>(), ParatextId02, Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task CreateReportAsync_SkipsResources()
    {
        var env = new TestEnvironment();
        env.ParatextService.IsResource(ParatextId02).Returns(true);
        env.ParatextService.GetManagingPartyAsync(
                Arg.Any<UserSecret>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(new ManagingParty([Org01], false));

        // SUT
        ManagingOrganizationReport report = await env.Service.CreateReportAsync(Admin01, CancellationToken.None);

        Assert.IsFalse(report.Rows.Any(r => r.SFProjectId == Project02));
        await env
            .ParatextService.DidNotReceive()
            .GetManagingPartyAsync(Arg.Any<UserSecret>(), ParatextId02, Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task CreateReportAsync_TriesTheNextMemberWhenALookupFails()
    {
        var env = new TestEnvironment();
        env.ParatextService.GetManagingPartyAsync(
                Arg.Is<UserSecret>(u => u.Id == User02),
                ParatextId01,
                Arg.Any<CancellationToken>()
            )
            .Throws(new HttpRequestException("Unauthorized", null, HttpStatusCode.Unauthorized));
        env.ParatextService.GetManagingPartyAsync(
                Arg.Is<UserSecret>(u => u.Id == User01),
                ParatextId01,
                Arg.Any<CancellationToken>()
            )
            .Returns(new ManagingParty([], true));

        // SUT
        ManagingOrganizationReport report = await env.Service.CreateReportAsync(Admin01, CancellationToken.None);

        ManagingOrganizationReportRow row = TestEnvironment.GetRow(report, Project01);
        Assert.IsEmpty(row.ManagingOrganizationIds);
        Assert.IsTrue(row.IndependentTranslatorProject);
        Assert.AreEqual(ManagingOrganizationLookupStatus.Found, row.Status);
    }

    [Test]
    public async Task CreateReportAsync_NotInRegistry()
    {
        var env = new TestEnvironment();
        env.ParatextService.GetManagingPartyAsync(Arg.Any<UserSecret>(), ParatextId01, Arg.Any<CancellationToken>())
            .Throws(new HttpRequestException("Not Found", null, HttpStatusCode.NotFound));

        // SUT
        ManagingOrganizationReport report = await env.Service.CreateReportAsync(Admin01, CancellationToken.None);

        ManagingOrganizationReportRow row = TestEnvironment.GetRow(report, Project01);
        Assert.IsNull(row.IndependentTranslatorProject);
        Assert.AreEqual(ManagingOrganizationLookupStatus.NotInRegistry, row.Status);
        await env
            .ParatextService.Received(2)
            .GetManagingPartyAsync(Arg.Any<UserSecret>(), ParatextId01, Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task CreateReportAsync_NotFoundForOneMemberOnly()
    {
        var env = new TestEnvironment();
        env.ParatextService.GetManagingPartyAsync(
                Arg.Is<UserSecret>(u => u.Id == User02),
                ParatextId01,
                Arg.Any<CancellationToken>()
            )
            .Throws(new HttpRequestException("Not Found", null, HttpStatusCode.NotFound));
        env.ParatextService.GetManagingPartyAsync(
                Arg.Is<UserSecret>(u => u.Id == User01),
                ParatextId01,
                Arg.Any<CancellationToken>()
            )
            .Returns(new ManagingParty([Org01], false));

        // SUT
        ManagingOrganizationReport report = await env.Service.CreateReportAsync(Admin01, CancellationToken.None);

        ManagingOrganizationReportRow row = TestEnvironment.GetRow(report, Project01);
        Assert.AreEqual(ManagingOrganizationLookupStatus.Found, row.Status);
    }

    [Test]
    public async Task CreateReportAsync_EveryLookupFails()
    {
        var env = new TestEnvironment();
        env.ParatextService.GetManagingPartyAsync(Arg.Any<UserSecret>(), ParatextId01, Arg.Any<CancellationToken>())
            .Throws(new HttpRequestException("Unauthorized", null, HttpStatusCode.Unauthorized));

        // SUT
        ManagingOrganizationReport report = await env.Service.CreateReportAsync(Admin01, CancellationToken.None);

        ManagingOrganizationReportRow row = TestEnvironment.GetRow(report, Project01);
        Assert.AreEqual(ManagingOrganizationLookupStatus.Failed, row.Status);
        await env
            .ParatextService.Received(2)
            .GetManagingPartyAsync(Arg.Any<UserSecret>(), ParatextId01, Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task CreateReportAsync_NoMemberWithLogin()
    {
        var env = new TestEnvironment();
        await env.UserSecrets.DeleteAllAsync(_ => true);

        // SUT
        ManagingOrganizationReport report = await env.Service.CreateReportAsync(Admin01, CancellationToken.None);

        ManagingOrganizationReportRow row = TestEnvironment.GetRow(report, Project01);
        Assert.AreEqual(ManagingOrganizationLookupStatus.NoMemberWithLogin, row.Status);
        await env
            .ParatextService.DidNotReceive()
            .GetManagingPartyAsync(Arg.Any<UserSecret>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public void GetReportStatus_NotAnAdministrator()
    {
        var env = new TestEnvironment();
        env.SetReportJob(Admin01, BackgroundJobState.Succeeded);

        // SUT
        Assert.Throws<ForbiddenException>(() => env.Service.GetReportStatus(Admin01, [SystemRole.User], HangfireJobId));
    }

    [Test]
    public void GetReportStatus_JobDoesNotExist()
    {
        var env = new TestEnvironment();
        env.HangfireJobService.GetJobInfo<ManagingOrganizationReport>(HangfireJobId)
            .Returns((HangfireJobInfo<ManagingOrganizationReport>?)null);

        // SUT
        Assert.Throws<DataNotFoundException>(() => env.Service.GetReportStatus(Admin01, AdminRoles, HangfireJobId));
    }

    [Test]
    public void GetReportStatus_JobStartedByAnotherUser()
    {
        var env = new TestEnvironment();
        env.SetReportJob(User01, BackgroundJobState.Succeeded);

        // SUT
        Assert.Throws<ForbiddenException>(() => env.Service.GetReportStatus(Admin01, AdminRoles, HangfireJobId));
    }

    [Test]
    public void GetReportStatus_JobNotFinished()
    {
        var env = new TestEnvironment();
        env.SetReportJob(Admin01, BackgroundJobState.Pending);

        // SUT
        ManagingOrganizationReportJobStatus status = env.Service.GetReportStatus(Admin01, AdminRoles, HangfireJobId);

        Assert.IsFalse(status.Finished);
        Assert.IsNull(status.Report);
    }

    [Test]
    public void GetReportStatus_JobFailed()
    {
        var env = new TestEnvironment();
        env.SetReportJob(Admin01, BackgroundJobState.Failed);

        // SUT
        ManagingOrganizationReportJobStatus status = env.Service.GetReportStatus(Admin01, AdminRoles, HangfireJobId);

        Assert.IsTrue(status.Finished);
        Assert.IsFalse(status.Succeeded);
    }

    [Test]
    public void GetReportStatus_JobSucceeded()
    {
        var env = new TestEnvironment();
        var report = new ManagingOrganizationReport
        {
            Rows = [new ManagingOrganizationReportRow { SFProjectId = Project01 }],
        };
        env.SetReportJob(Admin01, BackgroundJobState.Succeeded, report);

        // SUT
        ManagingOrganizationReportJobStatus status = env.Service.GetReportStatus(Admin01, AdminRoles, HangfireJobId);

        Assert.IsTrue(status.Finished);
        Assert.IsTrue(status.Succeeded);
        Assert.AreSame(report, status.Report);
    }

    private class TestEnvironment
    {
        public TestEnvironment()
        {
            BackgroundJobClient = Substitute.For<IBackgroundJobClient>();
            BackgroundJobClient.Create(Arg.Any<Job>(), Arg.Any<IState>()).Returns(HangfireJobId);
            HangfireJobService = Substitute.For<IHangfireJobService>();
            ParatextService = Substitute.For<IParatextService>();
            ParatextService.IsResource(Arg.Any<string>()).Returns(false);

            var projects = new MemoryRepository<SFProject>([
                new SFProject
                {
                    Id = Project01,
                    ParatextId = ParatextId01,
                    ShortName = "P01",
                    Name = "Project 01",
                    TranslateConfig = new TranslateConfig { PreTranslate = true },
                    UserRoles = new Dictionary<string, string>
                    {
                        { User01, SFProjectRole.Translator },
                        { User02, SFProjectRole.Administrator },
                        { User03, SFProjectRole.CommunityChecker },
                    },
                },
                new SFProject
                {
                    Id = Project02,
                    ParatextId = ParatextId02,
                    ShortName = "P02",
                    Name = "Project 02",
                    TranslateConfig = new TranslateConfig { PreTranslate = false },
                    UserRoles = new Dictionary<string, string> { { User02, SFProjectRole.Administrator } },
                },
            ]);
            var realtimeService = new SFMemoryRealtimeService();
            realtimeService.AddRepository("sf_projects", OTType.Json0, projects);

            UserSecrets = new MemoryRepository<UserSecret>([
                new UserSecret
                {
                    Id = User01,
                    ParatextTokens = new Tokens { RefreshToken = "refresh_token_01" },
                },
                new UserSecret
                {
                    Id = User02,
                    ParatextTokens = new Tokens { RefreshToken = "refresh_token_02" },
                },
                new UserSecret
                {
                    Id = User03,
                    ParatextTokens = new Tokens { RefreshToken = "refresh_token_03" },
                },
            ]);

            Service = new ManagingOrganizationReportService(
                BackgroundJobClient,
                HangfireJobService,
                Substitute.For<ILogger<ManagingOrganizationReportService>>(),
                ParatextService,
                realtimeService,
                UserSecrets
            );
        }

        public IBackgroundJobClient BackgroundJobClient { get; }
        public IHangfireJobService HangfireJobService { get; }
        public IParatextService ParatextService { get; }
        public MemoryRepository<UserSecret> UserSecrets { get; }
        public ManagingOrganizationReportService Service { get; }

        public static ManagingOrganizationReportRow GetRow(ManagingOrganizationReport report, string sfProjectId) =>
            report.Rows.Single(r => r.SFProjectId == sfProjectId);

        public void SetReportJob(
            string startedByUserId,
            BackgroundJobState state,
            ManagingOrganizationReport? result = null
        ) =>
            HangfireJobService
                .GetJobInfo<ManagingOrganizationReport>(HangfireJobId)
                .Returns(
                    new HangfireJobInfo<ManagingOrganizationReport>(
                        state,
                        nameof(IManagingOrganizationReportService.CreateReportAsync),
                        [startedByUserId, CancellationToken.None],
                        result
                    )
                );
    }
}
