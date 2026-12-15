using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using NSubstitute.Extensions;
using NUnit.Framework;
using Polly.CircuitBreaker;
using Serval.Client;
using SIL.Converters.Usj;
using SIL.Scripture;
using SIL.XForge.Configuration;
using SIL.XForge.DataAccess;
using SIL.XForge.EventMetrics;
using SIL.XForge.Models;
using SIL.XForge.Realtime;
using SIL.XForge.Realtime.RichText;
using SIL.XForge.Scripture.Models;
using SIL.XForge.Scripture.Realtime;
using SIL.XForge.Services;
using SIL.XForge.Utils;
using Options = Microsoft.Extensions.Options.Options;

namespace SIL.XForge.Scripture.Services;

[TestFixture]
public class MachineApiServiceTests
{
    private const string Project01 = "project01";
    private const string Project02 = "project02";
    private const string Project03 = "project03";
    private const string ServalBuildId01 = "build01";
    private const string ServalBuildId02 = "build02";
    private const string ParallelCorpusId01 = "parallelCorpusId01";
    private const string TranslationEngine01 = "translationEngine01";
    private const string TrainingDataId01 = "trainingDataId01";
    private const string User01 = "user01";
    private const string User02 = "user02";
    private const string Paratext01 = "paratext01";
    private const string Paratext02 = "paratext02";
    private const string ParatextUserId01 = "paratextUser01";
    private const string HangfireJobId = "jobId";
    private const string Data01 = "data01";

    private const string TestUsfm = "\\c 1 \\v 1 Verse 1";
    private const string TestUsx =
        "<usx version=\"3.0\"><book code=\"MAT\" style=\"id\"></book><chapter number=\"1\" style=\"c\" />"
        + "<verse number=\"1\" style=\"v\" />Verse 1</usx>";
    private static readonly Usj TestEmptyUsj = new Usj
    {
        Type = Usj.UsjType,
        Version = Usj.UsjVersion,
        Content = [],
    };
    private static readonly Usj TestUsj = new Usj
    {
        Type = Usj.UsjType,
        Version = Usj.UsjVersion,
        Content =
        [
            new UsjMarker
            {
                Type = "book",
                Marker = "id",
                Code = "MAT",
            },
            new UsjMarker
            {
                Type = "chapter",
                Marker = "c",
                Number = "1",
            },
            new UsjMarker
            {
                Type = "verse",
                Marker = "v",
                Number = "1",
            },
            "Verse 1",
        ],
    };

    private static readonly TranslationBuild CompletedTranslationBuild = new TranslationBuild
    {
        Url = "https://example.com",
        Id = ServalBuildId01,
        Engine = { Id = "engineId", Url = "https://example.com" },
        Message = MachineApiService.BuildStateCompleted,
        Progress = 0,
        Revision = 43,
        State = JobState.Completed,
        DateFinished = DateTimeOffset.UtcNow,
    };

    [Test]
    public void GetApplyPreTranslationStatus_JobDoesNotExist()
    {
        var env = new TestEnvironment();
        env.HangfireJobService.GetJobInfo<DraftApplyResult>(HangfireJobId)
            .Returns((HangfireJobInfo<DraftApplyResult>?)null);

        // SUT
        Assert.Throws<DataNotFoundException>(() => env.Service.GetApplyPreTranslationStatus(User01, HangfireJobId));
    }

    [Test]
    public void GetApplyPreTranslationStatus_JobIsNotApplyPreTranslation()
    {
        var env = new TestEnvironment();
        env.HangfireJobService.GetJobInfo<DraftApplyResult>(HangfireJobId)
            .Returns(
                new HangfireJobInfo<DraftApplyResult>(
                    BackgroundJobState.Succeeded,
                    nameof(IMachineApiService.CancelPreTranslationBuildAsync),
                    [User01, Project01, CancellationToken.None],
                    null
                )
            );

        // SUT
        Assert.Throws<DataNotFoundException>(() => env.Service.GetApplyPreTranslationStatus(User01, HangfireJobId));
    }

    [Test]
    public void GetApplyPreTranslationStatus_JobStartedByAnotherUser()
    {
        var env = new TestEnvironment();
        env.SetApplyJob(User02, BackgroundJobState.Succeeded);

        // SUT
        Assert.Throws<ForbiddenException>(() => env.Service.GetApplyPreTranslationStatus(User01, HangfireJobId));
    }

    [Test]
    public void GetApplyPreTranslationStatus_JobNotFinished()
    {
        var env = new TestEnvironment();
        env.SetApplyJob(User01, BackgroundJobState.Pending);

        // SUT
        DraftApplyJobStatus status = env.Service.GetApplyPreTranslationStatus(User01, HangfireJobId);

        Assert.IsFalse(status.Finished);
        Assert.IsNull(status.State);
    }

    [Test]
    public void GetApplyPreTranslationStatus_JobSucceeded()
    {
        var env = new TestEnvironment();
        env.SetApplyJob(
            User01,
            BackgroundJobState.Succeeded,
            new DraftApplyResult
            {
                ChangesSaved = true,
                Applied = ["GEN 2"],
                Failures = ["GEN 1"],
                Log = "A warning",
            }
        );

        // SUT
        DraftApplyJobStatus status = env.Service.GetApplyPreTranslationStatus(User01, HangfireJobId);

        Assert.IsTrue(status.Finished);
        Assert.AreEqual(DraftApplyStatus.Successful, status.State!.Status);
        Assert.AreEqual(0, status.State.BookNum);
        Assert.AreEqual(0, status.State.ChapterNum);
        Assert.AreEqual("A warning", status.State.Message);
        Assert.AreEqual(new[] { "GEN 2" }, status.Applied);
        Assert.AreEqual(new[] { "GEN 1" }, status.Failures);
    }

    [Test]
    public void GetApplyPreTranslationStatus_JobSucceededWithoutSavingChanges()
    {
        var env = new TestEnvironment();
        env.SetApplyJob(User01, BackgroundJobState.Succeeded, new DraftApplyResult { ChangesSaved = false });

        // SUT
        DraftApplyJobStatus status = env.Service.GetApplyPreTranslationStatus(User01, HangfireJobId);

        Assert.IsTrue(status.Finished);
        Assert.AreEqual(DraftApplyStatus.Failed, status.State!.Status);
        Assert.That(status.State.Message, Does.Contain(env.SiteOptions.Value.IssuesEmail));
    }

    [Test]
    public void GetApplyPreTranslationStatus_JobFailed()
    {
        var env = new TestEnvironment();
        env.SetApplyJob(User01, BackgroundJobState.Failed);

        // SUT
        DraftApplyJobStatus status = env.Service.GetApplyPreTranslationStatus(User01, HangfireJobId);

        Assert.IsTrue(status.Finished);
        Assert.AreEqual(DraftApplyStatus.Failed, status.State!.Status);
        Assert.That(status.State.Message, Does.Contain(env.SiteOptions.Value.IssuesEmail));
    }

    [Test]
    public async Task ApplyPreTranslationToProjectAsync_BlankUsjFromMongo()
    {
        // Set up test environment
        var env = new TestEnvironment();
        TextDocument textDocument = new TextDocument
        {
            Id = TextDocument.GetDocId(Project01, 31, 1, TextDocument.Draft),
            Type = Usj.UsjType,
            Version = Usj.UsjVersion,
            Content = [],
        };
        env.TextDocuments.Add(textDocument);

        // SUT
        DraftApplyResult actual = await env.Service.ApplyPreTranslationToProjectAsync(
            User01,
            Project01,
            scriptureRange: "OBA",
            Project02,
            DateTime.UtcNow,
            CancellationToken.None
        );

        Assert.That(actual.Log, Is.Empty);
        Assert.That(actual.Failures, Is.Not.Empty);
        Assert.That(actual.Failures.First(), Is.EqualTo("OBA 1"));
        Assert.That(actual.ChangesSaved, Is.False);
    }

    [Test]
    public async Task ApplyPreTranslationToProjectAsync_BlankUsjFromServal()
    {
        // Set up test environment
        var env = new TestEnvironment();
        const string usfm = "\\id OBA\r\n\\c 1\r\n\\v 1 Verse 1";
        env.PreTranslationService.GetPreTranslationUsfmAsync(
                Project01,
                bookNum: 31,
                chapterNum: 0,
                Arg.Any<DraftUsfmConfig>(),
                CancellationToken.None
            )
            .Returns(Task.FromResult(usfm));
        env.ParatextService.GetChaptersAsUsj(Arg.Any<UserSecret>(), Paratext01, bookNum: 31, usfm)
            .Returns([UsxToUsj.UsxXmlDocumentToUsj(null)]);

        // SUT
        DraftApplyResult actual = await env.Service.ApplyPreTranslationToProjectAsync(
            User01,
            Project01,
            scriptureRange: "OBA",
            Project02,
            DateTime.UtcNow,
            CancellationToken.None
        );

        Assert.That(actual.Log, Is.Empty);
        Assert.That(actual.Failures, Is.Not.Empty);
        Assert.That(actual.Failures.First(), Is.EqualTo("OBA 1"));
        Assert.That(actual.ChangesSaved, Is.False);
    }

    [Test]
    public async Task ApplyPreTranslationToProjectAsync_DifferentVersification()
    {
        // Set up test environment
        var env = new TestEnvironment();
        env.ConfigureDraft(
            Project01,
            bookNum: 106,
            numberOfChapters: 2,
            bookExists: true,
            draftExists: true,
            canWriteBook: true,
            writeChapters: 1
        );

        // 6 Ezra has max 12 chapters (either 1-2 or 11-12) in Vulgate and 1 chapter in English
        env.ParatextService.GetParatextSettings(Arg.Any<UserSecret>(), Paratext01)
            .Returns(new ParatextSettings { Versification = ScrVers.Vulgate });
        env.ParatextService.GetParatextSettings(Arg.Any<UserSecret>(), Paratext02)
            .Returns(new ParatextSettings { Versification = ScrVers.English });

        // SUT
        DraftApplyResult actual = await env.Service.ApplyPreTranslationToProjectAsync(
            User01,
            Project01,
            scriptureRange: "6EZ",
            Project02,
            DateTime.UtcNow,
            CancellationToken.None
        );

        await env.VerifyDraftAsync(
            actual,
            Project02,
            numberOfChapters: 2,
            bookExists: true,
            canWriteBook: true,
            writeChapters: 1
        );
        env.MockLogger.AssertHasEvent(logEvent => logEvent.LogLevel == LogLevel.Warning);
        Assert.That(actual.Log, Is.Not.Empty);
        Assert.That(actual.Failures, Is.Not.Empty);
        Assert.That(actual.Failures.First(), Is.EqualTo("6EZ 2"));
    }

    [Test]
    public async Task ApplyPreTranslationToProjectAsync_ExceptionFromParatext()
    {
        // Set up test environment
        var env = new TestEnvironment();
        env.ConfigureDraft(
            Project02,
            bookNum: 39,
            numberOfChapters: 3,
            bookExists: true,
            draftExists: true,
            canWriteBook: true,
            writeChapters: 3
        );
        env.ParatextService.UpdateParatextPermissionsForNewBooksAsync(
                Arg.Any<UserSecret>(),
                Arg.Any<string>(),
                Arg.Any<IDocument<SFProject>>(),
                booksToUpdate: [],
                currentUserOnly: false,
                writeToParatext: false
            )
            .Throws(new NotSupportedException());

        // SUT
        DraftApplyResult actual = await env.Service.ApplyPreTranslationToProjectAsync(
            User01,
            Project02,
            scriptureRange: "MAL",
            targetProjectId: Project01,
            DateTime.UtcNow,
            CancellationToken.None
        );

        env.MockLogger.AssertHasEvent(logEvent => logEvent.Exception?.GetType() == typeof(NotSupportedException));
        env.ExceptionHandler.Received().ReportException(Arg.Any<NotSupportedException>());
        Assert.That(actual.Log, Is.Not.Empty);
        Assert.That(actual.ChangesSaved, Is.False);
    }

    [Test]
    public async Task ApplyPreTranslationToProjectAsync_InvalidBookId()
    {
        // Set up test environment
        var env = new TestEnvironment();
        const string usfm = "\\id EXO Should Be GEN\r\n\\c 1\r\n\\v 1 Verse 1";
        env.PreTranslationService.GetPreTranslationUsfmAsync(
                Project01,
                1,
                chapterNum: 0,
                Arg.Any<DraftUsfmConfig>(),
                CancellationToken.None
            )
            .Returns(Task.FromResult(usfm));

        // SUT
        DraftApplyResult actual = await env.Service.ApplyPreTranslationToProjectAsync(
            User01,
            Project01,
            scriptureRange: "GEN",
            Project02,
            DateTime.UtcNow,
            CancellationToken.None
        );

        Assert.That(actual.Log, Is.Empty);
        Assert.That(actual.Failures, Is.Not.Empty);
        Assert.That(actual.Failures.First(), Is.EqualTo("GEN"));
        Assert.That(actual.ChangesSaved, Is.False);
    }

    [Test]
    public async Task ApplyPreTranslationToProjectAsync_RequestEarlierThanLocalDraft()
    {
        // Set up test environment
        var env = new TestEnvironment();
        env.ConfigureDraft(
            Project01,
            bookNum: 1,
            numberOfChapters: 50,
            bookExists: true,
            draftExists: true,
            canWriteBook: true,
            writeChapters: 50
        );

        // SUT
        DraftApplyResult actual = await env.Service.ApplyPreTranslationToProjectAsync(
            User01,
            Project01,
            scriptureRange: "GEN",
            Project02,
            DateTime.MinValue,
            CancellationToken.None
        );

        await env.VerifyDraftAsync(
            actual,
            Project02,
            numberOfChapters: 50,
            bookExists: true,
            canWriteBook: true,
            writeChapters: 50
        );
    }

    [Test]
    public async Task ApplyPreTranslationToProjectAsync_MissingTargetProject()
    {
        // Set up test environment
        var env = new TestEnvironment();

        // SUT
        DraftApplyResult actual = await env.Service.ApplyPreTranslationToProjectAsync(
            User01,
            Project01,
            scriptureRange: "GEN",
            targetProjectId: "invalid_project_id",
            DateTime.UtcNow,
            CancellationToken.None
        );

        env.MockLogger.AssertHasEvent(logEvent => logEvent.Exception?.GetType() == typeof(DataNotFoundException));
        env.ExceptionHandler.Received()
            .ReportException(Arg.Is<DataNotFoundException>(e => e.Message.Contains("project")));
        Assert.That(actual.Log, Is.Not.Empty);
        Assert.That(actual.ChangesSaved, Is.False);
    }

    [Test]
    public async Task ApplyPreTranslationToProjectAsync_MissingUserSecret()
    {
        // Set up test environment
        var env = new TestEnvironment();
        await env.UserSecrets.DeleteAllAsync(_ => true);

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.ApplyPreTranslationToProjectAsync(
                User01,
                Project01,
                scriptureRange: "GEN",
                Project02,
                DateTime.UtcNow,
                CancellationToken.None
            )
        );
    }

    [Test]
    public async Task ApplyPreTranslationToProjectAsync_NoChapterDeltas()
    {
        // Set up test environment
        var env = new TestEnvironment();

        // SUT
        DraftApplyResult actual = await env.Service.ApplyPreTranslationToProjectAsync(
            User01,
            Project01,
            scriptureRange: "GEN",
            Project02,
            DateTime.UtcNow,
            CancellationToken.None
        );

        await env
            .ProjectService.DidNotReceive()
            .UpdatePermissionsAsync(
                User01,
                Arg.Any<IDocument<SFProject>>(),
                users: null,
                books: Arg.Any<IReadOnlyList<int>>(),
                CancellationToken.None
            );
        Assert.That(actual.ChangesSaved, Is.False);
    }

    [Test]
    public async Task ApplyPreTranslationToProjectAsync_Success(
        [Values(Project01, Project02)] string targetProjectId,
        [Values(true, false)] bool bookExists,
        [Values(true, false)] bool draftExists,
        [Values(true, false)] bool canWriteBook,
        [Values(true, false)] bool canWriteChapter
    )
    {
        // Set up test environment
        var env = new TestEnvironment();
        env.ConfigureDraft(
            Project01,
            bookNum: 1,
            numberOfChapters: 50,
            bookExists,
            draftExists,
            canWriteBook,
            writeChapters: canWriteChapter ? 50 : 0
        );

        // SUT
        DraftApplyResult actual = await env.Service.ApplyPreTranslationToProjectAsync(
            User01,
            Project01,
            scriptureRange: "GEN",
            targetProjectId,
            DateTime.UtcNow,
            CancellationToken.None
        );

        await env.VerifyDraftAsync(
            actual,
            targetProjectId,
            numberOfChapters: 50,
            bookExists,
            canWriteBook,
            writeChapters: canWriteChapter ? 50 : 0
        );
    }

    [Test]
    public async Task BuildCompletedAsync_EventMetricInvalid()
    {
        // Set up test environment
        var env = new TestEnvironment();
        env.SetEmptyDraftGenerationMetricAssociations();
        env.EventMetricService.GetEventMetricsAsync(Project01, Arg.Any<EventScope[]?>(), Arg.Any<string[]>())
            .Returns(
                Task.FromResult(
                    new QueryResults<EventMetric>
                    {
                        Results =
                        [
                            new EventMetric
                            {
                                EventType = nameof(MachineProjectService.BuildProjectAsync),
                                ProjectId = Project01,
                                Result = new BsonString(ServalBuildId01),
                                Scope = EventScope.Drafting,
                                UserId = null,
                            },
                        ],
                        UnpagedCount = 1,
                    }
                )
            );

        // SUT
        await env.Service.BuildCompletedAsync(
            Project01,
            ServalBuildId01,
            JobState.Completed,
            env.SiteOptions.Value.WebsiteUrl,
            CancellationToken.None
        );
        env.MockLogger.AssertHasEvent(logEvent => logEvent.LogLevel == LogLevel.Information);
        Assert.That(env.Projects.Get(Project01).TranslateConfig.DraftConfig.DraftInProgress, Is.False);
        Assert.That(env.Projects.Get(Project01).TranslateConfig.DraftConfig.LastDraftSuccessful, Is.True);
    }

    [Test]
    public async Task BuildCompletedAsync_EventMetricMissing()
    {
        // Set up test environment
        var env = new TestEnvironment();
        env.SetEmptyDraftGenerationMetricAssociations();
        env.EventMetricService.GetEventMetricsAsync(Project01, Arg.Any<EventScope[]?>(), Arg.Any<string[]>())
            .Returns(Task.FromResult(QueryResults<EventMetric>.Empty));

        // SUT
        await env.Service.BuildCompletedAsync(
            Project01,
            ServalBuildId01,
            JobState.Completed,
            env.SiteOptions.Value.WebsiteUrl,
            CancellationToken.None
        );
        env.MockLogger.AssertHasEvent(logEvent => logEvent.LogLevel == LogLevel.Information);
        Assert.That(env.Projects.Get(Project01).TranslateConfig.DraftConfig.DraftInProgress, Is.False);
        Assert.That(env.Projects.Get(Project01).TranslateConfig.DraftConfig.LastDraftSuccessful, Is.True);
    }

    [Test]
    public async Task BuildCompletedAsync_Exception()
    {
        // Set up test environment
        var env = new TestEnvironment();
        ServalApiException ex = ServalApiExceptions.Forbidden;
        env.SetEmptyDraftGenerationMetricAssociations();
        env.EventMetricService.GetEventMetricsAsync(Project01, Arg.Any<EventScope[]?>(), Arg.Any<string[]>())
            .ThrowsAsync(ex);

        // SUT
        await env.Service.BuildCompletedAsync(
            Project01,
            ServalBuildId01,
            JobState.Completed,
            env.SiteOptions.Value.WebsiteUrl,
            CancellationToken.None
        );
        env.MockLogger.AssertHasEvent(logEvent => logEvent.Exception == ex);
        env.ExceptionHandler.Received().ReportException(ex);
        Assert.That(env.Projects.Get(Project01).TranslateConfig.DraftConfig.DraftInProgress, Is.False);
        Assert.That(env.Projects.Get(Project01).TranslateConfig.DraftConfig.LastDraftSuccessful, Is.True);
    }

    [Test]
    public async Task BuildCompletedAsync_Success()
    {
        // Set up test environment
        var env = new TestEnvironment();
        env.SetEmptyDraftGenerationMetricAssociations();
        env.EventMetricService.GetEventMetricsAsync(Project01, Arg.Any<EventScope[]?>(), Arg.Any<string[]>())
            .Returns(Task.FromResult(env.GetEventMetricsForBuildCompleted(true)));

        // SUT
        await env.Service.BuildCompletedAsync(
            Project01,
            ServalBuildId01,
            JobState.Completed,
            env.SiteOptions.Value.WebsiteUrl,
            CancellationToken.None
        );
        await env
            .MachineProjectService.Received()
            .SendBuildCompletedEmailAsync(
                User01,
                Project01,
                ServalBuildId01,
                JobState.Completed,
                env.SiteOptions.Value.WebsiteUrl,
                CancellationToken.None
            );
        Assert.That(env.Projects.Get(Project01).TranslateConfig.DraftConfig.DraftInProgress, Is.False);
        Assert.That(env.Projects.Get(Project01).TranslateConfig.DraftConfig.LastDraftSuccessful, Is.True);
    }

    [Test]
    public async Task BuildCompletedAsync_UserDidNotRequestEmail()
    {
        // Set up test environment
        var env = new TestEnvironment();
        env.SetEmptyDraftGenerationMetricAssociations();
        env.EventMetricService.GetEventMetricsAsync(Project01, Arg.Any<EventScope[]?>(), Arg.Any<string[]>())
            .Returns(Task.FromResult(env.GetEventMetricsForBuildCompleted(false)));

        // SUT
        await env.Service.BuildCompletedAsync(
            Project01,
            ServalBuildId01,
            JobState.Completed,
            env.SiteOptions.Value.WebsiteUrl,
            CancellationToken.None
        );
        await env
            .MachineProjectService.DidNotReceive()
            .SendBuildCompletedEmailAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<JobState>(),
                Arg.Any<Uri>(),
                CancellationToken.None
            );
        Assert.That(env.Projects.Get(Project01).TranslateConfig.DraftConfig.DraftInProgress, Is.False);
        Assert.That(env.Projects.Get(Project01).TranslateConfig.DraftConfig.LastDraftSuccessful, Is.True);
    }

    [Test]
    public async Task BuildCompletedAsync_AddsDraftGenerationRequestIdTag()
    {
        // Set up test environment
        var env = new TestEnvironment();
        const string draftGenerationRequestId = "1234";
        env.SetDraftGenerationMetricAssociation(draftGenerationRequestId);
        // Mock for the BuildCompletedAsync email check
        env.EventMetricService.GetEventMetricsAsync(Project01, Arg.Any<EventScope[]?>(), Arg.Any<string[]>())
            .Returns(Task.FromResult(env.GetEventMetricsForBuildCompleted(false)));

        Activity? activity = null;
        using (new Activity("TestActivity").Start())
        {
            // SUT
            await env.Service.BuildCompletedAsync(
                Project01,
                ServalBuildId01,
                JobState.Completed,
                env.SiteOptions.Value.WebsiteUrl,
                CancellationToken.None
            );

            activity = Activity.Current;

            // Verify the Activity has the draftGenerationRequestId tag
            Assert.IsNotNull(activity, "Activity.Current should be set during execution");
            Assert.IsTrue(
                activity!.TagObjects.Any(t =>
                    t.Key == MachineProjectService.DraftGenerationRequestIdKey
                    && t.Value?.ToString() == draftGenerationRequestId
                ),
                "Activity should contain draftGenerationRequestId tag with correct value"
            );
        }
    }

    [TestCase(JobState.Completed)]
    [TestCase(JobState.Faulted)]
    [TestCase(JobState.Canceled)]
    public async Task BuildCompletedAsync_SetsDraftResultForProjectUsers(JobState buildState)
    {
        // Set up test environment
        var env = new TestEnvironment();
        env.SetEmptyDraftGenerationMetricAssociations();
        env.EventMetricService.GetEventMetricsAsync(Project01, Arg.Any<EventScope[]?>(), Arg.Any<string[]>())
            .Returns(Task.FromResult(QueryResults<EventMetric>.Empty));

        // SUT
        await env.Service.BuildCompletedAsync(
            Project01,
            ServalBuildId01,
            buildState,
            env.SiteOptions.Value.WebsiteUrl,
            CancellationToken.None
        );

        await env.MachineProjectService.Received(1).SetDraftResultForProjectUsersAsync(Project01, buildState);
    }

    [Test]
    public async Task BuildCompletedAsync_SetsDraftResultWhenEmailFails()
    {
        // Set up test environment
        var env = new TestEnvironment();
        env.SetEmptyDraftGenerationMetricAssociations();
        env.EventMetricService.GetEventMetricsAsync(Project01, Arg.Any<EventScope[]?>(), Arg.Any<string[]>())
            .Returns(Task.FromResult(env.GetEventMetricsForBuildCompleted(true)));
        var ex = new InvalidOperationException();
        env.MachineProjectService.SendBuildCompletedEmailAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<JobState>(),
                Arg.Any<Uri>(),
                CancellationToken.None
            )
            .ThrowsAsync(ex);

        // SUT
        await env.Service.BuildCompletedAsync(
            Project01,
            ServalBuildId01,
            JobState.Completed,
            env.SiteOptions.Value.WebsiteUrl,
            CancellationToken.None
        );

        await env.MachineProjectService.Received(1).SetDraftResultForProjectUsersAsync(Project01, JobState.Completed);
        env.ExceptionHandler.Received().ReportException(ex);
    }

    [Test]
    public async Task CancelPreTranslationBuildAsync_NoPermission()
    {
        // Set up test environment
        var env = new TestEnvironment();

        // SUT
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            env.Service.CancelPreTranslationBuildAsync(User02, Project01, CancellationToken.None)
        );
    }

    [Test]
    public async Task CancelPreTranslationBuildAsync_NoProject()
    {
        // Set up test environment
        var env = new TestEnvironment();

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.CancelPreTranslationBuildAsync(User01, "invalid_project_id", CancellationToken.None)
        );
    }

    [Test]
    public async Task CancelPreTranslationBuildAsync_NotSupported()
    {
        // Set up test environment
        var env = new TestEnvironment();
        env.TranslationEnginesClient.CancelBuildAsync(TranslationEngine01, CancellationToken.None)
            .Throws(ServalApiExceptions.NotSupported);

        // SUT
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            env.Service.CancelPreTranslationBuildAsync(User01, Project01, CancellationToken.None)
        );
    }

    [Test]
    public async Task CancelPreTranslationBuildAsync_NoTranslationEngine()
    {
        // Set up test environment
        var env = new TestEnvironment();

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.CancelPreTranslationBuildAsync(User01, Project03, CancellationToken.None)
        );
    }

    [Test]
    public async Task CancelPreTranslationBuildAsync_NoTranslationEngineAndJobQueued()
    {
        // Set up test environment
        var env = new TestEnvironment();
        await env.ProjectSecrets.UpdateAsync(Project01, op => op.Unset(p => p.ServalData!.PreTranslationEngineId));
        await env.QueueBuildAsync(Project01, dateTime: DateTime.UtcNow);

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.CancelPreTranslationBuildAsync(User01, Project01, CancellationToken.None)
        );

        env.BackgroundJobClient.Received(1).ChangeState(HangfireJobId, Arg.Any<DeletedState>(), null); // Same as Delete()
        Assert.IsNull(env.ProjectSecrets.Get(Project01).ServalData!.PreTranslationJobId);
        Assert.IsNull(env.ProjectSecrets.Get(Project01).ServalData!.PreTranslationQueuedAt);
    }

    [Test]
    public async Task CancelPreTranslationBuildAsync_Success()
    {
        // Set up test environment
        var env = new TestEnvironment();
        await env.QueueBuildAsync(Project01, dateTime: DateTime.UtcNow);
        env.ConfigureTranslationBuild();
        env.SetEmptyDraftGenerationMetricAssociations();
        // SUT
        string? actual = await env.Service.CancelPreTranslationBuildAsync(User01, Project01, CancellationToken.None);
        Assert.AreEqual(ServalBuildId01, actual);

        await env.TranslationEnginesClient.Received(1).CancelBuildAsync(TranslationEngine01, CancellationToken.None);
        env.BackgroundJobClient.Received(1).ChangeState(HangfireJobId, Arg.Any<DeletedState>(), null); // Same as Delete()
        Assert.IsNull(env.ProjectSecrets.Get(Project01).ServalData!.PreTranslationJobId);
        Assert.IsNull(env.ProjectSecrets.Get(Project01).ServalData!.PreTranslationQueuedAt);
        Assert.IsFalse(env.Projects.Get(Project01).TranslateConfig.DraftConfig.DraftInProgress);
    }

    [Test]
    public async Task CancelPreTranslationBuildAsync_AddsDraftGenerationRequestIdTag()
    {
        // Set up test environment
        var env = new TestEnvironment();
        await env.QueueBuildAsync(Project01, dateTime: DateTime.UtcNow);
        env.ConfigureTranslationBuild();
        const string draftGenerationRequestId = "2345";
        env.SetDraftGenerationMetricAssociation(draftGenerationRequestId);
        Activity? activity = null;
        using (new Activity("TestActivity").Start())
        {
            // SUT
            string? actual = await env.Service.CancelPreTranslationBuildAsync(
                User01,
                Project01,
                CancellationToken.None
            );

            activity = Activity.Current;

            Assert.AreEqual(ServalBuildId01, actual);

            // Verify the Activity has the draftGenerationRequestId tag
            Assert.IsNotNull(activity, "Activity.Current should be set during execution");
            Assert.IsTrue(
                activity!.TagObjects.Any(t =>
                    t.Key == MachineProjectService.DraftGenerationRequestIdKey
                    && t.Value?.ToString() == draftGenerationRequestId
                ),
                "Activity should contain draftGenerationRequestId tag with correct value"
            );
        }
    }

    [Test]
    public async Task GetBuildAsync_BuildEnded()
    {
        // Set up test environment
        var env = new TestEnvironment();
        const int minRevision = 0;
        env.TranslationEnginesClient.GetBuildAsync(
                TranslationEngine01,
                ServalBuildId01,
                minRevision,
                CancellationToken.None
            )
            .Throws(ServalApiExceptions.NotFound);

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.GetBuildAsync(
                User01,
                Project01,
                ServalBuildId01,
                minRevision,
                isServalAdmin: false,
                CancellationToken.None
            )
        );
    }

    [Test]
    public async Task GetBuildAsync_NoBuildRunning()
    {
        // Set up test environment
        var env = new TestEnvironment();
        env.TranslationEnginesClient.GetBuildAsync(TranslationEngine01, ServalBuildId01, null, CancellationToken.None)
            .Throws(ServalApiExceptions.TimeOut);

        // SUT
        ServalBuildDto? actual = await env.Service.GetBuildAsync(
            User01,
            Project01,
            ServalBuildId01,
            minRevision: null,
            isServalAdmin: false,
            CancellationToken.None
        );

        Assert.IsNull(actual);
    }

    [Test]
    public async Task GetBuildAsync_NoPermission()
    {
        // Set up test environment
        var env = new TestEnvironment();

        // SUT
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            env.Service.GetBuildAsync(
                User02,
                Project01,
                ServalBuildId01,
                minRevision: null,
                isServalAdmin: false,
                CancellationToken.None
            )
        );
    }

    [Test]
    public async Task GetBuildAsync_NoProject()
    {
        // Set up test environment
        var env = new TestEnvironment();

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.GetBuildAsync(
                User01,
                "invalid_project_id",
                ServalBuildId01,
                minRevision: null,
                isServalAdmin: false,
                CancellationToken.None
            )
        );
    }

    [Test]
    public async Task GetBuildAsync_NoTranslationEngine()
    {
        // Set up test environment
        var env = new TestEnvironment();

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.GetBuildAsync(
                User01,
                Project03,
                ServalBuildId01,
                minRevision: null,
                isServalAdmin: false,
                CancellationToken.None
            )
        );
    }

    [Test]
    public async Task GetBuildAsync_ServalAdminDoesNotNeedPermission()
    {
        // Set up test environment
        var env = new TestEnvironment();
        env.SetupEventMetrics("GEN", "EXO", DateTime.UtcNow);
        env.ConfigureTranslationBuild();

        // SUT
        ServalBuildDto? actual = await env.Service.GetBuildAsync(
            User02,
            Project01,
            ServalBuildId01,
            minRevision: null,
            isServalAdmin: true,
            CancellationToken.None
        );

        Assert.IsNotNull(actual);
    }

    [Test]
    public async Task GetBuildAsync_Success()
    {
        // Set up test environment
        var env = new TestEnvironment();
        env.SetupEventMetrics("GEN", "EXO", DateTime.UtcNow);
        TranslationBuild translationBuild = env.ConfigureTranslationBuild();

        // SUT
        ServalBuildDto? actual = await env.Service.GetBuildAsync(
            User01,
            Project01,
            ServalBuildId01,
            minRevision: null,
            isServalAdmin: false,
            CancellationToken.None
        );

        TestEnvironment.AssertCoreBuildProperties(translationBuild, actual);
        Assert.NotNull(actual?.AdditionalInfo);
        Assert.AreEqual(
            new ProjectScriptureRange { ProjectId = Project03, ScriptureRange = "GEN" },
            actual!.AdditionalInfo!.TranslationScriptureRanges.Single()
        );
        Assert.AreEqual(
            new ProjectScriptureRange { ProjectId = Project02, ScriptureRange = "EXO" },
            actual.AdditionalInfo.TrainingScriptureRanges.Single()
        );
    }

    [Test]
    public async Task GetBuildAsync_IncludesAdditionalInfo()
    {
        // Set up test environment
        var env = new TestEnvironment();
        ObjectId buildObjectId = new ObjectId();
        string buildId = buildObjectId.ToString();
        const string message = "Finalizing";
        const double percentCompleted = 0.95;
        const int revision = 553;
        const JobState state = JobState.Active;
        const int queueDepth = 7;
        DateTimeOffset dateFinished = DateTimeOffset.UtcNow;
        const string engineId = "engineId1";
        const string corpusId1 = "corpusId1";
        const string corpusId2 = "corpusId2";
        const string corpusId3 = "corpusId3";
        const string corpusId4 = "corpusId4";
        const string parallelCorpusId2 = "parallelCorpusId2";
        const int step = 123;

        // Create a complex translation build
        TranslationBuild translationBuild = new TranslationBuild
        {
            Url = "https://example.com",
            Id = buildId,
            Engine = { Id = engineId, Url = "https://example.com" },
            Message = message,
            Progress = percentCompleted,
            Revision = revision,
            State = state,
            DateFinished = dateFinished,
            QueueDepth = queueDepth,
            Step = step,
            Pretranslate =
            [
                new PretranslateCorpus
                {
                    ParallelCorpus = new ResourceLink { Id = ParallelCorpusId01, Url = "https://example.com" },
                },
                new PretranslateCorpus
                {
                    ParallelCorpus = new ResourceLink { Id = parallelCorpusId2, Url = "https://example.com" },
                },
                new PretranslateCorpus
                {
                    SourceFilters =
                    [
                        new ParallelCorpusFilter { Corpus = { Id = corpusId1, Url = "https://example.com" } },
                        new ParallelCorpusFilter { Corpus = { Id = corpusId2, Url = "https://example.com" } },
                    ],
                },
                // Invalid corpus format
                new PretranslateCorpus(),
            ],
            TrainOn =
            [
                new TrainingCorpus
                {
                    ParallelCorpus = new ResourceLink { Id = corpusId3, Url = "https://example.com" },
                },
                new TrainingCorpus
                {
                    SourceFilters =
                    [
                        new ParallelCorpusFilter { Corpus = { Id = corpusId3, Url = "https://example.com" } },
                    ],
                    TargetFilters =
                    [
                        new ParallelCorpusFilter { Corpus = { Id = corpusId4, Url = "https://example.com" } },
                    ],
                },
                // Invalid corpus format
                new TrainingCorpus(),
            ],
            TargetQuoteConvention = "standard_english",
            CanDenormalizeQuotes = true,
            EngineType = MachineProjectService.Llm,
        };
        env.ConfigureTranslationBuild(translationBuild);

        // SUT
        ServalBuildDto? actual = await env.Service.GetBuildAsync(
            User01,
            Project01,
            buildId,
            minRevision: null,
            isServalAdmin: false,
            CancellationToken.None
        );

        Assert.IsNotNull(actual);
        TestEnvironment.AssertCoreBuildProperties(translationBuild, actual);
        Assert.AreEqual(queueDepth, actual!.QueueDepth);
        Assert.IsNotNull(actual.AdditionalInfo);
        Assert.AreEqual(buildId, actual.AdditionalInfo!.BuildId);
        Assert.AreEqual(dateFinished, actual.AdditionalInfo.DateFinished);
        Assert.AreEqual(
            new DateTimeOffset(buildObjectId.CreationTime, TimeSpan.Zero),
            actual.AdditionalInfo!.DateRequested
        );
        Assert.AreEqual(step, actual.AdditionalInfo.Step);
        Assert.AreEqual(engineId, actual.AdditionalInfo.TranslationEngineId);
        Assert.IsNotNull(actual.AdditionalInfo.CorporaIds);
        Assert.AreEqual(4, actual.AdditionalInfo.CorporaIds!.Count());
        Assert.AreEqual(corpusId1, actual.AdditionalInfo.CorporaIds!.ElementAt(0));
        Assert.AreEqual(corpusId2, actual.AdditionalInfo.CorporaIds!.ElementAt(1));
        Assert.AreEqual(corpusId3, actual.AdditionalInfo.CorporaIds!.ElementAt(2));
        Assert.AreEqual(corpusId4, actual.AdditionalInfo.CorporaIds!.ElementAt(3));
        Assert.IsNotNull(actual.AdditionalInfo.ParallelCorporaIds);
        Assert.AreEqual(ParallelCorpusId01, actual.AdditionalInfo.ParallelCorporaIds!.ElementAt(0));
        Assert.AreEqual(parallelCorpusId2, actual.AdditionalInfo.ParallelCorporaIds!.ElementAt(1));
        Assert.That(actual.AdditionalInfo.CanDenormalizeQuotes, Is.True);
        Assert.That(actual.AdditionalInfo.TranslationEngineType, Is.EqualTo(nameof(DraftingEngine.Llm)));
    }

    [Test]
    public async Task GetBuildDraftUsfmAsync_ReturnsEverythingTheBuildDrafted()
    {
        // Set up test environment
        var env = new TestEnvironment();
        env.SetupPreTranslationBuilds((ServalBuildId01, "MAT1-2", DateTime.UtcNow.AddHours(-1), JobState.Completed));
        env.AddDraftTextDocument(Project01, 40, 1);
        env.AddDraftTextDocument(Project01, 40, 2);
        const string expected = "\\id MAT\r\n\\c 1\r\n\\v 1 Verse 1";
        env.ParatextService.ConvertUsxToUsfm(Arg.Any<UserSecret>(), Arg.Any<string>(), 40, Arg.Any<XDocument>())
            .Returns(expected);

        // SUT
        DraftUsfmDto actual = await env.Service.GetBuildDraftUsfmAsync(
            User01,
            Project01,
            ServalBuildId01,
            draftUsfmConfig: null,
            isServalAdmin: false,
            CancellationToken.None
        );

        Assert.AreEqual(ServalBuildId01, actual.BuildId);
        Assert.AreEqual(1, actual.Books.Count);
        Assert.AreEqual("MAT", actual.Books[0].BookId);
        Assert.AreEqual(new[] { 1, 2 }, actual.Books[0].Chapters);
        Assert.AreEqual(expected, actual.Books[0].Usfm);
    }

    [Test]
    public async Task GetBuildDraftUsfmAsync_BookOnlyDraftedTermResolvesToSavedDraftChapters()
    {
        // Set up test environment
        var env = new TestEnvironment();
        env.SetupPreTranslationBuilds((ServalBuildId01, "MAT", DateTime.UtcNow.AddHours(-1), JobState.Completed));
        env.AddDraftTextDocument(Project01, 40, 2);
        env.AddDraftTextDocument(Project01, 40, 5);
        env.ParatextService.ConvertUsxToUsfm(Arg.Any<UserSecret>(), Arg.Any<string>(), 40, Arg.Any<XDocument>())
            .Returns(TestUsfm);

        // SUT
        DraftUsfmDto actual = await env.Service.GetBuildDraftUsfmAsync(
            User01,
            Project01,
            ServalBuildId01,
            draftUsfmConfig: null,
            isServalAdmin: false,
            CancellationToken.None
        );

        // The build's range has no chapter detail, so the saved draft documents determine the chapters
        Assert.AreEqual(1, actual.Books.Count);
        Assert.AreEqual(new[] { 2, 5 }, actual.Books[0].Chapters);
    }

    [Test]
    public async Task GetBuildDraftUsfmAsync_BuildDoesNotExistThrows()
    {
        // Set up test environment
        var env = new TestEnvironment();
        env.SetupPreTranslationBuilds();

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.GetBuildDraftUsfmAsync(
                User01,
                Project01,
                ServalBuildId01,
                draftUsfmConfig: null,
                isServalAdmin: false,
                CancellationToken.None
            )
        );
    }

    [Test]
    public async Task GetBuildDraftUsfmAsync_BuildNotCompleteThrows()
    {
        // Set up test environment
        var env = new TestEnvironment();
        env.SetupPreTranslationBuilds((ServalBuildId01, "MAT1-2", DateTime.UtcNow.AddHours(-1), JobState.Active));

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.GetBuildDraftUsfmAsync(
                User01,
                Project01,
                ServalBuildId01,
                draftUsfmConfig: null,
                isServalAdmin: false,
                CancellationToken.None
            )
        );
    }

    [Test]
    public async Task GetBuildDraftUsfmAsync_OlderBuildOnlyReturnsChaptersItDrafted()
    {
        // Set up test environment
        var env = new TestEnvironment();
        env.SetupPreTranslationBuilds(
            (ServalBuildId01, "MAT1", DateTime.UtcNow.AddHours(-2), JobState.Completed),
            (ServalBuildId02, "MAT2", DateTime.UtcNow.AddHours(-1), JobState.Completed)
        );
        env.AddDraftTextDocument(Project01, 40, 1);
        env.AddDraftTextDocument(Project01, 40, 2);
        env.ParatextService.ConvertUsxToUsfm(Arg.Any<UserSecret>(), Arg.Any<string>(), 40, Arg.Any<XDocument>())
            .Returns(TestUsfm);

        // SUT
        DraftUsfmDto actual = await env.Service.GetBuildDraftUsfmAsync(
            User01,
            Project01,
            ServalBuildId01,
            draftUsfmConfig: null,
            isServalAdmin: false,
            CancellationToken.None
        );

        // Only the chapter drafted by the older build is returned, not the chapter drafted by the newer build
        Assert.AreEqual(1, actual.Books.Count);
        Assert.AreEqual(new[] { 1 }, actual.Books[0].Chapters);
    }

    [Test]
    public async Task GetBuildDraftUsfmAsync_OlderBuildDoesNotFallBackToServal()
    {
        // Set up test environment
        var env = new TestEnvironment();
        env.SetupPreTranslationBuilds(
            (ServalBuildId01, "MAT1", DateTime.UtcNow.AddHours(-2), JobState.Completed),
            (ServalBuildId02, "MAT2", DateTime.UtcNow.AddHours(-1), JobState.Completed)
        );

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.GetBuildDraftUsfmAsync(
                User01,
                Project01,
                ServalBuildId01,
                draftUsfmConfig: null,
                isServalAdmin: false,
                CancellationToken.None
            )
        );

        // Serval only retains the latest completed build's pre-translations
        await env
            .PreTranslationService.DidNotReceiveWithAnyArgs()
            .GetPreTranslationUsfmAsync(
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<DraftUsfmConfig>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Test]
    public async Task GetBuildDraftUsfmAsync_LatestBuildFallsBackToServal()
    {
        // Set up test environment
        var env = new TestEnvironment();
        await env.Projects.UpdateAsync(Project01, u => u.Set(p => p.Name, "Project 01"));
        env.SetupPreTranslationBuilds(
            (ServalBuildId01, "MAT1", DateTime.UtcNow.AddHours(-2), JobState.Completed),
            (ServalBuildId02, "MAT2", DateTime.UtcNow.AddHours(-1), JobState.Completed)
        );
        env.PreTranslationService.GetPreTranslationUsfmAsync(
                Project01,
                40,
                0,
                Arg.Any<DraftUsfmConfig>(),
                CancellationToken.None
            )
            .Returns(Task.FromResult(TestUsfm));

        // SUT
        DraftUsfmDto actual = await env.Service.GetBuildDraftUsfmAsync(
            User01,
            Project01,
            ServalBuildId02,
            draftUsfmConfig: null,
            isServalAdmin: false,
            CancellationToken.None
        );

        // The USFM from Serval is missing the leading \id line, so one is added
        Assert.AreEqual(1, actual.Books.Count);
        Assert.AreEqual(new[] { 2 }, actual.Books[0].Chapters);
        Assert.AreEqual($"\\id MAT - Project 01\n{TestUsfm}", actual.Books[0].Usfm);
    }

    [Test]
    public async Task GetBuildDraftUsfmAsync_ServalFallbackReportsChaptersFromTheUsfm()
    {
        // Set up test environment
        var env = new TestEnvironment();
        env.SetupPreTranslationBuilds((ServalBuildId01, "MAT", DateTime.UtcNow.AddHours(-1), JobState.Completed));

        // No draft documents are saved, and the build's range has no chapter detail,
        // so the chapters come from the USFM that Serval returns
        env.PreTranslationService.GetPreTranslationUsfmAsync(
                Project01,
                40,
                0,
                Arg.Any<DraftUsfmConfig>(),
                CancellationToken.None
            )
            .Returns(Task.FromResult("\\id MAT\n\\c 2\n\\v 1 Verse 1\n\\c 5\n\\v 1 Verse 1"));

        // SUT
        DraftUsfmDto actual = await env.Service.GetBuildDraftUsfmAsync(
            User01,
            Project01,
            ServalBuildId01,
            draftUsfmConfig: null,
            isServalAdmin: false,
            CancellationToken.None
        );

        Assert.AreEqual(1, actual.Books.Count);
        Assert.AreEqual(new[] { 2, 5 }, actual.Books[0].Chapters);
    }

    [Test]
    public async Task GetBuildDraftUsfmAsync_CustomFormatOnlyAvailableForLatestBuild()
    {
        // Set up test environment
        var env = new TestEnvironment();
        env.SetupPreTranslationBuilds(
            (ServalBuildId01, "MAT1", DateTime.UtcNow.AddHours(-2), JobState.Completed),
            (ServalBuildId02, "MAT2", DateTime.UtcNow.AddHours(-1), JobState.Completed)
        );
        env.AddDraftTextDocument(Project01, 40, 1);

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.GetBuildDraftUsfmAsync(
                User01,
                Project01,
                ServalBuildId01,
                draftUsfmConfig: new DraftUsfmConfig { ParagraphFormat = ParagraphBreakFormatOptions.Remove },
                isServalAdmin: false,
                CancellationToken.None
            )
        );
    }

    [Test]
    public async Task GetBuildDraftUsfmAsync_CustomFormatRetrievesFromServal()
    {
        // Set up test environment
        var env = new TestEnvironment();
        env.SetupPreTranslationBuilds((ServalBuildId01, "MAT1-2", DateTime.UtcNow.AddHours(-1), JobState.Completed));
        env.AddDraftTextDocument(Project01, 40, 1);
        env.AddDraftTextDocument(Project01, 40, 2);
        var config = new DraftUsfmConfig { ParagraphFormat = ParagraphBreakFormatOptions.Remove };
        env.PreTranslationService.GetPreTranslationUsfmAsync(
                Project01,
                40,
                0,
                Arg.Any<DraftUsfmConfig>(),
                CancellationToken.None
            )
            .Returns(Task.FromResult(TestUsfm));

        // SUT
        DraftUsfmDto actual = await env.Service.GetBuildDraftUsfmAsync(
            User01,
            Project01,
            ServalBuildId01,
            draftUsfmConfig: config,
            isServalAdmin: false,
            CancellationToken.None
        );

        // The custom format is applied by Serval, so the local snapshots are not used
        Assert.AreEqual(1, actual.Books.Count);
        await env
            .PreTranslationService.Received(1)
            .GetPreTranslationUsfmAsync(
                Project01,
                40,
                0,
                Arg.Is<DraftUsfmConfig>(d => d.ParagraphFormat == config.ParagraphFormat),
                CancellationToken.None
            );
    }

    [Test]
    public async Task GetBuildDraftUsfmAsync_LegacyBuildWithNoRangesServesSavedDraftDocuments()
    {
        // Set up test environment
        var env = new TestEnvironment();
        env.SetupPreTranslationBuilds((ServalBuildId01, null, DateTime.UtcNow.AddHours(-1), JobState.Completed));

        // The saved draft documents are the authority: GEN 3 has a draft, and MAT 1 has a draft even though
        // MAT is not in the project texts (books can be drafted without being added to the project, or removed)
        env.AddDraftTextDocument(Project01, 1, 3);
        env.AddDraftTextDocument(Project01, 40, 1);
        env.ParatextService.ConvertUsxToUsfm(
                Arg.Any<UserSecret>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<XDocument>()
            )
            .Returns(TestUsfm);

        // SUT
        DraftUsfmDto actual = await env.Service.GetBuildDraftUsfmAsync(
            User01,
            Project01,
            ServalBuildId01,
            draftUsfmConfig: null,
            isServalAdmin: false,
            CancellationToken.None
        );

        Assert.AreEqual(2, actual.Books.Count);
        Assert.AreEqual("GEN", actual.Books[0].BookId);
        Assert.AreEqual(new[] { 3 }, actual.Books[0].Chapters);
        Assert.AreEqual("MAT", actual.Books[1].BookId);
        Assert.AreEqual(new[] { 1 }, actual.Books[1].Chapters);
    }

    [Test]
    public async Task GetBuildDraftUsfmAsync_ServalAdminDoesNotNeedPermission()
    {
        // Set up test environment
        var env = new TestEnvironment();
        env.SetupPreTranslationBuilds((ServalBuildId01, "MAT1", DateTime.UtcNow.AddHours(-1), JobState.Completed));
        env.AddDraftTextDocument(Project01, 40, 1);
        env.ParatextService.ConvertUsxToUsfm(Arg.Any<UserSecret>(), Arg.Any<string>(), 40, Arg.Any<XDocument>())
            .Returns(TestUsfm);

        // SUT
        DraftUsfmDto actual = await env.Service.GetBuildDraftUsfmAsync(
            User02,
            Project01,
            ServalBuildId01,
            draftUsfmConfig: null,
            isServalAdmin: true,
            CancellationToken.None
        );

        Assert.AreEqual(1, actual.Books.Count);
    }

    [Test]
    public async Task GetBuildDraftUsfmAsync_NoPermissionThrows()
    {
        // Set up test environment
        var env = new TestEnvironment();

        // SUT
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            env.Service.GetBuildDraftUsfmAsync(
                User02,
                Project01,
                ServalBuildId01,
                draftUsfmConfig: null,
                isServalAdmin: false,
                CancellationToken.None
            )
        );
    }

    [Test]
    public async Task GetBuildDraftUsfmAsync_MissingUserSecretThrows()
    {
        // Set up test environment
        var env = new TestEnvironment();
        await env.UserSecrets.DeleteAllAsync(_ => true);

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.GetBuildDraftUsfmAsync(
                User01,
                Project01,
                ServalBuildId01,
                draftUsfmConfig: null,
                isServalAdmin: false,
                CancellationToken.None
            )
        );
    }

    [Test]
    public async Task GetBuildsAsync_NoPermission()
    {
        // Set up test environment
        var env = new TestEnvironment();

        // SUT
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            env.Service.GetBuildsAsync(User02, Project01, isServalAdmin: false, CancellationToken.None)
        );
    }

    [Test]
    public async Task GetBuildsAsync_NoProject()
    {
        // Set up test environment
        var env = new TestEnvironment();

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.GetBuildsAsync(User01, "invalid_project_id", isServalAdmin: false, CancellationToken.None)
        );
    }

    [Test]
    public async Task GetBuildsAsync_NoTranslationEngine()
    {
        // Set up test environment
        var env = new TestEnvironment();

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.GetBuildsAsync(User01, Project03, isServalAdmin: false, CancellationToken.None)
        );
    }

    [Test]
    public async Task GetBuildsAsync_QueuedState()
    {
        // Set up test environment
        var env = new TestEnvironment();
        await env.QueueBuildAsync(Project01, dateTime: DateTime.UtcNow);
        env.TranslationEnginesClient.GetAllBuildsAsync(TranslationEngine01, CancellationToken.None)
            .Returns(Task.FromResult<IList<TranslationBuild>>([]));
        env.EventMetricService.GetEventMetricsAsync(Project01, Arg.Any<EventScope[]?>(), Arg.Any<string[]>())
            .Returns(Task.FromResult(QueryResults<EventMetric>.Empty));

        // SUT
        IReadOnlyList<ServalBuildDto> builds = await env.Service.GetBuildsAsync(
            User02,
            Project01,
            isServalAdmin: true,
            CancellationToken.None
        );

        Assert.AreEqual(1, builds.Count);
        Assert.AreEqual(MachineApiService.BuildStateQueued, builds[0].State);
        Assert.AreEqual(Project01, builds[0].Id);
    }

    [Test]
    public async Task GetBuildsAsync_TaskCanceled()
    {
        // Set up test environment
        var env = new TestEnvironment();
        await env.QueueBuildAsync(Project01, dateTime: DateTime.UtcNow);
        env.TranslationEnginesClient.GetAllBuildsAsync(TranslationEngine01, CancellationToken.None)
            .Throws(new TaskCanceledException());

        // SUT
        IReadOnlyList<ServalBuildDto> builds = await env.Service.GetBuildsAsync(
            User02,
            Project01,
            isServalAdmin: true,
            CancellationToken.None
        );

        Assert.AreEqual(0, builds.Count);
    }

    [Test]
    public async Task GetBuildsSinceAsync_NoPermission()
    {
        // Set up test environment
        var env = new TestEnvironment();

        // SUT
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            env.Service.GetBuildsSinceAsync(
                User02,
                isServalAdmin: false,
                DateTimeOffset.UtcNow,
                sfProjectId: null,
                CancellationToken.None
            )
        );
    }

    [Test]
    public async Task GetBuildsSinceAsync_ReturnsBuildReport()
    {
        // Set up test environment
        var env = new TestEnvironment();
        SFProjectSecret project02Secret = env.ProjectSecrets.Get(Project02);
        project02Secret.ServalData!.PreTranslationEngineId = "differentEngine";
        env.ProjectSecrets.Replace(project02Secret);
        SFProject project01 = env.Projects.Get(Project01);
        project01.Name = "Project 1";
        env.Projects.Replace(project01);
        DateTimeOffset dateCreated = DateTimeOffset.UtcNow.AddDays(-2);
        DateTimeOffset dateStarted = dateCreated.AddHours(6);
        DateTimeOffset dateFinished = dateCreated.AddDays(1);
        DateTimeOffset dateCompleted = dateFinished.AddSeconds(1);
        TranslationBuild translationBuild = new TranslationBuild
        {
            Id = ServalBuildId01,
            Engine = { Id = TranslationEngine01 },
            State = JobState.Completed,
            DateCreated = dateCreated,
            DateStarted = dateStarted,
            DateCompleted = dateCompleted,
            DateFinished = dateFinished,
        };
        env.TranslationBuildsClient.GetAllBuildsCreatedAfterAsync(
                Arg.Any<DateTimeOffset>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult<IList<TranslationBuild>>([translationBuild]));
        const string draftGenerationRequestId = "draft-req";
        env.SetDraftGenerationMetricAssociation(draftGenerationRequestId);
        await env.SetupDraftMetricsAsync(Project01, ServalBuildId01);

        // SUT
        IReadOnlyList<ServalBuildReportDto> reports = await env.Service.GetBuildsSinceAsync(
            User01,
            isServalAdmin: true,
            dateCreated.AddDays(-3),
            sfProjectId: null,
            CancellationToken.None
        );

        Assert.AreEqual(1, reports.Count);
        ServalBuildReportDto report = reports[0];
        Assert.IsNotNull(report.Build);
        Assert.IsNotNull(report.Project);
        Assert.AreEqual(Project01, report.Project!.SFProjectId);
        Assert.AreEqual(project01.ParatextId, report.Project.PTProjectId);
        Assert.AreEqual(project01.ShortName, report.Project.ShortName);
        Assert.AreEqual(project01.Name, report.Project.Name);
        Assert.AreEqual(dateCreated, report.Timeline.ServalCreated);
        Assert.AreEqual(dateStarted, report.Timeline.ServalStarted);
        Assert.AreEqual(dateCompleted, report.Timeline.ServalCompleted);
        Assert.AreEqual(dateFinished, report.Timeline.ServalFinished);
        Assert.AreEqual(draftGenerationRequestId, report.DraftGenerationRequestId);
        Assert.NotZero(report.BuildConfidences!.BookConfidences.Count);
        Assert.NotZero(report.BuildConfidences!.ChapterConfidences.Count);
        Assert.NotZero(report.BuildConfidences!.VerseConfidences.Count);
    }

    [Test]
    public async Task GetBuildsSinceAsync_OnlyQueriesProjectBuildsWhenProjectSpecified()
    {
        var env = new TestEnvironment();
        DateTimeOffset beginning = DateTimeOffset.UtcNow.AddDays(-5);
        env.TranslationEnginesClient.GetAllBuildsAsync(TranslationEngine01, CancellationToken.None)
            .Returns(
                Task.FromResult<IList<TranslationBuild>>([
                    new TranslationBuild
                    {
                        Id = ServalBuildId01,
                        Engine = { Id = TranslationEngine01 },
                        State = JobState.Completed,
                        DateCreated = DateTimeOffset.UtcNow.AddDays(-1),
                    },
                    new TranslationBuild
                    {
                        Id = "oldBuild",
                        Engine = { Id = TranslationEngine01 },
                        State = JobState.Completed,
                        DateCreated = beginning.AddDays(-1),
                    },
                ])
            );
        env.SetEmptyDraftGenerationMetricAssociations();

        // SUT
        IReadOnlyList<ServalBuildReportDto> reports = await env.Service.GetBuildsSinceAsync(
            User01,
            isServalAdmin: true,
            beginning,
            Project01,
            CancellationToken.None
        );

        Assert.AreEqual(1, reports.Count);
        Assert.AreEqual(ServalBuildId01, reports[0].Build!.AdditionalInfo!.BuildId);
        await env.TranslationBuildsClient.DidNotReceiveWithAnyArgs().GetAllBuildsCreatedAfterAsync(default, default);
    }

    [Test]
    public async Task GetBuildsSinceAsync_ReturnsEmptyArrayWhenProjectBuildsNotFound()
    {
        var env = new TestEnvironment();
        env.TranslationEnginesClient.GetAllBuildsAsync(TranslationEngine01, CancellationToken.None)
            .Throws(ServalApiExceptions.NotFound);
        env.SetEmptyDraftGenerationMetricAssociations();

        // SUT
        IReadOnlyList<ServalBuildReportDto> reports = await env.Service.GetBuildsSinceAsync(
            User01,
            isServalAdmin: true,
            beginning: null,
            Project01,
            CancellationToken.None
        );

        Assert.IsEmpty(reports);
    }

    [Test]
    public async Task GetBuildsSinceAsync_ReturnsAllProjectBuildsWhenNoDateSpecified()
    {
        var env = new TestEnvironment();
        env.TranslationEnginesClient.GetAllBuildsAsync(TranslationEngine01, CancellationToken.None)
            .Returns(
                Task.FromResult<IList<TranslationBuild>>([
                    new TranslationBuild
                    {
                        Id = ServalBuildId01,
                        Engine = { Id = TranslationEngine01 },
                        State = JobState.Completed,
                        DateCreated = DateTimeOffset.UtcNow.AddYears(-3),
                    },
                    new TranslationBuild
                    {
                        Id = "otherBuild",
                        Engine = { Id = TranslationEngine01 },
                        State = JobState.Completed,
                        DateCreated = DateTimeOffset.UtcNow.AddDays(-1),
                    },
                ])
            );
        env.SetEmptyDraftGenerationMetricAssociations();

        // SUT
        IReadOnlyList<ServalBuildReportDto> reports = await env.Service.GetBuildsSinceAsync(
            User01,
            isServalAdmin: true,
            beginning: null,
            Project01,
            CancellationToken.None
        );

        Assert.AreEqual(2, reports.Count);
    }

    [Test]
    public async Task GetBuildsSinceAsync_IncludesDeploymentVersion()
    {
        var env = new TestEnvironment();
        const string deploymentVersion = "v2.3.4";
        DateTimeOffset beginning = DateTimeOffset.UtcNow.AddDays(-1);
        env.TranslationBuildsClient.GetAllBuildsCreatedAfterAsync(beginning, CancellationToken.None)
            .Returns(
                Task.FromResult<IList<TranslationBuild>>([
                    new TranslationBuild
                    {
                        Id = ServalBuildId01,
                        Engine = { Id = TranslationEngine01 },
                        State = JobState.Completed,
                        DeploymentVersion = deploymentVersion,
                    },
                ])
            );
        env.SetEmptyDraftGenerationMetricAssociations();

        // SUT
        IReadOnlyList<ServalBuildReportDto> reports = await env.Service.GetBuildsSinceAsync(
            User01,
            isServalAdmin: true,
            beginning,
            sfProjectId: null,
            CancellationToken.None
        );

        Assert.AreEqual(1, reports.Count);
        Assert.AreEqual(deploymentVersion, reports[0].Build?.DeploymentVersion);
    }

    [Test]
    public async Task GetBuildsSinceAsync_IncludesExecutionData()
    {
        var env = new TestEnvironment();
        const int trainCount = 1234;
        const int pretranslateCount = 567;
        const string sourceLanguageTag = "es";
        const string targetLanguageTag = "en";
        const bool isTrainFilteredByChapter = true;
        const bool isPretranslateFilteredByChapter = true;
        const string resolvedSourceLanguage = "es_MX";
        const string resolvedTargetLanguage = "en_NZ";
        const double averagePretranslationConfidence = 0.5;
        const bool diagnosticsTruncated = true;
        const decimal totalCostCredits = 123.0M;
        const int totalInputTokens = 456;
        const int totalOutputTokens = 789;
        var diagnostic = new Diagnostic
        {
            Category = "MODEL",
            Code = "MODEL-0003",
            Message =
                "The average pretranslation model confidence 0.18819426932823188 in book HAG is unusually low for the base model Unknown.",
            Severity = DiagnosticSeverity.Warn,
            Data =
            {
                { "bookId", "HAG" },
                { "averagePretranslationConfidence", 0.18819426932823188 },
                { "modelName", "Unknown" },
            },
        };
        DateTimeOffset beginning = DateTimeOffset.UtcNow.AddDays(-1);
        env.TranslationBuildsClient.GetAllBuildsCreatedAfterAsync(beginning, CancellationToken.None)
            .Returns(
                Task.FromResult<IList<TranslationBuild>>([
                    new TranslationBuild
                    {
                        Id = ServalBuildId01,
                        Engine = { Id = TranslationEngine01 },
                        State = JobState.Completed,
                        ExecutionData = new ExecutionData
                        {
                            TrainCount = trainCount,
                            PretranslateCount = pretranslateCount,
                            EngineSourceLanguageTag = sourceLanguageTag,
                            EngineTargetLanguageTag = targetLanguageTag,
                            IsTrainFilteredByChapter = isTrainFilteredByChapter,
                            IsPretranslateFilteredByChapter = isPretranslateFilteredByChapter,
                            ResolvedSourceLanguage = resolvedSourceLanguage,
                            ResolvedTargetLanguage = resolvedTargetLanguage,
                            AveragePretranslationConfidence = averagePretranslationConfidence,
                            DiagnosticsTruncated = diagnosticsTruncated,
                            Diagnostics =
                            [
                                new Diagnostic
                                {
                                    Category = diagnostic.Category,
                                    Code = diagnostic.Code,
                                    Data = diagnostic.Data,
                                    Message = diagnostic.Message,
                                    Severity = diagnostic.Severity,
                                },
                            ],
                            Usage = new BuildUsage
                            {
                                TotalCostCredits = totalCostCredits,
                                TotalInputTokens = totalInputTokens,
                                TotalOutputTokens = totalOutputTokens,
                            },
                        },
                    },
                ])
            );
        env.SetEmptyDraftGenerationMetricAssociations();

        IReadOnlyList<ServalBuildReportDto> reports = await env.Service.GetBuildsSinceAsync(
            User01,
            isServalAdmin: true,
            beginning,
            sfProjectId: null,
            CancellationToken.None
        );

        Assert.That(reports, Has.Count.EqualTo(1));
        ServalBuildDto? build = reports[0].Build;
        Assert.That(build, Is.Not.Null);
        Assert.That(build!.ExecutionData, Is.Not.Null);
        Assert.That(build.ExecutionData!.Usage, Is.Not.Null);
        Assert.That(build.ExecutionData.TrainCount, Is.EqualTo(trainCount));
        Assert.That(build.ExecutionData.PretranslateCount, Is.EqualTo(pretranslateCount));
        Assert.That(build.ExecutionData.SourceLanguageTag, Is.EqualTo(sourceLanguageTag));
        Assert.That(build.ExecutionData.TargetLanguageTag, Is.EqualTo(targetLanguageTag));
        Assert.That(build.ExecutionData.IsTrainFilteredByChapter, Is.EqualTo(isTrainFilteredByChapter));
        Assert.That(build.ExecutionData.IsPretranslateFilteredByChapter, Is.EqualTo(isPretranslateFilteredByChapter));
        Assert.That(build.ExecutionData.ResolvedSourceLanguage, Is.EqualTo(resolvedSourceLanguage));
        Assert.That(build.ExecutionData.ResolvedTargetLanguage, Is.EqualTo(resolvedTargetLanguage));
        Assert.That(build.ExecutionData.AveragePretranslationConfidence, Is.EqualTo(averagePretranslationConfidence));
        Assert.That(build.ExecutionData.DiagnosticsTruncated, Is.EqualTo(diagnosticsTruncated));
        Assert.That(build.ExecutionData.Diagnostics, Has.Count.EqualTo(1));
        Assert.That(build.ExecutionData.Diagnostics[0].Category, Is.EqualTo(diagnostic.Category));
        Assert.That(build.ExecutionData.Diagnostics[0].Code, Is.EqualTo(diagnostic.Code));
        Assert.That(build.ExecutionData.Diagnostics[0].Data, Is.EqualTo(diagnostic.Data).UsingPropertiesComparer());
        Assert.That(build.ExecutionData.Diagnostics[0].Message, Is.EqualTo(diagnostic.Message));
        Assert.That((int)build.ExecutionData.Diagnostics[0].Severity, Is.EqualTo((int)diagnostic.Severity));
        Assert.That(build.ExecutionData.Usage!.TotalCostCredits, Is.EqualTo(totalCostCredits));
        Assert.That(build.ExecutionData.Usage!.TotalInputTokens, Is.EqualTo(totalInputTokens));
        Assert.That(build.ExecutionData.Usage!.TotalOutputTokens, Is.EqualTo(totalOutputTokens));
    }

    [Test]
    [Obsolete("Legacy diagnostic messages from Serval 1.19 and earlier")]
    public async Task GetBuildsSinceAsync_DoesNotIncludeWarningsWhenDiagnosticMessagesPresent()
    {
        var env = new TestEnvironment();
        DateTimeOffset beginning = DateTimeOffset.UtcNow.AddDays(-1);
        var diagnostic = new Diagnostic
        {
            Category = "MODEL",
            Code = "MODEL-0003",
            Message =
                "The average pretranslation model confidence 0.18819426932823188 in book HAG is unusually low for the base model Unknown.",
            Severity = DiagnosticSeverity.Warn,
            Data =
            {
                { "bookId", "HAG" },
                { "averagePretranslationConfidence", 0.18819426932823188 },
                { "modelName", "Unknown" },
            },
        };
        env.TranslationBuildsClient.GetAllBuildsCreatedAfterAsync(beginning, CancellationToken.None)
            .Returns(
                Task.FromResult<IList<TranslationBuild>>([
                    new TranslationBuild
                    {
                        Id = ServalBuildId01,
                        Engine = { Id = TranslationEngine01 },
                        State = JobState.Completed,
                        ExecutionData = new ExecutionData
                        {
                            Warnings = ["This should not create a diagnostic message"],
                            Diagnostics =
                            [
                                new Diagnostic
                                {
                                    Category = diagnostic.Category,
                                    Code = diagnostic.Code,
                                    Data = diagnostic.Data,
                                    Message = diagnostic.Message,
                                    Severity = diagnostic.Severity,
                                },
                            ],
                        },
                    },
                ])
            );
        env.SetEmptyDraftGenerationMetricAssociations();

        IReadOnlyList<ServalBuildReportDto> reports = await env.Service.GetBuildsSinceAsync(
            User01,
            isServalAdmin: true,
            beginning,
            sfProjectId: null,
            CancellationToken.None
        );

        Assert.AreEqual(1, reports.Count);
        ServalBuildDto? build = reports[0].Build;
        Assert.IsNotNull(build);
        Assert.IsNotNull(build!.ExecutionData);
        Assert.That(build.ExecutionData!.Diagnostics, Has.Count.EqualTo(1));
        Assert.That(build.ExecutionData.Diagnostics[0].Category, Is.EqualTo(diagnostic.Category));
        Assert.That(build.ExecutionData.Diagnostics[0].Code, Is.EqualTo(diagnostic.Code));
        Assert.That(build.ExecutionData.Diagnostics[0].Data, Is.EqualTo(diagnostic.Data).UsingPropertiesComparer());
        Assert.That(build.ExecutionData.Diagnostics[0].Message, Is.EqualTo(diagnostic.Message));
        Assert.That((int)build.ExecutionData.Diagnostics[0].Severity, Is.EqualTo((int)diagnostic.Severity));
    }

    [Test]
    [Obsolete("Legacy diagnostic messages from Serval 1.19 and earlier")]
    public async Task GetBuildsSinceAsync_IncludesWarningsWhenNoDiagnosticMessages()
    {
        var env = new TestEnvironment();
        DateTimeOffset beginning = DateTimeOffset.UtcNow.AddDays(-1);
        const string warning = "An old build warning";
        env.TranslationBuildsClient.GetAllBuildsCreatedAfterAsync(beginning, CancellationToken.None)
            .Returns(
                Task.FromResult<IList<TranslationBuild>>([
                    new TranslationBuild
                    {
                        Id = ServalBuildId01,
                        Engine = { Id = TranslationEngine01 },
                        State = JobState.Completed,
                        ExecutionData = new ExecutionData { Warnings = [warning] },
                    },
                ])
            );
        env.SetEmptyDraftGenerationMetricAssociations();

        IReadOnlyList<ServalBuildReportDto> reports = await env.Service.GetBuildsSinceAsync(
            User01,
            isServalAdmin: true,
            beginning,
            sfProjectId: null,
            CancellationToken.None
        );

        Assert.AreEqual(1, reports.Count);
        ServalBuildDto? build = reports[0].Build;
        Assert.IsNotNull(build);
        Assert.IsNotNull(build!.ExecutionData);
        Assert.AreEqual(warning, build.ExecutionData!.Diagnostics[0].Message);
    }

    [Test]
    public async Task GetBuildsSinceAsync_NullExecutionData_MapsExecutionDataAsNull()
    {
        var env = new TestEnvironment();
        DateTimeOffset beginning = DateTimeOffset.UtcNow.AddDays(-1);
        env.TranslationBuildsClient.GetAllBuildsCreatedAfterAsync(beginning, CancellationToken.None)
            .Returns(
                Task.FromResult<IList<TranslationBuild>>([
                    new TranslationBuild
                    {
                        Id = ServalBuildId01,
                        Engine = { Id = TranslationEngine01 },
                        State = JobState.Completed,
                        ExecutionData = null!,
                    },
                ])
            );
        env.SetEmptyDraftGenerationMetricAssociations();

        IReadOnlyList<ServalBuildReportDto> reports = await env.Service.GetBuildsSinceAsync(
            User01,
            isServalAdmin: true,
            beginning,
            sfProjectId: null,
            CancellationToken.None
        );

        Assert.AreEqual(1, reports.Count);
        ServalBuildDto? build = reports[0].Build;
        Assert.IsNotNull(build);
        Assert.IsNull(build!.ExecutionData);
    }

    [Test]
    public async Task GetBuildsSinceAsync_DuplicateEngineIdsAsync()
    {
        // Suppose multiple records in project secrets indicate that multiple SF projects are using the same Serval
        // translation engine id. This is unexpected and may indicate a problem in the SF DB. But don't crash about it. We'll log an error and pick one of the projects to use.

        // Set up test environment
        var env = new TestEnvironment();
        DateTimeOffset beginning = DateTimeOffset.UtcNow.AddDays(-1);
        env.TranslationBuildsClient.GetAllBuildsCreatedAfterAsync(beginning, CancellationToken.None)
            .Returns(
                Task.FromResult<IList<TranslationBuild>>([
                    new TranslationBuild
                    {
                        Id = ServalBuildId01,
                        Engine = { Id = TranslationEngine01 },
                        State = JobState.Completed,
                    },
                ])
            );
        env.SetEmptyDraftGenerationMetricAssociations();

        Assert.GreaterOrEqual(
            (await env.ProjectSecrets.GetAllAsync()).Count(ps =>
                ps.ServalData?.PreTranslationEngineId == TranslationEngine01
            ),
            2,
            "Invalid test setup."
        );

        // SUT
        IReadOnlyList<ServalBuildReportDto> result = await env.Service.GetBuildsSinceAsync(
            User01,
            isServalAdmin: true,
            beginning,
            sfProjectId: null,
            CancellationToken.None
        );

        Assert.AreEqual(1, result.Count);
        env.MockLogger.AssertHasEvent(logEvent => logEvent.LogLevel == LogLevel.Error);
    }

    [Test]
    public async Task GetBuildsSinceAsync_UnknownProject()
    {
        // Suppose when we look in the SF DB for project information, we don't find any SF projects that we understand
        // to be using a given Serval translation engine id. The project may have existed at SF but was deleted, or
        // something else may be happening. We should have a report of this draft generation request, though without project information.

        // Set up test environment
        var env = new TestEnvironment();
        DateTimeOffset beginning = DateTimeOffset.UtcNow.AddDays(-1);
        env.TranslationBuildsClient.GetAllBuildsCreatedAfterAsync(beginning, CancellationToken.None)
            .Returns(
                Task.FromResult<IList<TranslationBuild>>([
                    new TranslationBuild
                    {
                        Id = ServalBuildId01,
                        Engine = { Id = "some-unrecognized-engine-id" },
                        State = JobState.Completed,
                    },
                ])
            );

        // SUT
        IReadOnlyList<ServalBuildReportDto> reports = await env.Service.GetBuildsSinceAsync(
            User01,
            isServalAdmin: true,
            beginning,
            sfProjectId: null,
            CancellationToken.None
        );

        Assert.AreEqual(1, reports.Count);
        Assert.IsNull(reports[0].Project);
    }

    [Test]
    public async Task GetBuildsSinceAsync_ScriptureRangesIncludeProjectNames()
    {
        // When scripture ranges reference different source projects (not the target), the returned report should
        // include the short name and name of each referenced project in the scripture range entries.

        // Set up test environment
        var env = new TestEnvironment();
        SFProjectSecret project02Secret = env.ProjectSecrets.Get(Project02);
        project02Secret.ServalData!.PreTranslationEngineId = "differentEngine";
        env.ProjectSecrets.Replace(project02Secret);

        // Configure project names for source projects
        SFProject project02 = env.Projects.Get(Project02);
        project02.ShortName = "SRC";
        project02.Name = "Source Project";
        env.Projects.Replace(project02);

        SFProject project03 = env.Projects.Get(Project03);
        project03.ShortName = "TRN";
        project03.Name = "Training Source";
        env.Projects.Replace(project03);

        DateTimeOffset dateCreated = DateTimeOffset.UtcNow.AddDays(-2);
        TranslationBuild translationBuild = new TranslationBuild
        {
            Id = ServalBuildId01,
            Engine = { Id = TranslationEngine01 },
            State = JobState.Completed,
            DateCreated = dateCreated,
        };
        env.TranslationBuildsClient.GetAllBuildsCreatedAfterAsync(
                Arg.Any<DateTimeOffset>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult<IList<TranslationBuild>>([translationBuild]));

        const string trainingRange = "GEN;EXO";
        const string translationRange = "LEV;NUM";
        env.EventMetricService.GetEventMetricsAsync(
                Arg.Any<string?>(),
                Arg.Any<EventScope[]?>(),
                Arg.Any<string[]>(),
                Arg.Any<DateTime?>(),
                Arg.Any<DateTime?>(),
                Arg.Any<int>(),
                Arg.Any<int>()
            )
            .Returns(
                Task.FromResult(
                    new QueryResults<EventMetric>
                    {
                        Results =
                        [
                            new EventMetric
                            {
                                EventType = nameof(MachineProjectService.BuildProjectAsync),
                                Payload =
                                {
                                    {
                                        "buildConfig",
                                        BsonDocument.Parse(
                                            JsonConvert.SerializeObject(
                                                new BuildConfig
                                                {
                                                    TrainingScriptureRanges =
                                                    [
                                                        new ProjectScriptureRange
                                                        {
                                                            ProjectId = Project03,
                                                            ScriptureRange = trainingRange,
                                                        },
                                                    ],
                                                    TranslationScriptureRanges =
                                                    [
                                                        new ProjectScriptureRange
                                                        {
                                                            ProjectId = Project02,
                                                            ScriptureRange = translationRange,
                                                        },
                                                    ],
                                                    ProjectId = Project01,
                                                }
                                            )
                                        )
                                    },
                                },
                                ProjectId = Project01,
                                Result = new BsonString(ServalBuildId01),
                                Scope = EventScope.Drafting,
                            },
                        ],
                        UnpagedCount = 1,
                    }
                )
            );

        // SUT
        IReadOnlyList<ServalBuildReportDto> reports = await env.Service.GetBuildsSinceAsync(
            User01,
            isServalAdmin: true,
            dateCreated.AddDays(-3),
            sfProjectId: null,
            CancellationToken.None
        );

        Assert.AreEqual(1, reports.Count);
        ServalBuildReportDto report = reports[0];

        // Training scripture ranges should have Project03's short name and name
        BuildReportProjectScriptureRange trainingEntry = report.Config.TrainingScriptureRanges.Single();
        Assert.AreEqual(Project03, trainingEntry.SFProjectId);
        Assert.AreEqual(trainingRange, trainingEntry.ScriptureRange);
        Assert.AreEqual("TRN", trainingEntry.ShortName);
        Assert.AreEqual("Training Source", trainingEntry.Name);

        // Translation scripture ranges should have Project02's short name and name
        BuildReportProjectScriptureRange translationEntry = report.Config.TranslationScriptureRanges.Single();
        Assert.AreEqual(Project02, translationEntry.SFProjectId);
        Assert.AreEqual(translationRange, translationEntry.ScriptureRange);
        Assert.AreEqual("SRC", translationEntry.ShortName);
        Assert.AreEqual("Source Project", translationEntry.Name);
    }

    [Test]
    public async Task GetBuildsSinceAsync_IncludesEventsOnlyReports()
    {
        // When there are SF draft generation events without a corresponding Serval build, they should appear as
        // events-only reports with a null Build and appropriate status.

        // Set up test environment
        var env = new TestEnvironment();
        DateTimeOffset beginning = DateTimeOffset.UtcNow.AddDays(-7);
        env.TranslationBuildsClient.GetAllBuildsCreatedAfterAsync(beginning, CancellationToken.None)
            .Returns(Task.FromResult<IList<TranslationBuild>>([]));

        // Set up events that don't match any Serval build
        env.EventMetricService.GetEventMetricsAsync(
                Arg.Any<string?>(),
                Arg.Any<EventScope[]?>(),
                Arg.Any<string[]>(),
                Arg.Any<DateTime?>(),
                Arg.Any<DateTime?>(),
                Arg.Any<int>(),
                Arg.Any<int>()
            )
            .Returns(
                Task.FromResult(
                    new QueryResults<EventMetric>
                    {
                        Results =
                        [
                            new EventMetric
                            {
                                EventType = nameof(MachineApiService.StartPreTranslationBuildAsync),
                                ProjectId = Project01,
                                UserId = User01,
                                Tags = new Dictionary<string, BsonValue>
                                {
                                    { MachineProjectService.DraftGenerationRequestIdKey, "orphan-request-1" },
                                },
                            },
                        ],
                        UnpagedCount = 1,
                    }
                )
            );

        // SUT
        IReadOnlyList<ServalBuildReportDto> reports = await env.Service.GetBuildsSinceAsync(
            User01,
            isServalAdmin: true,
            beginning,
            sfProjectId: null,
            CancellationToken.None
        );

        Assert.AreEqual(1, reports.Count);
        Assert.IsNull(reports[0].Build);
        Assert.AreEqual(DraftGenerationBuildStatus.UserRequested, reports[0].Status);
        Assert.AreEqual("orphan-request-1", reports[0].DraftGenerationRequestId);
        Assert.AreEqual(User01, reports[0].RequesterSFUserId);
    }

    [Test]
    public async Task GetBuildsSinceAsync_SkipsEventsWithNullProjectId()
    {
        // Events with no ProjectId should be skipped and not included in the results.

        var env = new TestEnvironment();
        DateTimeOffset beginning = DateTimeOffset.UtcNow.AddDays(-7);
        env.TranslationBuildsClient.GetAllBuildsCreatedAfterAsync(beginning, CancellationToken.None)
            .Returns(Task.FromResult<IList<TranslationBuild>>([]));

        // Set up an event with null ProjectId
        env.EventMetricService.GetEventMetricsAsync(
                Arg.Any<string?>(),
                Arg.Any<EventScope[]?>(),
                Arg.Any<string[]>(),
                Arg.Any<DateTime?>(),
                Arg.Any<DateTime?>(),
                Arg.Any<int>(),
                Arg.Any<int>()
            )
            .Returns(
                Task.FromResult(
                    new QueryResults<EventMetric>
                    {
                        Results =
                        [
                            new EventMetric
                            {
                                EventType = nameof(MachineApiService.StartPreTranslationBuildAsync),
                                ProjectId = null,
                                UserId = User01,
                                Tags = new Dictionary<string, BsonValue>
                                {
                                    { MachineProjectService.DraftGenerationRequestIdKey, "null-project-request" },
                                },
                            },
                        ],
                        UnpagedCount = 1,
                    }
                )
            );

        // SUT
        IReadOnlyList<ServalBuildReportDto> reports = await env.Service.GetBuildsSinceAsync(
            User01,
            isServalAdmin: true,
            beginning,
            sfProjectId: null,
            CancellationToken.None
        );

        // Events with null ProjectId should be skipped entirely
        Assert.AreEqual(0, reports.Count);
    }

    [Test]
    public async Task GetBuildsAsync_QueuedStateWithEventMetric()
    {
        // Set up test environment
        var env = new TestEnvironment();
        const string trainingScriptureRange = "GEN;EXO";
        const string translationScriptureRange = "LEV;NUM";
        DateTime requestedDateTime = DateTime.UtcNow;
        await env.QueueBuildAsync(Project01, dateTime: DateTime.UtcNow);
        env.TranslationEnginesClient.GetAllBuildsAsync(TranslationEngine01, CancellationToken.None)
            .Returns(Task.FromResult<IList<TranslationBuild>>([]));

        // Event metrics are returned newest first
        env.EventMetricService.GetEventMetricsAsync(Project01, Arg.Any<EventScope[]?>(), Arg.Any<string[]>())
            .Returns(
                Task.FromResult(
                    new QueryResults<EventMetric>
                    {
                        Results =
                        [
                            // A later request that was rejected because the build was already queued
                            StartBuildEvent(
                                User02,
                                requestedDateTime.AddMinutes(1),
                                "RUT",
                                "1SA",
                                exception: "BuildAlreadyRunningException"
                            ),
                            // The queued build
                            StartBuildEvent(
                                User01,
                                requestedDateTime,
                                trainingScriptureRange,
                                translationScriptureRange
                            ),
                            // An earlier build
                            StartBuildEvent(User02, requestedDateTime.AddDays(-1), "MAT", "MRK"),
                        ],
                        UnpagedCount = 3,
                    }
                )
            );

        // SUT
        IReadOnlyList<ServalBuildDto> builds = await env.Service.GetBuildsAsync(
            User02,
            Project01,
            isServalAdmin: true,
            CancellationToken.None
        );

        Assert.AreEqual(1, builds.Count);
        Assert.AreEqual(MachineApiService.BuildStateQueued, builds[0].State);
        Assert.AreEqual(Project01, builds[0].Id);
        Assert.AreEqual(new DateTimeOffset(requestedDateTime, TimeSpan.Zero), builds[0].AdditionalInfo?.DateRequested);
        Assert.AreEqual(User01, builds[0].AdditionalInfo?.RequestedByUserId);
        Assert.AreEqual(Project02, builds[0].AdditionalInfo?.TrainingScriptureRanges.First().ProjectId);
        Assert.AreEqual(
            trainingScriptureRange,
            builds[0].AdditionalInfo?.TrainingScriptureRanges.First().ScriptureRange
        );
        Assert.AreEqual(Project03, builds[0].AdditionalInfo?.TranslationScriptureRanges.First().ProjectId);
        Assert.AreEqual(
            translationScriptureRange,
            builds[0].AdditionalInfo?.TranslationScriptureRanges.First().ScriptureRange
        );

        static EventMetric StartBuildEvent(
            string userId,
            DateTime timeStamp,
            string trainingRange,
            string translationRange,
            string? exception = null
        ) =>
            new EventMetric
            {
                EventType = nameof(MachineApiService.StartPreTranslationBuildAsync),
                Exception = exception,
                Payload =
                {
                    {
                        "buildConfig",
                        BsonDocument.Parse(
                            JsonConvert.SerializeObject(
                                new BuildConfig
                                {
                                    TrainingScriptureRanges =
                                    [
                                        new ProjectScriptureRange
                                        {
                                            ProjectId = Project02,
                                            ScriptureRange = trainingRange,
                                        },
                                    ],
                                    TranslationScriptureRanges =
                                    [
                                        new ProjectScriptureRange
                                        {
                                            ProjectId = Project03,
                                            ScriptureRange = translationRange,
                                        },
                                    ],
                                    ProjectId = Project01,
                                }
                            )
                        )
                    },
                },
                ProjectId = Project01,
                Scope = EventScope.Drafting,
                TimeStamp = timeStamp,
                UserId = userId,
            };
    }

    [Test]
    public async Task GetBuildsAsync_ServalAdminDoesNotNeedPermission()
    {
        // Set up test environment
        var env = new TestEnvironment();
        env.ConfigureTranslationBuild();
        env.EventMetricService.GetEventMetricsAsync(Project01, Arg.Any<EventScope[]?>(), Arg.Any<string[]>())
            .Returns(Task.FromResult(QueryResults<EventMetric>.Empty));

        // SUT
        IReadOnlyList<ServalBuildDto> builds = await env.Service.GetBuildsAsync(
            User02,
            Project01,
            isServalAdmin: true,
            CancellationToken.None
        );

        Assert.AreEqual(1, builds.Count);
    }

    [Test]
    public async Task GetBuildsAsync_ServalApiException()
    {
        // Set up test environment
        var env = new TestEnvironment();
        env.TranslationEnginesClient.GetAllBuildsAsync(TranslationEngine01, CancellationToken.None)
            .Throws(ServalApiExceptions.NotFound);

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.GetBuildsAsync(User01, Project01, isServalAdmin: false, CancellationToken.None)
        );
    }

    [Test]
    public async Task GetBuildsAsync_Success()
    {
        // Set up test environment
        var env = new TestEnvironment();
        TranslationBuild translationBuild = env.ConfigureTranslationBuild();
        env.EventMetricService.GetEventMetricsAsync(Project01, Arg.Any<EventScope[]?>(), Arg.Any<string[]>())
            .Returns(Task.FromResult(QueryResults<EventMetric>.Empty));

        // SUT
        IReadOnlyList<ServalBuildDto> builds = await env.Service.GetBuildsAsync(
            User02,
            Project01,
            isServalAdmin: true,
            CancellationToken.None
        );

        Assert.AreEqual(1, builds.Count);
        TestEnvironment.AssertCoreBuildProperties(translationBuild, builds[0]);
        Assert.NotNull(builds[0].AdditionalInfo);
    }

    [Test]
    public async Task GetBuildsAsync_SuccessWithEventMetrics()
    {
        // Set up test environment
        var env = new TestEnvironment();
        TranslationBuild translationBuild = env.ConfigureTranslationBuild();
        translationBuild.TargetQuoteConvention = "standard_english";
        translationBuild.CanDenormalizeQuotes = true;
        translationBuild.Pretranslate =
        [
            new PretranslateCorpus { ParallelCorpus = new ResourceLink { Id = ParallelCorpusId01 } },
        ];
        const string trainingScriptureRange = "GEN;EXO";
        const string translationScriptureRange = "LEV;NUM";
        env.EventMetricService.GetEventMetricsAsync(Project01, Arg.Any<EventScope[]?>(), Arg.Any<string[]>())
            .Returns(
                Task.FromResult(
                    new QueryResults<EventMetric>
                    {
                        Results =
                        [
                            new EventMetric
                            {
                                EventType = nameof(MachineProjectService.BuildProjectAsync),
                                Payload =
                                {
                                    {
                                        "buildConfig",
                                        BsonDocument.Parse(
                                            JsonConvert.SerializeObject(
                                                new BuildConfig
                                                {
                                                    TrainingScriptureRanges =
                                                    [
                                                        new ProjectScriptureRange
                                                        {
                                                            ProjectId = Project02,
                                                            ScriptureRange = trainingScriptureRange,
                                                        },
                                                    ],
                                                    TranslationScriptureRanges =
                                                    [
                                                        new ProjectScriptureRange
                                                        {
                                                            ProjectId = Project02,
                                                            ScriptureRange = translationScriptureRange,
                                                        },
                                                    ],
                                                    TrainingDataFiles = [TrainingDataId01],
                                                }
                                            )
                                        )
                                    },
                                },
                                ProjectId = Project01,
                                Result = new BsonString(ServalBuildId01),
                                Scope = EventScope.Drafting,
                            },
                            new EventMetric
                            {
                                EventType = nameof(MachineApiService.RetrievePreTranslationStatusAsync),
                                Payload = { { "sfProjectId", Project01 } },
                                ProjectId = Project01,
                                Result = new BsonString(ServalBuildId01),
                                Scope = EventScope.Drafting,
                            },
                        ],
                        UnpagedCount = 1,
                    }
                )
            );

        // SUT
        IReadOnlyList<ServalBuildDto> builds = await env.Service.GetBuildsAsync(
            User02,
            Project01,
            isServalAdmin: true,
            CancellationToken.None
        );

        Assert.AreEqual(1, builds.Count);
        TestEnvironment.AssertCoreBuildProperties(translationBuild, builds[0]);
        Assert.NotNull(builds[0].AdditionalInfo);
        Assert.AreEqual(
            translationScriptureRange,
            builds[0].AdditionalInfo!.TranslationScriptureRanges.Single().ScriptureRange
        );
        Assert.AreEqual(
            trainingScriptureRange,
            builds[0].AdditionalInfo!.TrainingScriptureRanges.Single().ScriptureRange
        );
        Assert.AreEqual(TrainingDataId01, builds[0].AdditionalInfo!.TrainingDataFileIds.Single());
        Assert.That(builds[0].AdditionalInfo!.CanDenormalizeQuotes, Is.True);
    }

    [Test]
    public async Task GetBuildsAsync_SuccessWithFallbackToPreTranslateBuild()
    {
        // Set up test environment
        var env = new TestEnvironment();
        TranslationBuild translationBuild = env.ConfigureTranslationBuild();

        // Add additional build properties
        const string translationScriptureRange = "GEN;EXO";
        const string trainingScriptureRange = "LEV;NUM";
        translationBuild.Pretranslate =
        [
            new PretranslateCorpus
            {
                SourceFilters = [new ParallelCorpusFilter { ScriptureRange = translationScriptureRange }],
            },
        ];
        translationBuild.TrainOn =
        [
            new TrainingCorpus
            {
                SourceFilters = [new ParallelCorpusFilter { ScriptureRange = trainingScriptureRange }],
            },
        ];

        env.EventMetricService.GetEventMetricsAsync(Project01, Arg.Any<EventScope[]?>(), Arg.Any<string[]>())
            .Returns(Task.FromResult(QueryResults<EventMetric>.Empty));

        // SUT
        IReadOnlyList<ServalBuildDto> builds = await env.Service.GetBuildsAsync(
            User02,
            Project01,
            isServalAdmin: true,
            CancellationToken.None
        );

        Assert.AreEqual(1, builds.Count);
        TestEnvironment.AssertCoreBuildProperties(translationBuild, builds[0]);
        Assert.NotNull(builds[0].AdditionalInfo);
        Assert.AreEqual(Project01, builds[0].AdditionalInfo?.TranslationScriptureRanges.Single().ProjectId);
        Assert.AreEqual(
            translationScriptureRange,
            builds[0].AdditionalInfo?.TranslationScriptureRanges.Single().ScriptureRange
        );
        Assert.AreEqual(
            trainingScriptureRange,
            builds[0].AdditionalInfo?.TrainingScriptureRanges.Single().ScriptureRange
        );
        Assert.That(builds[0].AdditionalInfo!.CanDenormalizeQuotes, Is.False);
    }

    [Test]
    public async Task GetCurrentBuildAsync_BuildEnded()
    {
        // Set up test environment
        var env = new TestEnvironment();
        const int minRevision = 0;
        env.TranslationEnginesClient.GetCurrentBuildAsync(TranslationEngine01, minRevision, CancellationToken.None)
            .Throws(ServalApiExceptions.NoContent);

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.GetCurrentBuildAsync(
                User01,
                Project01,
                minRevision,
                isServalAdmin: false,
                CancellationToken.None
            )
        );
    }

    [Test]
    public async Task GetCurrentBuildAsync_NoBuildRunning()
    {
        // Set up test environment
        var env = new TestEnvironment();
        env.TranslationEnginesClient.GetCurrentBuildAsync(TranslationEngine01, null, CancellationToken.None)
            .Throws(ServalApiExceptions.TimeOut);

        // SUT
        ServalBuildDto? actual = await env.Service.GetCurrentBuildAsync(
            User01,
            Project01,
            minRevision: null,
            isServalAdmin: false,
            CancellationToken.None
        );

        Assert.IsNull(actual);
    }

    [Test]
    public async Task GetCurrentBuildAsync_NoPermission()
    {
        // Set up test environment
        var env = new TestEnvironment();

        // SUT
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            env.Service.GetCurrentBuildAsync(
                User02,
                Project01,
                minRevision: null,
                isServalAdmin: false,
                CancellationToken.None
            )
        );
    }

    [Test]
    public async Task GetCurrentBuildAsync_NoProject()
    {
        // Set up test environment
        var env = new TestEnvironment();

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.GetCurrentBuildAsync(
                User01,
                "invalid_project_id",
                minRevision: null,
                isServalAdmin: false,
                CancellationToken.None
            )
        );
    }

    [Test]
    public async Task GetCurrentBuildAsync_ServalAdminDoesNotNeedPermission()
    {
        // Set up test environment
        var env = new TestEnvironment();
        env.ConfigureTranslationBuild();

        // SUT
        ServalBuildDto? actual = await env.Service.GetCurrentBuildAsync(
            User02,
            Project01,
            minRevision: null,
            isServalAdmin: true,
            CancellationToken.None
        );

        Assert.IsNotNull(actual);
    }

    [Test]
    public async Task GetCurrentBuildAsync_Success()
    {
        // Set up test environment
        var env = new TestEnvironment();
        TranslationBuild translationBuild = env.ConfigureTranslationBuild();

        // SUT
        ServalBuildDto? actual = await env.Service.GetCurrentBuildAsync(
            User01,
            Project01,
            minRevision: null,
            isServalAdmin: false,
            CancellationToken.None
        );

        TestEnvironment.AssertCoreBuildProperties(translationBuild, actual);
        Assert.NotNull(actual?.AdditionalInfo);
        Assert.AreEqual(
            new ProjectScriptureRange { ScriptureRange = "GEN" },
            actual!.AdditionalInfo!.TranslationScriptureRanges.Single()
        );
        Assert.AreEqual(
            new ProjectScriptureRange { ScriptureRange = "EXO" },
            actual.AdditionalInfo.TrainingScriptureRanges.Single()
        );
    }

    [Test]
    public async Task GetCurrentBuildAsync_TaskCanceled()
    {
        // Set up test environment
        var env = new TestEnvironment();
        env.TranslationEnginesClient.GetCurrentBuildAsync(TranslationEngine01, null, CancellationToken.None)
            .Throws(new TaskCanceledException());

        // SUT
        ServalBuildDto? actual = await env.Service.GetCurrentBuildAsync(
            User01,
            Project01,
            minRevision: null,
            isServalAdmin: false,
            CancellationToken.None
        );

        Assert.IsNull(actual);
    }

    [Test]
    public async Task GetCurrentBuildAsync_PreTranslationCompleted()
    {
        // Set up test environment
        var env = new TestEnvironment();
        TranslationBuild translationBuild = env.ConfigureTranslationBuild();
        env.TranslationEnginesClient.GetCurrentBuildAsync(
                TranslationEngine01,
                minRevision: null,
                CancellationToken.None
            )
            .Throws(ServalApiExceptions.NoContent);

        // SUT
        ServalBuildDto? actual = await env.Service.GetCurrentBuildAsync(
            User01,
            Project01,
            minRevision: null,
            isServalAdmin: false,
            CancellationToken.None
        );

        TestEnvironment.AssertCoreBuildProperties(translationBuild, actual);
    }

    [Test]
    public async Task GetCurrentBuildAsync_PreTranslationNoBuilds()
    {
        // Set up test environment
        var env = new TestEnvironment();
        env.TranslationEnginesClient.GetCurrentBuildAsync(
                TranslationEngine01,
                minRevision: null,
                CancellationToken.None
            )
            .Throws(ServalApiExceptions.NoContent);
        env.TranslationEnginesClient.GetAllBuildsAsync(TranslationEngine01, CancellationToken.None)
            .Returns(Task.FromResult<IList<TranslationBuild>>([]));

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.GetCurrentBuildAsync(
                User01,
                Project01,
                minRevision: null,
                isServalAdmin: false,
                CancellationToken.None
            )
        );
    }

    [Test]
    public async Task GetBuildConfidencesAsync_NoPermission()
    {
        // Set up test environment
        var env = new TestEnvironment();

        // SUT
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            env.Service.GetBuildConfidencesAsync(
                User02,
                Project01,
                ServalBuildId01,
                isServalAdmin: false,
                CancellationToken.None
            )
        );
    }

    [Test]
    public async Task GetBuildConfidencesAsync_NoProject()
    {
        // Set up test environment
        var env = new TestEnvironment();

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.GetBuildConfidencesAsync(
                User01,
                "invalid_project_id",
                ServalBuildId01,
                isServalAdmin: false,
                CancellationToken.None
            )
        );
    }

    [Test]
    public async Task GetBuildConfidencesAsync_NoContent()
    {
        // Set up test environment
        var env = new TestEnvironment();

        // SUT
        BuildConfidences? actual = await env.Service.GetBuildConfidencesAsync(
            User01,
            Project01,
            ServalBuildId01,
            isServalAdmin: false,
            CancellationToken.None
        );

        Assert.That(actual, Is.Null);
    }

    [Test]
    public async Task GetBuildConfidencesAsync_ServalAdminDoesNotNeedPermission()
    {
        // Set up test environment
        var env = new TestEnvironment();
        await env.SetupDraftMetricsAsync(Project01, ServalBuildId01);

        // SUT
        BuildConfidences? actual = await env.Service.GetBuildConfidencesAsync(
            User02,
            Project01,
            ServalBuildId01,
            isServalAdmin: true,
            CancellationToken.None
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(actual?.ProjectId, Is.EqualTo(Project01));
            Assert.That(actual?.BuildId, Is.EqualTo(ServalBuildId01));
            Assert.That(actual?.BookConfidences, Is.Not.Empty);
            Assert.That(actual?.ChapterConfidences, Is.Not.Empty);
            Assert.That(actual?.VerseConfidences, Is.Not.Empty);
            Assert.That(actual?.LowestConfidence, Is.Not.Null);
        }
    }

    [Test]
    public async Task GetBuildConfidencesAsync_Success()
    {
        // Set up test environment
        var env = new TestEnvironment();
        await env.SetupDraftMetricsAsync(Project01, ServalBuildId01);

        // SUT
        BuildConfidences? actual = await env.Service.GetBuildConfidencesAsync(
            User01,
            Project01,
            ServalBuildId01,
            isServalAdmin: false,
            CancellationToken.None
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(actual?.ProjectId, Is.EqualTo(Project01));
            Assert.That(actual?.BuildId, Is.EqualTo(ServalBuildId01));
            Assert.That(actual?.BookConfidences, Is.Not.Empty);
            Assert.That(actual?.ChapterConfidences, Is.Not.Empty);
            Assert.That(actual?.VerseConfidences, Is.Not.Empty);
            Assert.That(actual?.LowestConfidence, Is.Not.Null);
        }
    }

    [TestCase(MachineProjectService.Echo, DraftingEngine.Echo)]
    [TestCase("Echo", DraftingEngine.Echo)]
    [TestCase(MachineProjectService.Nmt, DraftingEngine.Nmt)]
    [TestCase("Nmt", DraftingEngine.Nmt)]
    [TestCase(MachineProjectService.Llm, DraftingEngine.Llm)]
    [TestCase("LlmRemote", DraftingEngine.Llm)]
    [TestCase("smt-transfer", null)]
    [TestCase(null, null)]
    public void GetDraftingEngine_Success(string? engineType, DraftingEngine? expected)
    {
        var translationBuild = new TranslationBuild { EngineType = engineType };
        DraftingEngine? actual = MachineApiService.GetDraftingEngine(translationBuild);
        Assert.That(actual, Is.EqualTo(expected));
    }

    [Test]
    public void GetDraftingEngine_NmtWithFastTraining()
    {
        var translationBuild = new TranslationBuild
        {
            EngineType = MachineProjectService.Nmt,
            Phases =
            [
                new Phase
                {
                    Stage = PhaseStage.Train,
                    Step = 20,
                    StepCount = 20,
                },
            ],
        };
        using (Assert.EnterMultipleScope())
        {
            Assert.That(MachineApiService.GetDraftingEngine(translationBuild), Is.EqualTo(DraftingEngine.Nmt));
            Assert.That(MachineApiService.IsFastTraining(translationBuild), Is.True);
            Assert.That(MachineApiService.IsCheaperLlm(translationBuild), Is.False);
        }
    }

    [Test]
    public void GetDraftingEngine_NmtWithFastTrainingAndNoBooksSelected()
    {
        var translationBuild = new TranslationBuild
        {
            EngineType = MachineProjectService.Nmt,
            Phases = [new Phase { Stage = PhaseStage.Train }],
            Options = new JObject { ["max_steps"] = 20 },
        };
        using (Assert.EnterMultipleScope())
        {
            Assert.That(MachineApiService.GetDraftingEngine(translationBuild), Is.EqualTo(DraftingEngine.Nmt));
            Assert.That(MachineApiService.IsFastTraining(translationBuild), Is.True);
        }
    }

    [Test]
    public void GetDraftingEngine_NmtWithLlmPostProcessingAndDeveloperOptions()
    {
        var translationBuild = new TranslationBuild
        {
            EngineType = MachineProjectService.Nmt,
            Phases = [new Phase { Stage = PhaseStage.Train, StepCount = MachineProjectService.FastTrainingSteps }],
            Options = new JObject { ["post_edit_model"] = MachineProjectService.CheaperLlmModel },
            PostEditingOptions = [new PostEditingOption { Model = "openai/gpt-example", Type = "general-review" }],
        };
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                MachineApiService.GetDraftingEngine(translationBuild),
                Is.EqualTo(DraftingEngine.NmtWithLlmPostProcessing)
            );
            Assert.That(MachineApiService.IsFastTraining(translationBuild), Is.True);
            Assert.That(MachineApiService.IsCheaperLlm(translationBuild), Is.True);
        }
    }

    [Test]
    public void GetDraftingEngine_LlmWithCheaperLlm()
    {
        var translationBuild = new TranslationBuild
        {
            EngineType = MachineProjectService.Llm,
            Options = new JObject { ["model"] = MachineProjectService.CheaperLlmModel, ["max_steps"] = 20 },
        };
        using (Assert.EnterMultipleScope())
        {
            Assert.That(MachineApiService.GetDraftingEngine(translationBuild), Is.EqualTo(DraftingEngine.Llm));
            Assert.That(MachineApiService.IsCheaperLlm(translationBuild), Is.True);
            Assert.That(MachineApiService.IsFastTraining(translationBuild), Is.False);
        }
    }

    [Test]
    public void GetDraftingEngine_NmtWithoutDeveloperOptions()
    {
        var translationBuild = new TranslationBuild
        {
            EngineType = MachineProjectService.Nmt,
            Phases = [new Phase { Stage = PhaseStage.Train, StepCount = 5000 }],
            Options = new JObject { ["model"] = MachineProjectService.CheaperLlmModel },
        };
        using (Assert.EnterMultipleScope())
        {
            Assert.That(MachineApiService.IsFastTraining(translationBuild), Is.False);
            Assert.That(MachineApiService.IsCheaperLlm(translationBuild), Is.False);
        }
    }

    [Test]
    public void GetDraftingEngine_NmtWithLlmPostProcessing()
    {
        var translationBuild = new TranslationBuild
        {
            EngineType = MachineProjectService.Nmt,
            PostEditingOptions = [new PostEditingOption { Model = "openai/gpt-example", Type = "polish" }],
        };
        DraftingEngine? actual = MachineApiService.GetDraftingEngine(translationBuild);
        Assert.That(actual, Is.EqualTo(DraftingEngine.NmtWithLlmPostProcessing));
    }

    [Test]
    public async Task GetLastCompletedPreTranslationBuildAsync_NoCompletedBuild()
    {
        // Set up test environment
        var env = new TestEnvironment();

        // Create a failed translation build
        TranslationBuild translationBuild = new TranslationBuild
        {
            Url = "https://example.com",
            Id = ServalBuildId01,
            Engine = { Id = "engineId", Url = "https://example.com" },
            Message = string.Empty,
            Progress = 0,
            Revision = 0,
            State = JobState.Faulted,
        };
        env.ConfigureTranslationBuild(translationBuild);

        // SUT
        ServalBuildDto? actual = await env.Service.GetLastCompletedPreTranslationBuildAsync(
            User01,
            Project01,
            false,
            CancellationToken.None
        );

        Assert.IsNull(actual);
    }

    [Test]
    public async Task GetLastCompletedPreTranslationBuildAsync_NoPermission()
    {
        // Set up test environment
        var env = new TestEnvironment();

        // SUT
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            env.Service.GetLastCompletedPreTranslationBuildAsync(User02, Project01, false, CancellationToken.None)
        );
    }

    [Test]
    public async Task GetLastCompletedPreTranslationBuildAsync_NoProject()
    {
        // Set up test environment
        var env = new TestEnvironment();

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.GetLastCompletedPreTranslationBuildAsync(
                User01,
                "invalid_project_id",
                false,
                CancellationToken.None
            )
        );
    }

    [Test]
    public async Task GetLastCompletedPreTranslationBuildAsync_NoTranslationEngine()
    {
        // Set up test environment
        var env = new TestEnvironment();

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.GetLastCompletedPreTranslationBuildAsync(User01, Project03, false, CancellationToken.None)
        );
    }

    [Test]
    public async Task GetLastCompletedPreTranslationBuildAsync_ServalOutage()
    {
        // Set up test environment
        var env = new TestEnvironment();
        env.TranslationEnginesClient.GetAllBuildsAsync(TranslationEngine01).Throws(new BrokenCircuitException());

        // SUT
        await Assert.ThrowsAsync<BrokenCircuitException>(() =>
            env.Service.GetLastCompletedPreTranslationBuildAsync(User01, Project01, false, CancellationToken.None)
        );
    }

    [Test]
    public async Task GetLastCompletedPreTranslationBuildAsync_ServalAdminDoesNotNeedPermission()
    {
        // Set up test environment
        var env = new TestEnvironment();
        env.TranslationEnginesClient.GetAllBuildsAsync(TranslationEngine01, CancellationToken.None)
            .Returns(Task.FromResult<IList<TranslationBuild>>([]));

        // SUT
        ServalBuildDto? actual = await env.Service.GetLastCompletedPreTranslationBuildAsync(
            User02,
            Project01,
            true,
            CancellationToken.None
        );

        Assert.IsNull(actual);
    }

    [Test]
    public async Task GetLastCompletedPreTranslationBuildAsync_Success()
    {
        // Set up test environment
        var env = new TestEnvironment();
        const double percentCompleted = 0;
        const int revision = 43;
        const JobState state = JobState.Completed;
        env.SetEmptyDraftGenerationMetricAssociations();
        env.TranslationEnginesClient.GetAllBuildsAsync(TranslationEngine01, CancellationToken.None)
            .Returns(
                Task.FromResult<IList<TranslationBuild>>([
                    new TranslationBuild
                    {
                        Url = "https://example.com",
                        Id = ServalBuildId01,
                        Engine = new ResourceLink { Id = "engineId", Url = "https://example.com" },
                        Message = MachineApiService.BuildStateCompleted,
                        Progress = percentCompleted,
                        Revision = revision,
                        State = state,
                        DateFinished = DateTimeOffset.UtcNow,
                        Pretranslate =
                        [
                            new PretranslateCorpus
                            {
                                SourceFilters =
                                [
                                    new ParallelCorpusFilter
                                    {
                                        Corpus = new ResourceLink { Id = "corpusId", Url = "https://example.com" },
                                        ScriptureRange = "GEN",
                                    },
                                ],
                            },
                        ],
                    },
                    new TranslationBuild
                    {
                        Url = "https://example.com",
                        Id = ServalBuildId02,
                        Engine = new ResourceLink { Id = "engineId", Url = "https://example.com" },
                        State = JobState.Active,
                    },
                ])
            );

        // SUT
        ServalBuildDto? actual = await env.Service.GetLastCompletedPreTranslationBuildAsync(
            User01,
            Project01,
            false,
            CancellationToken.None
        );

        TestEnvironment.AssertCoreBuildProperties(CompletedTranslationBuild, actual);
    }

    [Test]
    public async Task GetLastCompletedPreTranslationBuildAsync_NoRetrievePreTranslationStatusAsyncCallWhenAlreadyRun_Success()
    {
        // Set up test environment
        var env = new TestEnvironment();
        env.SetupEventMetrics("GEN", "EXO", DateTime.UtcNow);
        const string scriptureRange = "GEN";
        await env.Projects.UpdateAsync(
            Project01,
            u => u.Set(p => p.TranslateConfig.DraftConfig.CurrentScriptureRange, scriptureRange)
        );
        const double percentCompleted = 0;
        const int revision = 43;
        const JobState state = JobState.Completed;
        env.TranslationEnginesClient.GetAllBuildsAsync(TranslationEngine01, CancellationToken.None)
            .Returns(
                Task.FromResult<IList<TranslationBuild>>([
                    new TranslationBuild
                    {
                        Url = "https://example.com",
                        Id = ServalBuildId01,
                        Engine = new ResourceLink { Id = "engineId", Url = "https://example.com" },
                        Message = MachineApiService.BuildStateCompleted,
                        Progress = percentCompleted,
                        Revision = revision,
                        State = state,
                        DateFinished = DateTimeOffset.UtcNow,
                        Pretranslate =
                        [
                            new PretranslateCorpus
                            {
                                SourceFilters =
                                [
                                    new ParallelCorpusFilter
                                    {
                                        Corpus = new ResourceLink { Id = "corpusId", Url = "https://example.com" },
                                        ScriptureRange = scriptureRange,
                                    },
                                ],
                            },
                        ],
                    },
                ])
            );

        // SUT
        ServalBuildDto? actual = await env.Service.GetLastCompletedPreTranslationBuildAsync(
            User01,
            Project01,
            false,
            CancellationToken.None
        );

        // RetrievePreTranslationStatusAsync is run via a background job, so we verify that no new job was scheduled
        env.BackgroundJobClient.DidNotReceive().Create(Arg.Any<Job>(), Arg.Any<IState>());

        TestEnvironment.AssertCoreBuildProperties(CompletedTranslationBuild, actual);
    }

    [Test]
    public async Task GetLastCompletedPreTranslationBuildAsync_NullScriptureRange_Success()
    {
        // Set up test environment
        var env = new TestEnvironment();
        const double percentCompleted = 0;
        const int revision = 43;
        const JobState state = JobState.Completed;
        env.SetEmptyDraftGenerationMetricAssociations();
        env.TranslationEnginesClient.GetAllBuildsAsync(TranslationEngine01, CancellationToken.None)
            .Returns(
                Task.FromResult<IList<TranslationBuild>>([
                    new TranslationBuild
                    {
                        Url = "https://example.com",
                        Id = ServalBuildId01,
                        Engine = new ResourceLink { Id = "engineId", Url = "https://example.com" },
                        Message = MachineApiService.BuildStateCompleted,
                        Progress = percentCompleted,
                        Revision = revision,
                        State = state,
                        DateFinished = DateTimeOffset.UtcNow,
                        Pretranslate =
                        [
                            new PretranslateCorpus
                            {
                                SourceFilters =
                                [
                                    new ParallelCorpusFilter
                                    {
                                        Corpus = new ResourceLink { Id = "corpusId", Url = "https://example.com" },
                                        ScriptureRange = null,
                                    },
                                ],
                            },
                        ],
                    },
                ])
            );

        // SUT
        ServalBuildDto? actual = await env.Service.GetLastCompletedPreTranslationBuildAsync(
            User01,
            Project01,
            false,
            CancellationToken.None
        );

        // RetrievePreTranslationStatusAsync is run via a background job, so we verify that no new job was scheduled
        env.BackgroundJobClient.DidNotReceive().Create(Arg.Any<Job>(), Arg.Any<IState>());

        TestEnvironment.AssertCoreBuildProperties(CompletedTranslationBuild, actual);
    }

    [Test]
    public async Task GetLastPreTranslationBuildAsync_NoBuilds()
    {
        var env = new TestEnvironment();
        env.TranslationEnginesClient.GetAllBuildsAsync(TranslationEngine01, CancellationToken.None)
            .Returns(Task.FromResult<IList<TranslationBuild>>([]));

        ServalBuildDto? actual = await env.Service.GetLastPreTranslationBuildAsync(
            User01,
            Project01,
            false,
            CancellationToken.None
        );

        Assert.IsNull(actual);
    }

    [Test]
    public async Task GetLastPreTranslationBuildAsync_LatestByDateFinished_Success()
    {
        var env = new TestEnvironment();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        env.SetupEventMetrics("GEN", "EXO", now.DateTime);
        TranslationBuild completedEarlier = new TranslationBuild
        {
            Url = "https://example.com",
            Id = ServalBuildId01,
            Engine = new ResourceLink { Id = "engineId", Url = "https://example.com" },
            Message = MachineApiService.BuildStateCompleted,
            Progress = 100,
            Revision = 10,
            State = JobState.Completed,
            DateFinished = now.AddMinutes(-10),
        };
        TranslationBuild completedLater = new TranslationBuild
        {
            Url = "https://example.com",
            Id = ServalBuildId02,
            Engine = new ResourceLink { Id = "engineId", Url = "https://example.com" },
            Message = MachineApiService.BuildStateCompleted,
            Progress = 100,
            Revision = 11,
            State = JobState.Canceled,
            DateFinished = now.AddMinutes(-5),
        };
        env.TranslationEnginesClient.GetAllBuildsAsync(TranslationEngine01, CancellationToken.None)
            .Returns(Task.FromResult<IList<TranslationBuild>>([completedEarlier, completedLater]));

        ServalBuildDto? actual = await env.Service.GetLastPreTranslationBuildAsync(
            User01,
            Project01,
            false,
            CancellationToken.None
        );

        Assert.IsNotNull(actual);
        Assert.AreEqual(MachineApi.GetBuildHref(Project01, ServalBuildId02), actual!.Href);
        Assert.AreEqual(ServalBuildId02, actual.Id.Split('.')[1]);
    }

    [Test]
    public async Task GetPreTranslationDeltaAsync_CorpusDoesNotSupportUsfm()
    {
        // Set up test environment
        var env = new TestEnvironment();
        env.PreTranslationService.GetPreTranslationUsfmAsync(
                Project01,
                40,
                1,
                Arg.Any<DraftUsfmConfig>(),
                CancellationToken.None
            )
            .Throws(ServalApiExceptions.InvalidCorpus);

        // SUT
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            env.Service.GetPreTranslationDeltaAsync(
                User01,
                Project01,
                40,
                1,
                false,
                DateTime.UtcNow,
                null,
                CancellationToken.None
            )
        );
    }

    [Test]
    public async Task GetPreTranslationDeltaAsync_ServalAdminDoesNotNeedPermission()
    {
        // Set up test environment
        var env = new TestEnvironment();
        JToken token = JToken.Parse("{\"insert\": { \"chapter\": { \"number\": \"1\", \"style\": \"c\" } } }");
        Delta expected = new Delta([token]);
        env.DeltaUsxMapper.ToChapterDeltas(Arg.Any<XDocument>()).Returns([new ChapterDelta(1, 1, true, expected)]);

        // SUT
        Dictionary<string, Snapshot<TextData>> actual = await env.Service.GetPreTranslationDeltaAsync(
            User02,
            Project01,
            40,
            1,
            true,
            DateTime.UtcNow,
            null,
            CancellationToken.None
        );
        Assert.AreEqual(expected.Ops[0], actual["1"].Data?.Ops[0]);
        Assert.AreEqual(TextData.GetTextDocId(Project01, "MAT", 1), actual["1"].Id);
    }

    [Test]
    public async Task GetPreTranslationDeltaAsync_Success()
    {
        // Set up test environment
        var env = new TestEnvironment();
        JToken token = JToken.Parse("{\"insert\": { \"chapter\": { \"number\": \"1\", \"style\": \"c\" } } }");
        Delta expected = new Delta([token]);
        env.DeltaUsxMapper.ToChapterDeltas(Arg.Any<XDocument>()).Returns([new ChapterDelta(1, 1, true, expected)]);

        // SUT
        Dictionary<string, Snapshot<TextData>> actual = await env.Service.GetPreTranslationDeltaAsync(
            User01,
            Project01,
            40,
            1,
            false,
            DateTime.UtcNow,
            null,
            CancellationToken.None
        );
        Assert.AreEqual(expected.Ops[0], actual["1"].Data?.Ops[0]);
        Assert.AreEqual(TextData.GetTextDocId(Project01, "MAT", 1), actual["1"].Id);
    }

    [Test]
    public async Task GetPreTranslationDeltaAsync_SuccessSpecificConfig()
    {
        // Set up test environment
        var env = new TestEnvironment();
        JToken token = JToken.Parse("{\"insert\": { \"chapter\": { \"number\": \"1\", \"style\": \"c\" } } }");
        Delta expected = new Delta([token]);
        env.DeltaUsxMapper.ToChapterDeltas(Arg.Any<XDocument>()).Returns([new ChapterDelta(1, 1, true, expected)]);
        DraftUsfmConfig config = new DraftUsfmConfig { ParagraphFormat = ParagraphBreakFormatOptions.Remove };

        // SUT
        Dictionary<string, Snapshot<TextData>> actual = await env.Service.GetPreTranslationDeltaAsync(
            User01,
            Project01,
            40,
            1,
            false,
            DateTime.UtcNow,
            config,
            CancellationToken.None
        );
        Assert.AreEqual(expected.Ops[0], actual["1"].Data?.Ops[0]);
        Assert.AreEqual(TextData.GetTextDocId(Project01, "MAT", 1), actual["1"].Id);
        Attempt<TextDocument?> attempt = await env
            .RealtimeService.GetRepository<TextDocument>()
            .TryGetAsync(actual["1"].Id);
        Assert.False(attempt.Success);
        await env
            .PreTranslationService.Received(1)
            .GetPreTranslationUsfmAsync(
                Project01,
                40,
                1,
                Arg.Is<DraftUsfmConfig>(d => d.ParagraphFormat == config.ParagraphFormat),
                CancellationToken.None
            );
    }

    [Test]
    public async Task GetPreTranslationDeltaAsync_CancelEnumeration()
    {
        // Set up test environment
        var env = new TestEnvironment();
        JToken token = JToken.Parse("{\"insert\": { \"chapter\": { \"number\": \"1\", \"style\": \"c\" } } }");
        Delta expected = new Delta([token]);
        env.DeltaUsxMapper.ToChapterDeltas(Arg.Any<XDocument>()).Returns([new ChapterDelta(1, 1, true, expected)]);
        DraftUsfmConfig config = new DraftUsfmConfig { ParagraphFormat = ParagraphBreakFormatOptions.Remove };

        // SUT
        Dictionary<string, Snapshot<TextData>> actual = await env.Service.GetPreTranslationDeltaAsync(
            User01,
            Project01,
            40,
            1,
            false,
            DateTime.UtcNow,
            config,
            CancellationToken.None
        );
        Assert.AreEqual(expected.Ops[0], actual["1"].Data?.Ops[0]);
        Assert.AreEqual(TextData.GetTextDocId(Project01, "MAT", 1), actual["1"].Id);
        Attempt<TextDocument?> attempt = await env
            .RealtimeService.GetRepository<TextDocument>()
            .TryGetAsync(actual["1"].Id);
        Assert.False(attempt.Success);
        await env
            .PreTranslationService.Received(1)
            .GetPreTranslationUsfmAsync(
                Project01,
                40,
                1,
                Arg.Is<DraftUsfmConfig>(d => d.ParagraphFormat == config.ParagraphFormat),
                CancellationToken.None
            );
    }

    [Test]
    public async Task GetPreTranslationRevisionsAsync_NoOps()
    {
        // Set up test environment
        var env = new TestEnvironment();
        DateTime dateFinished = DateTime.UtcNow;
        env.SetupEventMetrics("EXO", "GEN", dateFinished);
        env.TranslationEnginesClient.GetAllBuildsAsync(TranslationEngine01, CancellationToken.None)
            .Returns(
                Task.FromResult<IList<TranslationBuild>>([
                    new TranslationBuild
                    {
                        Url = "https://example.com",
                        Id = ServalBuildId01,
                        Engine = new ResourceLink { Id = "engineId", Url = "https://example.com" },
                        Message = MachineApiService.BuildStateCompleted,
                        Progress = 0,
                        Revision = 43,
                        State = JobState.Completed,
                        DateFinished = dateFinished,
                        Pretranslate =
                        [
                            new PretranslateCorpus
                            {
                                SourceFilters =
                                [
                                    new ParallelCorpusFilter
                                    {
                                        Corpus = new ResourceLink { Id = "corpusId", Url = "https://example.com" },
                                        ScriptureRange = "GEN",
                                    },
                                ],
                            },
                        ],
                    },
                ])
            );

        // SUT
        IReadOnlyList<DocumentRevision> revisions = await env.Service.GetPreTranslationRevisionsAsync(
            User01,
            Project01,
            2,
            1,
            isServalAdmin: false,
            CancellationToken.None
        );

        Assert.AreEqual(1, revisions.Count);
        Assert.AreEqual(revisions[0].Source, OpSource.Draft);
        Assert.AreEqual(revisions[0].Timestamp, dateFinished);
        Assert.IsNull(revisions[0].UserId);
    }

    [Test]
    public async Task GetPreTranslationRevisionsAsync_NoOpsOrBuildOnServal()
    {
        // Set up test environment
        var env = new TestEnvironment();

        // SUT
        IReadOnlyList<DocumentRevision> revisions = await env.Service.GetPreTranslationRevisionsAsync(
            User01,
            Project01,
            40,
            1,
            isServalAdmin: false,
            CancellationToken.None
        );

        Assert.IsEmpty(revisions);
    }

    [Test]
    public async Task GetPreTranslationRevisionsAsync_ServalAdminDoesNotNeedPermission()
    {
        // Set up test environment
        var env = new TestEnvironment();
        env.SetupEventMetrics("EXO", "GEN", DateTime.UtcNow.AddMinutes(-30));
        string[] buildIds = [ServalBuildId01, ServalBuildId02];
        env.TranslationEnginesClient.GetAllBuildsAsync(Arg.Any<string>(), CancellationToken.None)
            .Returns(
                Task.FromResult<IList<TranslationBuild>>([
                    .. buildIds.Select(buildId => new TranslationBuild
                    {
                        Url = "https://example.com",
                        Id = buildId,
                        Engine = new ResourceLink { Id = "engineId", Url = "https://example.com" },
                        Message = MachineApiService.BuildStateCompleted,
                        Progress = 0,
                        Revision = 43,
                        State = JobState.Completed,
                        DateFinished = DateTime.UtcNow.AddMinutes(-20),
                        Pretranslate =
                        [
                            new PretranslateCorpus
                            {
                                SourceFilters =
                                [
                                    new ParallelCorpusFilter
                                    {
                                        Corpus = new ResourceLink { Id = "corpusId", Url = "https://example.com" },
                                        ScriptureRange = "GEN",
                                    },
                                ],
                            },
                        ],
                    }),
                ])
            );

        // SUT
        IReadOnlyList<DocumentRevision> revisions = await env.Service.GetPreTranslationRevisionsAsync(
            User01,
            Project01,
            2,
            1,
            isServalAdmin: false,
            CancellationToken.None
        );

        Assert.AreEqual(2, revisions.Count);
    }

    [Test]
    public async Task GetPreTranslationRevisionsAsync_Success()
    {
        // Set up test environment
        var env = new TestEnvironment();
        env.SetupEventMetrics("EXO", "GEN", DateTime.UtcNow.AddMinutes(-30));
        string[] buildIds = [ServalBuildId01, ServalBuildId02];
        env.TranslationEnginesClient.GetAllBuildsAsync(Arg.Any<string>(), CancellationToken.None)
            .Returns(
                Task.FromResult<IList<TranslationBuild>>([
                    .. buildIds.Select(buildId => new TranslationBuild
                    {
                        Url = "https://example.com",
                        Id = buildId,
                        Engine = new ResourceLink { Id = "engineId", Url = "https://example.com" },
                        Message = MachineApiService.BuildStateCompleted,
                        Progress = 0,
                        Revision = 43,
                        State = JobState.Completed,
                        DateFinished = DateTime.UtcNow.AddMinutes(-20),
                        Pretranslate =
                        [
                            new PretranslateCorpus
                            {
                                SourceFilters =
                                [
                                    new ParallelCorpusFilter
                                    {
                                        Corpus = new ResourceLink { Id = "corpusId", Url = "https://example.com" },
                                        ScriptureRange = "GEN",
                                    },
                                ],
                            },
                        ],
                    }),
                ])
            );

        // SUT
        IReadOnlyList<DocumentRevision> revisions = await env.Service.GetPreTranslationRevisionsAsync(
            User01,
            Project01,
            2,
            1,
            isServalAdmin: false,
            CancellationToken.None
        );

        Assert.AreEqual(2, revisions.Count);
    }

    [Test]
    public async Task GetPreTranslationUsfmAsync_CorpusDoesNotSupportUsfm()
    {
        // Set up test environment
        var env = new TestEnvironment();
        env.PreTranslationService.GetPreTranslationUsfmAsync(
                Project01,
                40,
                1,
                Arg.Any<DraftUsfmConfig>(),
                CancellationToken.None
            )
            .Throws(ServalApiExceptions.InvalidCorpus);

        // SUT
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            env.Service.GetPreTranslationUsfmAsync(
                User01,
                Project01,
                40,
                1,
                false,
                DateTime.UtcNow,
                null,
                CancellationToken.None
            )
        );
    }

    [Test]
    public async Task GetPreTranslationUsfmAsync_MissingUserSecret()
    {
        // Set up test environment
        var env = new TestEnvironment();
        await env.UserSecrets.DeleteAllAsync(_ => true);

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.GetPreTranslationUsfmAsync(
                User01,
                Project01,
                40,
                1,
                false,
                DateTime.UtcNow,
                null,
                CancellationToken.None
            )
        );
    }

    [Test]
    public async Task GetPreTranslationUsfmAsync_ServalAdminDoesNotNeedPermission()
    {
        // Set up test environment
        var env = new TestEnvironment();
        const string expected = "\\c 1 \\v1 Verse 1";
        env.ParatextService.ConvertUsxToUsfm(Arg.Any<UserSecret>(), Arg.Any<string>(), 40, Arg.Any<XDocument>())
            .Returns(expected);

        // SUT
        string usfm = await env.Service.GetPreTranslationUsfmAsync(
            User02,
            Project01,
            40,
            1,
            true,
            DateTime.UtcNow,
            null,
            CancellationToken.None
        );
        Assert.AreEqual(expected, usfm);
    }

    [Test]
    public async Task GetPreTranslationUsfmAsync_Success()
    {
        // Set up test environment
        var env = new TestEnvironment();
        const string expected = "\\c 1 \\v1 Verse 1";
        env.ParatextService.ConvertUsxToUsfm(Arg.Any<UserSecret>(), Arg.Any<string>(), 40, Arg.Any<XDocument>())
            .Returns(expected);

        // SUT
        string usfm = await env.Service.GetPreTranslationUsfmAsync(
            User01,
            Project01,
            40,
            1,
            false,
            DateTime.UtcNow,
            null,
            CancellationToken.None
        );
        Assert.AreEqual(expected, usfm);
    }

    [Test]
    public async Task GetPreTranslationUsfmAsync_SuccessSpecificConfig()
    {
        // Set up test environment
        var env = new TestEnvironment();
        const string expected = "\\c 1 \\v1 Verse 1";
        env.ParatextService.ConvertUsxToUsfm(Arg.Any<UserSecret>(), Arg.Any<string>(), 40, Arg.Any<XDocument>())
            .Returns(expected);

        var config = new DraftUsfmConfig
        {
            ParagraphFormat = ParagraphBreakFormatOptions.Remove,
            QuoteFormat = QuoteStyleOptions.Normalized,
        };

        // SUT
        string usfm = await env.Service.GetPreTranslationUsfmAsync(
            User01,
            Project01,
            40,
            1,
            false,
            DateTime.UtcNow,
            config,
            CancellationToken.None
        );
        Assert.AreEqual(expected, usfm);
        await env
            .PreTranslationService.Received(1)
            .GetPreTranslationUsfmAsync(
                Project01,
                40,
                1,
                Arg.Is<DraftUsfmConfig>(d =>
                    d.ParagraphFormat == config.ParagraphFormat && d.QuoteFormat == config.QuoteFormat
                ),
                CancellationToken.None
            );
    }

    [Test]
    public async Task GetPreTranslationUsjAsync_ChapterZeroLoadsMultipleChaptersFromMongo()
    {
        // Set up test environment
        var env = new TestEnvironment();
        Usj testUsjChapterTwo = new Usj
        {
            Type = Usj.UsjType,
            Version = Usj.UsjVersion,
            Content =
            [
                new UsjMarker
                {
                    Type = "chapter",
                    Marker = "c",
                    Number = "2",
                },
                new UsjMarker
                {
                    Type = "verse",
                    Marker = "v",
                    Number = "1",
                },
                "Verse 1",
            ],
        };
        string id1 = TextDocument.GetDocId(Project01, 40, 1, TextDocument.Draft);
        env.TextDocuments.Add(new TextDocument(id1, TestUsj));
        string id2 = TextDocument.GetDocId(Project01, 40, 2, TextDocument.Draft);
        env.TextDocuments.Add(new TextDocument(id2, testUsjChapterTwo));

        // The chapters must be configured in the project document
        await env.Projects.UpdateAsync(
            Project01,
            u =>
                u.Add(
                    p => p.Texts,
                    new TextInfo { BookNum = 40, Chapters = [new Chapter { Number = 1 }, new Chapter { Number = 2 }] }
                )
        );

        // SUT
        IUsj actual = await env.Service.GetPreTranslationUsjAsync(
            User01,
            Project01,
            40,
            0,
            false,
            DateTime.UtcNow,
            null,
            CancellationToken.None
        );

        // The returned Usj will be chapter 1 and 2 combined in order
        List<object> expectedContent = [.. TestUsj.Content, .. testUsjChapterTwo.Content];
        Usj expected = new Usj
        {
            Type = Usj.UsjType,
            Version = Usj.UsjVersion,
            Content = expectedContent,
        };
        Assert.That(actual, Is.EqualTo(expected).UsingPropertiesComparer());
    }

    [Test]
    public async Task GetPreTranslationUsjAsync_CorpusDoesNotSupportUsfm()
    {
        // Set up test environment
        var env = new TestEnvironment();
        env.PreTranslationService.GetPreTranslationUsfmAsync(
                Project01,
                40,
                1,
                Arg.Any<DraftUsfmConfig>(),
                CancellationToken.None
            )
            .Throws(ServalApiExceptions.InvalidCorpus);

        // SUT
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            env.Service.GetPreTranslationUsjAsync(
                User01,
                Project01,
                40,
                1,
                false,
                DateTime.UtcNow,
                null,
                CancellationToken.None
            )
        );
    }

    [Test]
    public async Task GetPreTranslationUsjAsync_DoesNotSaveIfChapterZero()
    {
        // Set up test environment
        var env = new TestEnvironment();
        env.PreTranslationService.GetPreTranslationUsfmAsync(
                Project01,
                40,
                0,
                Arg.Any<DraftUsfmConfig>(),
                CancellationToken.None
            )
            .Returns(Task.FromResult(TestUsfm));
        env.ParatextService.GetBookText(Arg.Any<UserSecret>(), Arg.Any<string>(), 40, TestUsfm).Returns(TestUsx);

        // SUT
        IUsj actual = await env.Service.GetPreTranslationUsjAsync(
            User01,
            Project01,
            40,
            0,
            false,
            DateTime.UtcNow,
            null,
            CancellationToken.None
        );
        Assert.That(actual, Is.EqualTo(TestUsj).UsingPropertiesComparer());

        // Ensure that no document was saved
        long count = await env.TextDocuments.CountDocumentsAsync(_ => true);
        Assert.That(count, Is.Zero);
    }

    [Test]
    public async Task GetPreTranslationUsjAsync_DoesNotSaveIfSpecificConfig()
    {
        // Set up test environment
        var env = new TestEnvironment();
        var config = new DraftUsfmConfig { ParagraphFormat = ParagraphBreakFormatOptions.MoveToEnd };
        env.PreTranslationService.GetPreTranslationUsfmAsync(
                Project01,
                40,
                1,
                Arg.Any<DraftUsfmConfig>(),
                CancellationToken.None
            )
            .Returns(Task.FromResult(TestUsfm));
        env.ParatextService.GetBookText(Arg.Any<UserSecret>(), Arg.Any<string>(), 40, TestUsfm).Returns(TestUsx);

        // SUT
        IUsj actual = await env.Service.GetPreTranslationUsjAsync(
            User01,
            Project01,
            40,
            1,
            false,
            DateTime.UtcNow,
            config,
            CancellationToken.None
        );
        Assert.That(actual, Is.EqualTo(TestUsj).UsingPropertiesComparer());

        // Ensure that no document was saved
        long count = await env.TextDocuments.CountDocumentsAsync(_ => true);
        Assert.That(count, Is.Zero);
    }

    [Test]
    public async Task GetPreTranslationUsjAsync_MissingUserSecret()
    {
        // Set up test environment
        var env = new TestEnvironment();
        await env.UserSecrets.DeleteAllAsync(_ => true);

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.GetPreTranslationUsjAsync(
                User01,
                Project01,
                40,
                1,
                false,
                DateTime.UtcNow,
                null,
                CancellationToken.None
            )
        );
    }

    [Test]
    public async Task GetPreTranslationUsjAsync_NoSnapshotAtTimestamp()
    {
        // Set up test environment
        var env = new TestEnvironment();
        string id = TextDocument.GetDocId(Project01, 40, 1, TextDocument.Draft);
        env.TextDocuments.Add(new TextDocument(id, TestUsj));
        DateTime dateFinished = DateTime.UtcNow;
        env.SetupEventMetrics("EXO", "GEN", dateFinished);

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.GetPreTranslationUsjAsync(
                User01,
                Project01,
                40,
                1,
                false,
                DateTime.MinValue,
                null,
                CancellationToken.None
            )
        );
    }

    [Test]
    public async Task GetPreTranslationUsjAsync_RetrievesFromServalIfNoLocalCopy()
    {
        // Set up test environment
        var env = new TestEnvironment();
        env.PreTranslationService.GetPreTranslationUsfmAsync(
                Project01,
                40,
                1,
                Arg.Any<DraftUsfmConfig>(),
                CancellationToken.None
            )
            .Returns(Task.FromResult(TestUsfm));
        env.ParatextService.GetBookText(Arg.Any<UserSecret>(), Arg.Any<string>(), 40, TestUsfm).Returns(TestUsx);

        // SUT
        IUsj actual = await env.Service.GetPreTranslationUsjAsync(
            User01,
            Project01,
            40,
            1,
            false,
            DateTime.UtcNow,
            null,
            CancellationToken.None
        );
        Assert.That(actual, Is.EqualTo(TestUsj).UsingPropertiesComparer());

        // See if a document was saved
        long count = await env.TextDocuments.CountDocumentsAsync(_ => true);
        Assert.That(count, Is.Not.Zero);
    }

    [Test]
    public async Task GetPreTranslationUsjAsync_ServalAdminDoesNotNeedPermission()
    {
        // Set up test environment
        var env = new TestEnvironment();
        env.PreTranslationService.GetPreTranslationUsfmAsync(
                Project01,
                40,
                1,
                Arg.Any<DraftUsfmConfig>(),
                CancellationToken.None
            )
            .Returns(Task.FromResult(TestUsfm));
        env.ParatextService.GetBookText(Arg.Any<UserSecret>(), Arg.Any<string>(), 40, TestUsfm).Returns(TestUsx);

        // SUT
        IUsj actual = await env.Service.GetPreTranslationUsjAsync(
            User02,
            Project01,
            40,
            1,
            true,
            DateTime.UtcNow,
            null,
            CancellationToken.None
        );
        Assert.That(actual, Is.EqualTo(TestUsj).UsingPropertiesComparer());
    }

    [Test]
    public async Task GetPreTranslationUsjAsync_Success()
    {
        // Set up test environment
        var env = new TestEnvironment();
        string id = TextDocument.GetDocId(Project01, 40, 1, TextDocument.Draft);
        env.TextDocuments.Add(new TextDocument(id, TestUsj));

        // SUT
        IUsj actual = await env.Service.GetPreTranslationUsjAsync(
            User01,
            Project01,
            40,
            1,
            false,
            DateTime.UtcNow,
            null,
            CancellationToken.None
        );

        // We compare to a TextDocument, as that is what is returned underneath the IUsj interface
        Assert.That(actual, Is.EqualTo(new TextDocument(id, TestUsj)).UsingPropertiesComparer());
    }

    [Test]
    public async Task GetPreTranslationUsjAsync_SuccessSpecificConfig()
    {
        // Set up test environment
        var env = new TestEnvironment();
        string id = TextDocument.GetDocId(Project01, 40, 1, TextDocument.Draft);
        env.PreTranslationService.GetPreTranslationUsfmAsync(
                Project01,
                40,
                1,
                Arg.Any<DraftUsfmConfig>(),
                CancellationToken.None
            )
            .Returns(Task.FromResult(TestUsfm));
        env.ParatextService.GetBookText(Arg.Any<UserSecret>(), Paratext01, 40, TestUsfm).Returns(TestUsx);
        Usj usj = new Usj
        {
            Type = Usj.UsjType,
            Version = Usj.UsjVersion,
            Content =
            [
                new UsjMarker
                {
                    Type = "book",
                    Marker = "id",
                    Code = "MAT",
                },
                new UsjMarker
                {
                    Type = "chapter",
                    Marker = "c",
                    Number = "2",
                },
                new UsjMarker
                {
                    Type = "verse",
                    Marker = "v",
                    Number = "1",
                },
                "Original usj content",
            ],
        };
        // Add a default document snapshot
        env.TextDocuments.Add(new TextDocument(id, usj));
        var config = new DraftUsfmConfig { ParagraphFormat = ParagraphBreakFormatOptions.Remove };

        // SUT
        IUsj actual = await env.Service.GetPreTranslationUsjAsync(
            User01,
            Project01,
            40,
            1,
            false,
            DateTime.UtcNow,
            config,
            CancellationToken.None
        );

        Assert.That(actual, Is.EqualTo(TestUsj).UsingPropertiesComparer());

        await env
            .PreTranslationService.Received(1)
            .GetPreTranslationUsfmAsync(
                Project01,
                40,
                1,
                Arg.Is<DraftUsfmConfig>(d => d.ParagraphFormat == config.ParagraphFormat),
                CancellationToken.None
            );
    }

    [Test]
    public async Task GetPreTranslationUsxAsync_CorpusDoesNotSupportUsfm()
    {
        // Set up test environment
        var env = new TestEnvironment();
        env.PreTranslationService.GetPreTranslationUsfmAsync(
                Project01,
                40,
                1,
                Arg.Any<DraftUsfmConfig>(),
                CancellationToken.None
            )
            .Throws(ServalApiExceptions.InvalidCorpus);

        // SUT
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            env.Service.GetPreTranslationUsxAsync(
                User01,
                Project01,
                40,
                1,
                false,
                DateTime.UtcNow,
                null,
                CancellationToken.None
            )
        );
    }

    [Test]
    public async Task GetPreTranslationUsxAsync_MissingUserSecret()
    {
        // Set up test environment
        var env = new TestEnvironment();
        await env.UserSecrets.DeleteAllAsync(_ => true);

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.GetPreTranslationUsxAsync(
                User01,
                Project01,
                40,
                1,
                false,
                DateTime.UtcNow,
                null,
                CancellationToken.None
            )
        );
    }

    [Test]
    public async Task GetPreTranslationUsxAsync_ServalAdminDoesNotNeedPermission()
    {
        // Set up test environment
        var env = new TestEnvironment();
        const string usfm = "\\c 1 \\v1 Verse 1";
        const string usx =
            "<usx version=\"3.0\"><book code=\"MAT\" style=\"id\"></book><chapter number=\"1\" style=\"c\" />"
            + "<verse number=\"1\" style=\"v\" />Verse 1</usx>";
        env.PreTranslationService.GetPreTranslationUsfmAsync(
                Project01,
                40,
                1,
                Arg.Any<DraftUsfmConfig>(),
                CancellationToken.None
            )
            .Returns(Task.FromResult(usfm));
        env.ParatextService.GetBookText(Arg.Any<UserSecret>(), Arg.Any<string>(), 40, usfm).Returns(usx);
        string expected = UsjToUsx.UsjToUsxString(TestUsj);

        // SUT
        string actual = await env.Service.GetPreTranslationUsxAsync(
            User02,
            Project01,
            40,
            1,
            true,
            DateTime.UtcNow,
            null,
            CancellationToken.None
        );
        Assert.AreEqual(expected, actual);
    }

    [Test]
    public async Task GetPreTranslationUsxAsync_Success()
    {
        // Set up test environment
        var env = new TestEnvironment();
        const string usfm = "\\c 1 \\v1 Verse 1";
        const string usx =
            "<usx version=\"3.0\"><book code=\"MAT\" style=\"id\"></book><chapter number=\"1\" style=\"c\" />"
            + "<verse number=\"1\" style=\"v\" />Verse 1</usx>";
        env.PreTranslationService.GetPreTranslationUsfmAsync(
                Project01,
                40,
                1,
                Arg.Any<DraftUsfmConfig>(),
                CancellationToken.None
            )
            .Returns(Task.FromResult(usfm));
        env.ParatextService.GetBookText(Arg.Any<UserSecret>(), Arg.Any<string>(), 40, usfm).Returns(usx);
        string expected = UsjToUsx.UsjToUsxString(TestUsj);

        // SUT
        string actual = await env.Service.GetPreTranslationUsxAsync(
            User01,
            Project01,
            40,
            1,
            false,
            DateTime.UtcNow,
            null,
            CancellationToken.None
        );
        Assert.AreEqual(expected, actual);
    }

    [Test]
    public async Task GetPreTranslationUsxAsync_SuccessSpecificConfig()
    {
        // Set up test environment
        var env = new TestEnvironment();
        const string usfm = "\\c 1 \\v1 Verse 1";
        const string usx =
            "<usx version=\"3.0\"><book code=\"MAT\" style=\"id\"></book><chapter number=\"1\" style=\"c\" />"
            + "<verse number=\"1\" style=\"v\" />Verse 1</usx>";
        env.PreTranslationService.GetPreTranslationUsfmAsync(
                Project01,
                40,
                1,
                Arg.Any<DraftUsfmConfig>(),
                CancellationToken.None
            )
            .Returns(Task.FromResult(usfm));
        env.ParatextService.GetBookText(Arg.Any<UserSecret>(), Arg.Any<string>(), 40, usfm).Returns(usx);
        string expected = UsjToUsx.UsjToUsxString(TestUsj);
        var config = new DraftUsfmConfig { ParagraphFormat = ParagraphBreakFormatOptions.Remove };

        // SUT
        string actual = await env.Service.GetPreTranslationUsxAsync(
            User01,
            Project01,
            40,
            1,
            false,
            DateTime.UtcNow,
            config,
            CancellationToken.None
        );
        Assert.AreEqual(expected, actual);
        await env
            .PreTranslationService.Received(1)
            .GetPreTranslationUsfmAsync(
                Project01,
                40,
                1,
                Arg.Is<DraftUsfmConfig>(d => d.ParagraphFormat == config.ParagraphFormat),
                CancellationToken.None
            );
    }

    [Test]
    public async Task GetQueuedStateAsync_PreTranslationBuildCrashed()
    {
        // Set up test environment
        var env = new TestEnvironment();
        const string errorMessage = "This is an error message from Serval";
        await env.QueueBuildAsync(Project01, DateTime.UtcNow.AddHours(-6), errorMessage);

        // SUT
        ServalBuildDto? actual = await env.Service.GetQueuedStateAsync(
            User01,
            Project01,
            isServalAdmin: false,
            CancellationToken.None
        );
        Assert.AreEqual(MachineApiService.BuildStateFaulted, actual?.State);
        Assert.AreEqual(errorMessage, actual?.Message);
    }

    [Test]
    public async Task GetQueuedStateAsync_PreTranslationBuildRunTooLong()
    {
        // Set up test environment
        var env = new TestEnvironment();
        await env.QueueBuildAsync(Project01, DateTime.UtcNow.AddHours(-6));

        // SUT
        ServalBuildDto? actual = await env.Service.GetQueuedStateAsync(
            User01,
            Project01,
            isServalAdmin: false,
            CancellationToken.None
        );
        Assert.AreEqual(MachineApiService.BuildStateFaulted, actual?.State);
        Assert.IsFalse(string.IsNullOrWhiteSpace(actual?.Message));
    }

    [Test]
    public async Task GetQueuedStateAsync_PreTranslationBuildQueuedWithScriptureRange()
    {
        // Set up test environment
        var env = new TestEnvironment();
        await env.QueueBuildAsync(Project01, dateTime: DateTime.UtcNow);

        // SUT
        ServalBuildDto? actual = await env.Service.GetQueuedStateAsync(
            User01,
            Project01,
            isServalAdmin: false,
            CancellationToken.None
        );
        Assert.AreEqual(MachineApiService.BuildStateQueued, actual?.State);
        Assert.NotNull(actual?.AdditionalInfo);
        Assert.AreEqual(
            new ProjectScriptureRange { ScriptureRange = "GEN" },
            actual?.AdditionalInfo?.TranslationScriptureRanges.Single()
        );
        Assert.AreEqual(
            new ProjectScriptureRange { ScriptureRange = "EXO" },
            actual?.AdditionalInfo?.TrainingScriptureRanges.Single()
        );
    }

    [Test]
    public async Task GetQueuedStateAsync_PreTranslationBuildQueuedWithScriptureRanges()
    {
        // Set up test environment
        var env = new TestEnvironment();
        await env.QueueBuildAsync(Project02, dateTime: DateTime.UtcNow);

        // SUT
        ServalBuildDto? actual = await env.Service.GetQueuedStateAsync(
            User01,
            Project02,
            isServalAdmin: false,
            CancellationToken.None
        );
        Assert.AreEqual(MachineApiService.BuildStateQueued, actual?.State);
        Assert.NotNull(actual?.AdditionalInfo);
        Assert.AreEqual(
            new ProjectScriptureRange { ProjectId = Project03, ScriptureRange = "GEN" },
            actual?.AdditionalInfo?.TranslationScriptureRanges.Single()
        );
        Assert.AreEqual(
            new ProjectScriptureRange { ProjectId = Project03, ScriptureRange = "EXO" },
            actual?.AdditionalInfo?.TrainingScriptureRanges.Single()
        );
    }

    [Test]
    public async Task GetQueuedStateAsync_NoPreTranslationBuildQueued()
    {
        // Set up test environment
        var env = new TestEnvironment();

        // SUT
        ServalBuildDto? actual = await env.Service.GetQueuedStateAsync(
            User01,
            Project01,
            isServalAdmin: false,
            CancellationToken.None
        );
        Assert.IsNull(actual);
    }

    [Test]
    public async Task GetQueuedStateAsync_NoPermission()
    {
        // Set up test environment
        var env = new TestEnvironment();

        // SUT
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            env.Service.GetQueuedStateAsync(User02, Project01, isServalAdmin: false, CancellationToken.None)
        );
    }

    [Test]
    public async Task GetQueuedStateAsync_ServalAdminDoesNotNeedPermission()
    {
        // Set up test environment
        var env = new TestEnvironment();

        // SUT
        ServalBuildDto? actual = await env.Service.GetQueuedStateAsync(
            User02,
            Project01,
            isServalAdmin: true,
            CancellationToken.None
        );
        Assert.IsNull(actual);
    }

    [Test]
    public async Task GetQueuedStateAsync_PreTranslationsRetrieving()
    {
        // Set up test environment
        var env = new TestEnvironment();
        await env.QueueBuildAsync(Project01, dateTime: null, errorMessage: null, preTranslationsRetrieved: false);

        // SUT
        ServalBuildDto? actual = await env.Service.GetQueuedStateAsync(
            User01,
            Project01,
            isServalAdmin: false,
            CancellationToken.None
        );
        Assert.AreEqual(MachineApiService.BuildStateFinishing, actual?.State);
        Assert.IsFalse(string.IsNullOrWhiteSpace(actual?.Message));
    }

    [Test]
    public async Task ProcessBuildAsync_Canceled()
    {
        // Set up test environment
        var env = new TestEnvironment();

        // SUT
        await env.Service.ProcessBuildAsync(
            TranslationEngine01,
            ServalBuildId01,
            JobState.Canceled,
            CancellationToken.None
        );

        // One job: BuildCompletedAsync
        env.BackgroundJobClient.Received(1).Create(Arg.Any<Job>(), Arg.Any<IState>());
    }

    [Test]
    public async Task ProcessBuildAsync_Completed()
    {
        // Set up test environment
        var env = new TestEnvironment();

        // SUT
        await env.Service.ProcessBuildAsync(
            TranslationEngine01,
            ServalBuildId01,
            JobState.Completed,
            CancellationToken.None
        );

        // Two jobs: BuildCompletedAsync & RetrievePreTranslationStatusAsync
        env.BackgroundJobClient.Received(2).Create(Arg.Any<Job>(), Arg.Any<IState>());
    }

    [Test]
    public async Task ProcessBuildAsync_InvalidTranslationEngineId()
    {
        // Set up test environment
        var env = new TestEnvironment();

        // SUT
        await env.Service.ProcessBuildAsync(
            "invalid_translation_id",
            ServalBuildId01,
            JobState.Completed,
            CancellationToken.None
        );
        env.MockLogger.AssertHasEvent(logEvent => logEvent.LogLevel == LogLevel.Warning);
    }

    [Test]
    public async Task RetrievePreTranslationStatusAsync_DoesNotRecordTaskCancellation()
    {
        // Set up test environment with a completed build
        var env = new TestEnvironment();
        env.ConfigureTranslationBuild(
            new TranslationBuild
            {
                Id = ServalBuildId01,
                State = JobState.Completed,
                Pretranslate =
                [
                    new PretranslateCorpus { SourceFilters = [new ParallelCorpusFilter { ScriptureRange = "MAT" }] },
                ],
            }
        );
        env.Service.Configure()
            .UpdatePreTranslationTextDocumentsAsync(Project01, ServalBuildId01, CancellationToken.None)
            .Throws(new TaskCanceledException());

        // SUT
        await env.Service.RetrievePreTranslationStatusAsync(Project01, CancellationToken.None);

        env.ExceptionHandler.DidNotReceive().ReportException(Arg.Any<Exception>());
        Assert.IsNull(env.ProjectSecrets.Get(Project01).ServalData!.PreTranslationsRetrieved);
    }

    [Test]
    public async Task RetrievePreTranslationStatusAsync_DoesNotUpdateIfAlreadyRunning()
    {
        // Set up test environment with a completed build
        var env = new TestEnvironment();
        env.ConfigureTranslationBuild(
            new TranslationBuild
            {
                Id = ServalBuildId01,
                State = JobState.Completed,
                Pretranslate =
                [
                    new PretranslateCorpus { SourceFilters = [new ParallelCorpusFilter { ScriptureRange = "MAT" }] },
                ],
            }
        );
        env.Service.Configure()
            .UpdatePreTranslationTextDocumentsAsync(Project01, ServalBuildId01, CancellationToken.None)
            .Returns(Task.CompletedTask);
        await env.ProjectSecrets.UpdateAsync(Project01, u => u.Set(p => p.ServalData!.PreTranslationsRetrieved, false));

        // SUT
        await env.Service.RetrievePreTranslationStatusAsync(Project01, CancellationToken.None);

        await env
            .Service.DidNotReceive()
            .UpdatePreTranslationTextDocumentsAsync(Project01, ServalBuildId01, CancellationToken.None);
    }

    [Test]
    public async Task RetrievePreTranslationStatusAsync_ReportsErrors()
    {
        // Set up test environment with a completed build
        var env = new TestEnvironment();
        env.ConfigureTranslationBuild(
            new TranslationBuild
            {
                Id = ServalBuildId01,
                State = JobState.Completed,
                Pretranslate =
                [
                    new PretranslateCorpus { SourceFilters = [new ParallelCorpusFilter { ScriptureRange = "MAT" }] },
                ],
            }
        );
        ServalApiException ex = ServalApiExceptions.Forbidden;
        env.Service.Configure()
            .UpdatePreTranslationTextDocumentsAsync(Project01, ServalBuildId01, CancellationToken.None)
            .Throws(ex);

        // SUT
        await Assert.ThrowsAsync<ServalApiException>(() =>
            env.Service.RetrievePreTranslationStatusAsync(Project01, CancellationToken.None)
        );

        env.MockLogger.AssertHasEvent(logEvent => logEvent.Exception == ex);
        env.ExceptionHandler.Received().ReportException(ex);
        Assert.IsNull(env.ProjectSecrets.Get(Project01).ServalData!.PreTranslationsRetrieved);
    }

    [Test]
    public async Task RetrievePreTranslationStatusAsync_ReportsErrorWhenProjectDoesNotExist()
    {
        // Set up test environment
        var env = new TestEnvironment();
        await env.Projects.DeleteAllAsync(_ => true);
        env.ConfigureTranslationBuild(
            new TranslationBuild
            {
                State = JobState.Completed,
                Pretranslate =
                [
                    new PretranslateCorpus { SourceFilters = [new ParallelCorpusFilter { ScriptureRange = "MAT" }] },
                ],
            }
        );

        // SUT
        await env.Service.RetrievePreTranslationStatusAsync(Project01, CancellationToken.None);

        env.ExceptionHandler.Received().ReportException(Arg.Any<Exception>());
        Assert.IsNull(env.ProjectSecrets.Get(Project01).ServalData!.PreTranslationsRetrieved);
    }

    [Test]
    public async Task RetrievePreTranslationStatusAsync_ReportsErrorWhenProjectSecretDoesNotExist()
    {
        // Set up test environment
        var env = new TestEnvironment();
        await env.ProjectSecrets.DeleteAllAsync(_ => true);

        // SUT
        await env.Service.RetrievePreTranslationStatusAsync(Project01, CancellationToken.None);

        env.ExceptionHandler.Received().ReportException(Arg.Any<Exception>());
    }

    [Test]
    public async Task RetrievePreTranslationStatusAsync_UpdatesPreTranslationTextDocuments()
    {
        // Set up test environment with a completed build
        var env = new TestEnvironment();
        env.ConfigureTranslationBuild(
            new TranslationBuild
            {
                Id = ServalBuildId01,
                State = JobState.Completed,
                Pretranslate =
                [
                    new PretranslateCorpus { SourceFilters = [new ParallelCorpusFilter { ScriptureRange = "MAT" }] },
                ],
            }
        );
        env.EventMetricService.GetEventMetricsAsync(
                Project01,
                Arg.Any<EventScope[]?>(),
                Arg.Any<string[]>(),
                Arg.Any<DateTime>()
            )
            .Returns(Task.FromResult(env.GetEventMetricsForBuildCompleted(true)));
        env.Service.Configure()
            .UpdatePreTranslationTextDocumentsAsync(Project01, ServalBuildId01, CancellationToken.None)
            .Returns(Task.CompletedTask);

        // SUT
        await env.Service.RetrievePreTranslationStatusAsync(Project01, CancellationToken.None);

        await env
            .Service.Received()
            .UpdatePreTranslationTextDocumentsAsync(Project01, ServalBuildId01, CancellationToken.None);
    }

    [Test]
    public async Task RetrievePreTranslationStatusAsync_UpdatesPreTranslationStatusIfPreviouslyRun()
    {
        // Set up test environment with a completed build
        var env = new TestEnvironment();
        env.ConfigureTranslationBuild(
            new TranslationBuild
            {
                Id = ServalBuildId01,
                State = JobState.Completed,
                Pretranslate =
                [
                    new PretranslateCorpus { SourceFilters = [new ParallelCorpusFilter { ScriptureRange = "MAT" }] },
                ],
            }
        );
        env.EventMetricService.GetEventMetricsAsync(
                Project01,
                Arg.Any<EventScope[]?>(),
                Arg.Any<string[]>(),
                Arg.Any<DateTime>()
            )
            .Returns(Task.FromResult(env.GetEventMetricsForBuildCompleted(true)));
        env.Service.Configure()
            .UpdatePreTranslationTextDocumentsAsync(Project01, ServalBuildId01, CancellationToken.None)
            .Returns(Task.CompletedTask);
        await env.ProjectSecrets.UpdateAsync(Project01, u => u.Set(p => p.ServalData!.PreTranslationsRetrieved, true));

        // SUT
        await env.Service.RetrievePreTranslationStatusAsync(Project01, CancellationToken.None);

        await env
            .Service.Received()
            .UpdatePreTranslationTextDocumentsAsync(Project01, ServalBuildId01, CancellationToken.None);
    }

    [Test]
    public async Task RetrievePreTranslationStatusAsync_UpdatesScriptureRanges()
    {
        // Set up test environment with a completed build
        var env = new TestEnvironment();
        env.ConfigureTranslationBuild(
            new TranslationBuild
            {
                State = JobState.Completed,
                Pretranslate =
                [
                    new PretranslateCorpus
                    {
                        SourceFilters = [new ParallelCorpusFilter { ScriptureRange = "GEN2,4,5;LEV" }],
                    },
                ],
            }
        );
        await env.Projects.UpdateAsync(
            Project01,
            u => u.Set(p => p.TranslateConfig.DraftConfig.DraftedScriptureRange, "GEN1,3-4,7;EXO;LEV")
        );

        // SUT
        await env.Service.RetrievePreTranslationStatusAsync(Project01, CancellationToken.None);

        Assert.That(
            env.Projects.Get(Project01).TranslateConfig.DraftConfig.CurrentScriptureRange,
            Is.EqualTo("GEN2,4-5;LEV")
        );
        Assert.That(
            env.Projects.Get(Project01).TranslateConfig.DraftConfig.DraftedScriptureRange,
            Is.EqualTo("GEN1-5,7;EXO;LEV")
        );
    }

    [Test]
    public async Task RetrievePreTranslationStatusAsync_SetsDraftGenerationRequestId()
    {
        // Set up test environment with a completed build
        var env = new TestEnvironment();
        env.ConfigureTranslationBuild(
            new TranslationBuild
            {
                Id = ServalBuildId01,
                State = JobState.Completed,
                Pretranslate =
                [
                    new PretranslateCorpus { SourceFilters = [new ParallelCorpusFilter { ScriptureRange = "MAT" }] },
                ],
            }
        );
        env.Service.Configure()
            .UpdatePreTranslationTextDocumentsAsync(Project01, ServalBuildId01, CancellationToken.None)
            .Returns(Task.CompletedTask);
        const string draftGenerationRequestId = "1234";
        env.SetDraftGenerationMetricAssociation(draftGenerationRequestId);
        Activity? activity = null;
        using (new Activity("TestActivity").Start())
        {
            // SUT
            await env.Service.RetrievePreTranslationStatusAsync(Project01, CancellationToken.None);

            activity = Activity.Current;
            // Verify the Activity has the draftGenerationRequestId tag
            Assert.IsNotNull(activity, "Activity.Current should be set during execution");
            Assert.IsTrue(
                activity!.TagObjects.Any(t =>
                    t.Key == MachineProjectService.DraftGenerationRequestIdKey
                    && t.Value?.ToString() == draftGenerationRequestId
                ),
                "Activity should contain draftGenerationRequestId tag with correct value"
            );
        }
    }

    [Test]
    public async Task IsLanguageSupportedAsync_LanguageNotSupported()
    {
        // Set up test environment
        const string languageCode = "123";
        var env = new TestEnvironment();
        env.TranslationEngineTypesClient.GetLanguageInfoAsync(MachineProjectService.Nmt, languageCode)
            .Returns(Task.FromResult(new LanguageInfo { EngineType = MachineProjectService.Nmt, IsNative = false }));

        // SUT
        LanguageDto actual = await env.Service.IsLanguageSupportedAsync(languageCode, CancellationToken.None);
        Assert.AreEqual(languageCode, actual.LanguageCode);
        Assert.IsFalse(actual.IsSupported);
    }

    [Test]
    public async Task IsLanguageSupportedAsync_LanguageSupported()
    {
        // Set up test environment
        const string languageCode = "cmn";
        const string internalCode = "zho_Hans";
        var env = new TestEnvironment();
        env.TranslationEngineTypesClient.GetLanguageInfoAsync(MachineProjectService.Nmt, languageCode)
            .Returns(
                Task.FromResult(
                    new LanguageInfo
                    {
                        EngineType = MachineProjectService.Nmt,
                        InternalCode = internalCode,
                        IsNative = true,
                    }
                )
            );

        // SUT
        LanguageDto actual = await env.Service.IsLanguageSupportedAsync(languageCode, CancellationToken.None);
        Assert.AreEqual(internalCode, actual.LanguageCode);
        Assert.IsTrue(actual.IsSupported);
    }

    [Test]
    public async Task LatestTimestampForRevisionAsync_BuildAfterTimestamp()
    {
        var env = new TestEnvironment();
        DateTime timestamp = DateTime.UtcNow;
        DateTime buildRequested = timestamp.AddHours(1);
        var project = env.Projects.Get(Project01);
        var build = new ServalBuildDto
        {
            State = MachineApiService.BuildStateCompleted,
            AdditionalInfo = new ServalBuildAdditionalInfo(),
        };
        build.AdditionalInfo.DateRequested = new DateTimeOffset(buildRequested);
        build.AdditionalInfo.TranslationScriptureRanges.Add(new ProjectScriptureRange { ScriptureRange = "GEN-DEU" });
        env.Service.Configure()
            .GetBuildsAsync(User01, Project01, isServalAdmin: true, CancellationToken.None)
            .Returns(Task.FromResult<IReadOnlyList<ServalBuildDto>>([build]));

        // SUT
        DateTime actual = await env.Service.LatestTimestampForRevisionAsync(
            User01,
            project,
            bookNum: 2,
            chapterNum: 1,
            isServalAdmin: true,
            timestamp,
            CancellationToken.None
        );
        Assert.AreEqual(actual, buildRequested);
    }

    [Test]
    public async Task LatestTimestampForRevisionAsync_BuildBeforeTimestamp()
    {
        var env = new TestEnvironment();
        DateTime timestamp = DateTime.UtcNow;
        DateTime buildRequested = timestamp.AddHours(-1);
        var project = env.Projects.Get(Project01);
        var build = new ServalBuildDto
        {
            State = MachineApiService.BuildStateCompleted,
            AdditionalInfo = new ServalBuildAdditionalInfo(),
        };
        build.AdditionalInfo.DateRequested = new DateTimeOffset(buildRequested);
        build.AdditionalInfo.TranslationScriptureRanges.Add(new ProjectScriptureRange { ScriptureRange = "GEN-DEU" });
        env.Service.Configure()
            .GetBuildsAsync(User01, Project01, isServalAdmin: true, CancellationToken.None)
            .Returns(Task.FromResult<IReadOnlyList<ServalBuildDto>>([build]));

        // SUT
        DateTime actual = await env.Service.LatestTimestampForRevisionAsync(
            User01,
            project,
            bookNum: 2,
            chapterNum: 1,
            isServalAdmin: true,
            timestamp,
            CancellationToken.None
        );
        Assert.GreaterOrEqual(actual, timestamp);
    }

    [Test]
    public async Task LatestTimestampForRevisionAsync_BuildFinishing()
    {
        var env = new TestEnvironment();
        DateTime timestamp = DateTime.UtcNow;
        DateTime buildRequested = timestamp.AddHours(-1);
        var project = env.Projects.Get(Project01);
        var build = new ServalBuildDto
        {
            State = MachineApiService.BuildStateFinishing,
            AdditionalInfo = new ServalBuildAdditionalInfo(),
        };
        build.AdditionalInfo.DateRequested = new DateTimeOffset(buildRequested);
        build.AdditionalInfo.TranslationScriptureRanges.Add(new ProjectScriptureRange { ScriptureRange = "GEN-DEU" });
        env.Service.Configure()
            .GetBuildsAsync(User01, Project01, isServalAdmin: true, CancellationToken.None)
            .Returns(Task.FromResult<IReadOnlyList<ServalBuildDto>>([build]));

        // SUT
        DateTime actual = await env.Service.LatestTimestampForRevisionAsync(
            User01,
            project,
            bookNum: 2,
            chapterNum: 1,
            isServalAdmin: true,
            timestamp,
            CancellationToken.None
        );
        Assert.AreEqual(actual, timestamp);
    }

    [Test]
    public async Task LatestTimestampForRevisionAsync_BuildsDoNotContainBook()
    {
        var env = new TestEnvironment();
        DateTime timestamp = DateTime.UtcNow;
        DateTime buildRequested = timestamp.AddHours(-1);
        var project = env.Projects.Get(Project01);
        var build = new ServalBuildDto
        {
            State = MachineApiService.BuildStateFinishing,
            AdditionalInfo = new ServalBuildAdditionalInfo(),
        };
        build.AdditionalInfo.DateRequested = new DateTimeOffset(buildRequested);
        build.AdditionalInfo.TranslationScriptureRanges.Add(new ProjectScriptureRange { ScriptureRange = "LEV-DEU" });
        env.Service.Configure()
            .GetBuildsAsync(User01, Project01, isServalAdmin: true, CancellationToken.None)
            .Returns(Task.FromResult<IReadOnlyList<ServalBuildDto>>([build]));

        // SUT
        DateTime actual = await env.Service.LatestTimestampForRevisionAsync(
            User01,
            project,
            bookNum: 2,
            chapterNum: 1,
            isServalAdmin: true,
            timestamp,
            CancellationToken.None
        );
        Assert.AreEqual(actual, timestamp);
    }

    [Test]
    public async Task LatestTimestampForRevisionAsync_NoBuilds()
    {
        var env = new TestEnvironment();
        DateTime timestamp = DateTime.UtcNow;
        var project = env.Projects.Get(Project01);
        env.Service.Configure()
            .GetBuildsAsync(User01, Project01, isServalAdmin: true, CancellationToken.None)
            .Returns(Task.FromResult<IReadOnlyList<ServalBuildDto>>([]));

        // SUT
        DateTime actual = await env.Service.LatestTimestampForRevisionAsync(
            User01,
            project,
            bookNum: 2,
            chapterNum: 1,
            isServalAdmin: true,
            timestamp,
            CancellationToken.None
        );
        Assert.AreEqual(actual, timestamp);
    }

    [Test]
    public async Task StartPreTranslationBuildAsync_TheSameTrainingAndDraftingSource()
    {
        // Set up test environment
        var env = new TestEnvironment();

        // SUT
        await env.Service.StartPreTranslationBuildAsync(
            User01,
            new BuildConfig { ProjectId = Project02 },
            CancellationToken.None
        );

        await env
            .SyncService.Received(1)
            .SyncAsync(Arg.Is<SyncConfig>(s => s.ProjectId == Project03 && s.TargetOnly && s.UserId == User01));
        env.BackgroundJobClient.Received(1).Create(Arg.Any<Job>(), Arg.Any<IState>());
        Assert.AreEqual(HangfireJobId, env.ProjectSecrets.Get(Project02).ServalData!.PreTranslationJobId);
        Assert.IsNotNull(env.ProjectSecrets.Get(Project02).ServalData?.PreTranslationQueuedAt);
        Assert.IsNull(env.ProjectSecrets.Get(Project02).ServalData?.PreTranslationErrorMessage);
    }

    [Test]
    public async Task StartPreTranslationBuildAsync_DifferentTrainingAndDraftingSources()
    {
        // Set up test environment
        var env = new TestEnvironment();
        await env.Projects.UpdateAsync(
            p => p.Id == Project02,
            u =>
                u.Set(
                    s => s.TranslateConfig.DraftConfig,
                    new DraftConfig
                    {
                        DraftingSources = [new TranslateSource { ProjectRef = Project03 }],
                        TrainingSources = [new TranslateSource { ProjectRef = Project01 }],
                    }
                )
        );

        // SUT
        await env.Service.StartPreTranslationBuildAsync(
            User01,
            new BuildConfig { ProjectId = Project02 },
            CancellationToken.None
        );

        await env
            .SyncService.Received(1)
            .SyncAsync(Arg.Is<SyncConfig>(s => s.ProjectId == Project03 && s.TargetOnly && s.UserId == User01));
        await env
            .SyncService.Received(1)
            .SyncAsync(Arg.Is<SyncConfig>(s => s.ProjectId == Project01 && s.TargetOnly && s.UserId == User01));
        env.BackgroundJobClient.Received(1).Create(Arg.Any<Job>(), Arg.Any<IState>());
        Assert.AreEqual(HangfireJobId, env.ProjectSecrets.Get(Project02).ServalData!.PreTranslationJobId);
        Assert.IsNotNull(env.ProjectSecrets.Get(Project02).ServalData?.PreTranslationQueuedAt);
        Assert.IsNull(env.ProjectSecrets.Get(Project02).ServalData?.PreTranslationErrorMessage);
    }

    [Test]
    public async Task StartPreTranslationBuildAsync_NoPermission()
    {
        // Set up test environment
        var env = new TestEnvironment();

        // SUT
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            env.Service.StartPreTranslationBuildAsync(
                User02,
                new BuildConfig { ProjectId = Project01 },
                CancellationToken.None
            )
        );
    }

    [Test]
    public async Task StartPreTranslationBuildAsync_NoProject()
    {
        // Set up test environment
        var env = new TestEnvironment();

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.StartPreTranslationBuildAsync(
                User01,
                new BuildConfig { ProjectId = "invalid_project_id" },
                CancellationToken.None
            )
        );
    }

    [TestCase(DraftingEngine.Echo)]
    [TestCase(DraftingEngine.Llm)]
    public async Task StartPreTranslationBuildAsync_Success_AllowedDraftingEnginesConfigured(
        DraftingEngine draftingEngine
    )
    {
        // Set up test environment
        var env = new TestEnvironment();
        await env.Projects.UpdateAsync(
            Project01,
            u => u.Set(p => p.TranslateConfig.DraftConfig.AvailableDraftingEngines, [nameof(DraftingEngine.Llm)])
        );

        // SUT
        await env.Service.StartPreTranslationBuildAsync(
            User01,
            new BuildConfig { ProjectId = Project01, DraftingEngine = draftingEngine },
            CancellationToken.None
        );

        await env.ProjectService.Received(1).SyncAsync(User01, Project01);
        env.BackgroundJobClient.Received(1).Create(Arg.Any<Job>(), Arg.Any<IState>());
        Assert.AreEqual(HangfireJobId, env.ProjectSecrets.Get(Project01).ServalData!.PreTranslationJobId);
        Assert.IsNotNull(env.ProjectSecrets.Get(Project01).ServalData?.PreTranslationQueuedAt);
        Assert.IsNull(env.ProjectSecrets.Get(Project01).ServalData?.PreTranslationErrorMessage);
        Assert.IsTrue(env.Projects.Get(Project01).TranslateConfig.DraftConfig.DraftInProgress);
    }

    [TestCase(DraftingEngine.Nmt)]
    [TestCase(DraftingEngine.NmtWithLlmPostProcessing)]
    public async Task StartPreTranslationBuildAsync_Invalid_AllowedDraftingEnginesConfigured(
        DraftingEngine draftingEngine
    )
    {
        // Set up test environment
        var env = new TestEnvironment();
        await env.Projects.UpdateAsync(
            Project01,
            u => u.Set(p => p.TranslateConfig.DraftConfig.AvailableDraftingEngines, [nameof(DraftingEngine.Llm)])
        );

        // SUT
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            env.Service.StartPreTranslationBuildAsync(
                User01,
                new BuildConfig { ProjectId = Project01, DraftingEngine = draftingEngine },
                CancellationToken.None
            )
        );
    }

    [TestCase(DraftingEngine.Nmt)]
    [TestCase(DraftingEngine.Echo)]
    public async Task StartPreTranslationBuildAsync_Success_AllowedDraftingEnginesNotConfigured(
        DraftingEngine draftingEngine
    )
    {
        // Set up test environment
        var env = new TestEnvironment();

        // SUT
        await env.Service.StartPreTranslationBuildAsync(
            User01,
            new BuildConfig { ProjectId = Project01, DraftingEngine = draftingEngine },
            CancellationToken.None
        );

        await env.ProjectService.Received(1).SyncAsync(User01, Project01);
        env.BackgroundJobClient.Received(1).Create(Arg.Any<Job>(), Arg.Any<IState>());
        Assert.AreEqual(HangfireJobId, env.ProjectSecrets.Get(Project01).ServalData!.PreTranslationJobId);
        Assert.IsNotNull(env.ProjectSecrets.Get(Project01).ServalData?.PreTranslationQueuedAt);
        Assert.IsNull(env.ProjectSecrets.Get(Project01).ServalData?.PreTranslationErrorMessage);
        Assert.IsTrue(env.Projects.Get(Project01).TranslateConfig.DraftConfig.DraftInProgress);
    }

    [TestCase(DraftingEngine.Llm)]
    [TestCase(DraftingEngine.NmtWithLlmPostProcessing)]
    public async Task StartPreTranslationBuildAsync_Invalid_AllowedDraftingEnginesNotConfigured(
        DraftingEngine draftingEngine
    )
    {
        // Set up test environment
        var env = new TestEnvironment();

        // SUT
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            env.Service.StartPreTranslationBuildAsync(
                User01,
                new BuildConfig { ProjectId = Project01, DraftingEngine = draftingEngine },
                CancellationToken.None
            )
        );
    }

    [Test]
    public async Task StartPreTranslationBuildAsync_DeveloperOptionsDoNotMakeAnEngineAvailable()
    {
        // Set up test environment
        var env = new TestEnvironment();

        // SUT
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            env.Service.StartPreTranslationBuildAsync(
                User01,
                new BuildConfig
                {
                    ProjectId = Project01,
                    DraftingEngine = DraftingEngine.NmtWithLlmPostProcessing,
                    FastTraining = true,
                    UseCheaperLlm = true,
                },
                CancellationToken.None
            )
        );
    }

    [TestCase(1, 0, 0)]
    [TestCase(0, 1, 0)]
    [TestCase(0, 0, 1)]
    public async Task StartPreTranslationBuildAsync_RateLimitExceeded(int dayLimit, int weekLimit, int monthLimit)
    {
        // Set up test environment
        var env = new TestEnvironment();
        env.EventMetricService.GetEventMetricsAsync(
                Project01,
                scopes: [EventScope.Drafting],
                eventTypes: [nameof(MachineProjectService.BuildProjectAsync)]
            )
            .ReturnsForAnyArgs(
                Task.FromResult(
                    new QueryResults<EventMetric> { Results = [], UnpagedCount = dayLimit + weekLimit + monthLimit + 1 }
                )
            );
        await env.SiteConfigs.UpdateAsync(
            sc => sc.Name == env.SiteOptions.Value.Id,
            u =>
            {
                u.Set(sc => sc.BuildQuotaPerDay, dayLimit);
                u.Set(sc => sc.BuildQuotaPerWeek, weekLimit);
                u.Set(sc => sc.BuildQuotaPerMonth, monthLimit);
            }
        );

        // SUT
        await Assert.ThrowsAsync<LimitExceededException>(() =>
            env.Service.StartPreTranslationBuildAsync(
                User01,
                new BuildConfig { ProjectId = Project01 },
                CancellationToken.None
            )
        );
    }

    [Test]
    public async Task StartPreTranslationBuildAsync_RateLimitNotConfigured()
    {
        // Set up test environment
        var env = new TestEnvironment();
        await env.SiteConfigs.UpdateAsync(
            sc => sc.Name == env.SiteOptions.Value.Id,
            u =>
            {
                u.Set(sc => sc.BuildQuotaPerDay, 0);
                u.Set(sc => sc.BuildQuotaPerWeek, 0);
                u.Set(sc => sc.BuildQuotaPerMonth, 0);
            }
        );

        // SUT
        await env.Service.StartPreTranslationBuildAsync(
            User01,
            new BuildConfig { ProjectId = Project01 },
            CancellationToken.None
        );

        await env
            .EventMetricService.DidNotReceiveWithAnyArgs()
            .GetEventMetricsAsync(
                Project01,
                scopes: [EventScope.Drafting],
                eventTypes: [nameof(MachineProjectService.BuildProjectAsync)]
            );
        await env.ProjectService.Received(1).SyncAsync(User01, Project01);
        env.BackgroundJobClient.Received(1).Create(Arg.Any<Job>(), Arg.Any<IState>());
    }

    [Test]
    public async Task StartPreTranslationBuildAsync_RateLimitNotExceeded()
    {
        // Set up test environment
        var env = new TestEnvironment();
        env.EventMetricService.GetEventMetricsAsync(
                Project01,
                scopes: [EventScope.Drafting],
                eventTypes: [nameof(MachineProjectService.BuildProjectAsync)]
            )
            .ReturnsForAnyArgs(Task.FromResult(new QueryResults<EventMetric> { Results = [], UnpagedCount = 0 }));
        await env.SiteConfigs.UpdateAsync(
            sc => sc.Name == env.SiteOptions.Value.Id,
            u =>
            {
                u.Set(sc => sc.BuildQuotaPerDay, 5);
                u.Set(sc => sc.BuildQuotaPerWeek, 20);
                u.Set(sc => sc.BuildQuotaPerMonth, 75);
            }
        );

        // SUT
        await env.Service.StartPreTranslationBuildAsync(
            User01,
            new BuildConfig { ProjectId = Project01 },
            CancellationToken.None
        );

        await env
            .EventMetricService.ReceivedWithAnyArgs()
            .GetEventMetricsAsync(
                Project01,
                scopes: [EventScope.Drafting],
                eventTypes: [nameof(MachineProjectService.BuildProjectAsync)]
            );
        await env.ProjectService.Received(1).SyncAsync(User01, Project01);
        env.BackgroundJobClient.Received(1).Create(Arg.Any<Job>(), Arg.Any<IState>());
    }

    [Test]
    public async Task StartPreTranslationBuildAsync_BuildAlreadyQueued()
    {
        // Set up test environment
        var env = new TestEnvironment();
        DateTime queuedAt = DateTime.UtcNow;
        await env.QueueBuildAsync(Project01, dateTime: queuedAt);
        const string existingRange = "GEN";
        await env.Projects.UpdateAsync(
            Project01,
            u =>
                u.Set(
                    p => p.TranslateConfig.DraftConfig.LastSelectedTranslationScriptureRanges,
                    [new ProjectScriptureRange { ProjectId = Project01, ScriptureRange = existingRange }]
                )
        );

        // SUT
        await Assert.ThrowsAsync<BuildAlreadyRunningException>(() =>
            env.Service.StartPreTranslationBuildAsync(
                User01,
                new BuildConfig
                {
                    ProjectId = Project01,
                    TranslationScriptureRanges = [new ProjectScriptureRange { ScriptureRange = "EXO" }],
                },
                CancellationToken.None
            )
        );

        // The losing request must not clobber the active build's configuration or queued state
        Assert.AreEqual(
            existingRange,
            env.Projects.Get(Project01)
                .TranslateConfig.DraftConfig.LastSelectedTranslationScriptureRanges.Single()
                .ScriptureRange
        );
        Assert.AreEqual(HangfireJobId, env.ProjectSecrets.Get(Project01).ServalData!.PreTranslationJobId);
        Assert.AreEqual(queuedAt, env.ProjectSecrets.Get(Project01).ServalData!.PreTranslationQueuedAt);
        await env.ProjectService.DidNotReceiveWithAnyArgs().SyncAsync(User01, Project01);
        env.BackgroundJobClient.DidNotReceive().Create(Arg.Any<Job>(), Arg.Any<IState>());
    }

    [Test]
    public async Task StartPreTranslationBuildAsync_BuildAlreadyQueuedWithoutJobId()
    {
        // Set up test environment
        var env = new TestEnvironment();
        DateTime queuedAt = DateTime.UtcNow;
        await env.ProjectSecrets.UpdateAsync(
            Project01,
            u =>
            {
                u.Unset(p => p.ServalData!.PreTranslationJobId);
                u.Set(p => p.ServalData!.PreTranslationQueuedAt, queuedAt);
            }
        );

        // SUT
        await Assert.ThrowsAsync<BuildAlreadyRunningException>(() =>
            env.Service.StartPreTranslationBuildAsync(
                User01,
                new BuildConfig { ProjectId = Project01 },
                CancellationToken.None
            )
        );

        // The winning request's claim must not be released by the losing request
        Assert.AreEqual(queuedAt, env.ProjectSecrets.Get(Project01).ServalData!.PreTranslationQueuedAt);
        await env.ProjectService.DidNotReceiveWithAnyArgs().SyncAsync(User01, Project01);
    }

    [Test]
    public async Task StartPreTranslationBuildAsync_StaleQueuedClaimIsReclaimed()
    {
        // Set up test environment
        var env = new TestEnvironment();
        DateTime staleQueuedAt = DateTime.UtcNow - MachineApiService.QueuedBuildStaleThreshold - TimeSpan.FromHours(1);
        await env.ProjectSecrets.UpdateAsync(
            Project01,
            u =>
            {
                u.Unset(p => p.ServalData!.PreTranslationJobId);
                u.Set(p => p.ServalData!.PreTranslationQueuedAt, staleQueuedAt);
            }
        );

        // SUT
        await env.Service.StartPreTranslationBuildAsync(
            User01,
            new BuildConfig { ProjectId = Project01 },
            CancellationToken.None
        );

        await env.ProjectService.Received(1).SyncAsync(User01, Project01);
        Assert.AreEqual(HangfireJobId, env.ProjectSecrets.Get(Project01).ServalData!.PreTranslationJobId);
        Assert.That(
            env.ProjectSecrets.Get(Project01).ServalData!.PreTranslationQueuedAt,
            Is.GreaterThan(staleQueuedAt)
        );
    }

    [Test]
    public async Task StartPreTranslationBuildAsync_StaleQueuedClaimWithJobIdIsReclaimedAndJobDeleted()
    {
        // Set up test environment
        var env = new TestEnvironment();

        // A stale claim whose Hangfire job never ran (e.g. a continuation deleted after a failed sync)
        // leaves both the job id and the queued timestamp behind
        DateTime staleQueuedAt = DateTime.UtcNow - MachineApiService.QueuedBuildStaleThreshold - TimeSpan.FromHours(1);
        await env.QueueBuildAsync(Project01, dateTime: staleQueuedAt);

        // SUT
        await env.Service.StartPreTranslationBuildAsync(
            User01,
            new BuildConfig { ProjectId = Project01 },
            CancellationToken.None
        );

        // The abandoned job chain must be deleted so it cannot start a duplicate build later
        env.BackgroundJobClient.Received(1).ChangeState(HangfireJobId, Arg.Any<DeletedState>(), null); // Same as Delete()
        await env.ProjectService.Received(1).SyncAsync(User01, Project01);
        Assert.AreEqual(HangfireJobId, env.ProjectSecrets.Get(Project01).ServalData!.PreTranslationJobId);
        Assert.That(
            env.ProjectSecrets.Get(Project01).ServalData!.PreTranslationQueuedAt,
            Is.GreaterThan(staleQueuedAt)
        );
    }

    [Test]
    public async Task StartPreTranslationBuildAsync_OrphanedJobIdWithoutQueuedAtIsReclaimedAndJobDeleted()
    {
        // Set up test environment
        var env = new TestEnvironment();

        // A job id with no queued timestamp is an orphan; it means no build is queued and must not block drafting
        await env.ProjectSecrets.UpdateAsync(
            Project01,
            u =>
            {
                u.Set(p => p.ServalData!.PreTranslationJobId, HangfireJobId);
                u.Unset(p => p.ServalData!.PreTranslationQueuedAt);
            }
        );

        // SUT
        await env.Service.StartPreTranslationBuildAsync(
            User01,
            new BuildConfig { ProjectId = Project01 },
            CancellationToken.None
        );

        env.BackgroundJobClient.Received(1).ChangeState(HangfireJobId, Arg.Any<DeletedState>(), null); // Same as Delete()
        await env.ProjectService.Received(1).SyncAsync(User01, Project01);
        Assert.AreEqual(HangfireJobId, env.ProjectSecrets.Get(Project01).ServalData!.PreTranslationJobId);
        Assert.IsNotNull(env.ProjectSecrets.Get(Project01).ServalData!.PreTranslationQueuedAt);
    }

    [Test]
    public async Task StartPreTranslationBuildAsync_BuildAlreadyRunningOnServal()
    {
        // Set up test environment
        var env = new TestEnvironment();
        env.TranslationEnginesClient.GetCurrentBuildAsync(TranslationEngine01, null, CancellationToken.None)
            .Returns(
                Task.FromResult(
                    new TranslationBuild
                    {
                        Url = "https://example.com",
                        Id = ServalBuildId01,
                        Engine = { Id = TranslationEngine01, Url = "https://example.com" },
                    }
                )
            );

        // SUT
        await Assert.ThrowsAsync<BuildAlreadyRunningException>(() =>
            env.Service.StartPreTranslationBuildAsync(
                User01,
                new BuildConfig { ProjectId = Project01 },
                CancellationToken.None
            )
        );

        // The claim taken by this request must be released so future requests are not blocked
        Assert.IsNull(env.ProjectSecrets.Get(Project01).ServalData!.PreTranslationQueuedAt);
        await env.ProjectService.DidNotReceiveWithAnyArgs().SyncAsync(User01, Project01);
        env.BackgroundJobClient.DidNotReceive().Create(Arg.Any<Job>(), Arg.Any<IState>());
    }

    [Test]
    public async Task StartPreTranslationBuildAsync_NoBuildRunningOnServal()
    {
        // Set up test environment
        var env = new TestEnvironment();
        env.TranslationEnginesClient.GetCurrentBuildAsync(TranslationEngine01, null, CancellationToken.None)
            .Throws(ServalApiExceptions.NoContent);

        // SUT
        await env.Service.StartPreTranslationBuildAsync(
            User01,
            new BuildConfig { ProjectId = Project01 },
            CancellationToken.None
        );

        await env.ProjectService.Received(1).SyncAsync(User01, Project01);
        Assert.AreEqual(HangfireJobId, env.ProjectSecrets.Get(Project01).ServalData!.PreTranslationJobId);
    }

    [Test]
    public async Task StartPreTranslationBuildAsync_ReleasesClaimWhenEnqueueFails()
    {
        // Set up test environment
        var env = new TestEnvironment();
        env.ProjectService.SyncAsync(User01, Project01).Throws(new ParatextTokenExpiredException());

        // SUT
        await Assert.ThrowsAsync<ParatextTokenExpiredException>(() =>
            env.Service.StartPreTranslationBuildAsync(
                User01,
                new BuildConfig { ProjectId = Project01 },
                CancellationToken.None
            )
        );

        // The claim must be released so the failed request does not block future requests
        Assert.IsNull(env.ProjectSecrets.Get(Project01).ServalData!.PreTranslationQueuedAt);
    }

    [Test]
    public async Task StartPreTranslationBuildAsync_SuccessNoTrainingOrTranslationScriptureRanges()
    {
        // Set up test environment
        var env = new TestEnvironment();

        // SUT
        await env.Service.StartPreTranslationBuildAsync(
            User01,
            new BuildConfig { ProjectId = Project01 },
            CancellationToken.None
        );

        await env.ProjectService.Received(1).SyncAsync(User01, Project01);
        env.BackgroundJobClient.Received(1).Create(Arg.Any<Job>(), Arg.Any<IState>());
        Assert.AreEqual(HangfireJobId, env.ProjectSecrets.Get(Project01).ServalData!.PreTranslationJobId);
        Assert.IsNotNull(env.ProjectSecrets.Get(Project01).ServalData?.PreTranslationQueuedAt);
        Assert.IsNull(env.ProjectSecrets.Get(Project01).ServalData?.PreTranslationErrorMessage);
        Assert.IsTrue(env.Projects.Get(Project01).TranslateConfig.DraftConfig.DraftInProgress);
        Assert.IsEmpty(env.Projects.Get(Project01).TranslateConfig.DraftConfig.LastSelectedTrainingScriptureRanges);
        Assert.IsEmpty(env.Projects.Get(Project01).TranslateConfig.DraftConfig.LastSelectedTrainingDataFiles);
        Assert.IsEmpty(env.Projects.Get(Project01).TranslateConfig.DraftConfig.LastSelectedTranslationScriptureRanges);
        // The client did not report the available files, so the record stays null (rather than an empty list)
        Assert.IsNull(env.Projects.Get(Project01).TranslateConfig.DraftConfig.LastAvailableTrainingDataFiles);
    }

    [Test]
    public async Task StartPreTranslationBuildAsync_RecordsAvailableTrainingDataFilesWhenReported()
    {
        // Set up test environment
        var env = new TestEnvironment();
        const string data02 = "data02";

        // SUT
        await env.Service.StartPreTranslationBuildAsync(
            User01,
            new BuildConfig
            {
                ProjectId = Project01,
                TrainingDataFiles = { Data01 },
                AvailableTrainingDataFiles = [Data01, data02],
            },
            CancellationToken.None
        );

        DraftConfig draftConfig = env.Projects.Get(Project01).TranslateConfig.DraftConfig;
        Assert.AreEqual(new[] { Data01 }, draftConfig.LastSelectedTrainingDataFiles);
        Assert.AreEqual(new[] { Data01, data02 }, draftConfig.LastAvailableTrainingDataFiles);
    }

    [Test]
    public async Task StartPreTranslationBuildAsync_SuccessWithTrainingAndTranslationScriptureRanges()
    {
        // Set up test environment
        var env = new TestEnvironment();
        const string scriptureRange1 = "GEN";
        const string scriptureRange2 = "EXO";

        // SUT
        await env.Service.StartPreTranslationBuildAsync(
            User01,
            new BuildConfig
            {
                ProjectId = Project01,
                TrainingScriptureRanges =
                [
                    new ProjectScriptureRange { ProjectId = Project01, ScriptureRange = scriptureRange1 },
                ],
                TranslationScriptureRanges =
                [
                    new ProjectScriptureRange { ProjectId = Project02, ScriptureRange = scriptureRange2 },
                ],
                TrainingDataFiles = { Data01 },
            },
            CancellationToken.None
        );

        await env.ProjectService.Received(1).SyncAsync(User01, Project01);
        env.BackgroundJobClient.Received(1).Create(Arg.Any<Job>(), Arg.Any<IState>());
        Assert.AreEqual(HangfireJobId, env.ProjectSecrets.Get(Project01).ServalData!.PreTranslationJobId);
        Assert.IsNotNull(env.ProjectSecrets.Get(Project01).ServalData?.PreTranslationQueuedAt);
        Assert.IsNull(env.ProjectSecrets.Get(Project01).ServalData?.PreTranslationErrorMessage);
        Assert.AreEqual(
            1,
            env.Projects.Get(Project01).TranslateConfig.DraftConfig.LastSelectedTrainingScriptureRanges.Count
        );
        Assert.AreEqual(
            Project01,
            env.Projects.Get(Project01)
                .TranslateConfig.DraftConfig.LastSelectedTrainingScriptureRanges.First()
                .ProjectId
        );
        Assert.AreEqual(
            scriptureRange1,
            env.Projects.Get(Project01)
                .TranslateConfig.DraftConfig.LastSelectedTrainingScriptureRanges.First()
                .ScriptureRange
        );
        Assert.AreEqual(
            1,
            env.Projects.Get(Project01).TranslateConfig.DraftConfig.LastSelectedTranslationScriptureRanges.Count
        );
        Assert.AreEqual(
            Project02,
            env.Projects.Get(Project01)
                .TranslateConfig.DraftConfig.LastSelectedTranslationScriptureRanges.First()
                .ProjectId
        );
        Assert.AreEqual(
            scriptureRange2,
            env.Projects.Get(Project01)
                .TranslateConfig.DraftConfig.LastSelectedTranslationScriptureRanges.First()
                .ScriptureRange
        );
        Assert.AreEqual(
            Data01,
            env.Projects.Get(Project01).TranslateConfig.DraftConfig.LastSelectedTrainingDataFiles.First()
        );
        Assert.IsTrue(env.Projects.Get(Project01).TranslateConfig.DraftConfig.DraftInProgress);
    }

    [Test]
    public async Task StartPreTranslationBuildAsync_SavesEcho()
    {
        // Set up test environment
        var env = new TestEnvironment();
        SFProject project = env.Projects.Get(Project02);
        Assert.IsNull(project.TranslateConfig.DraftConfig.FastTraining);
        Assert.IsNull(project.TranslateConfig.DraftConfig.UseEcho);

        // SUT
        await env.Service.StartPreTranslationBuildAsync(
            User01,
            new BuildConfig { ProjectId = Project02, DraftingEngine = DraftingEngine.Echo },
            CancellationToken.None
        );

        await env.SyncService.Received(1).SyncAsync(Arg.Any<SyncConfig>());
        env.BackgroundJobClient.Received(1).Create(Arg.Any<Job>(), Arg.Any<IState>());
        Assert.AreEqual(HangfireJobId, env.ProjectSecrets.Get(Project02).ServalData!.PreTranslationJobId);
        Assert.IsNotNull(env.ProjectSecrets.Get(Project02).ServalData?.PreTranslationQueuedAt);

        project = env.Projects.Get(Project02);
        Assert.IsFalse(project.TranslateConfig.DraftConfig.FastTraining);
        Assert.IsTrue(project.TranslateConfig.DraftConfig.UseEcho);
    }

    [Test]
    public async Task StartPreTranslationBuildAsync_SavesDeveloperOptions()
    {
        // Set up test environment
        var env = new TestEnvironment();
        SFProject project = env.Projects.Get(Project02);
        Assert.IsNull(project.TranslateConfig.DraftConfig.FastTraining);
        Assert.IsNull(project.TranslateConfig.DraftConfig.UseEcho);

        // SUT
        await env.Service.StartPreTranslationBuildAsync(
            User01,
            new BuildConfig
            {
                ProjectId = Project02,
                DraftingEngine = DraftingEngine.Nmt,
                FastTraining = true,
                UseCheaperLlm = true,
            },
            CancellationToken.None
        );

        await env.SyncService.Received(1).SyncAsync(Arg.Any<SyncConfig>());
        env.BackgroundJobClient.Received(1).Create(Arg.Any<Job>(), Arg.Any<IState>());
        Assert.AreEqual(HangfireJobId, env.ProjectSecrets.Get(Project02).ServalData!.PreTranslationJobId);
        Assert.IsNotNull(env.ProjectSecrets.Get(Project02).ServalData?.PreTranslationQueuedAt);

        project = env.Projects.Get(Project02);
        Assert.IsTrue(project.TranslateConfig.DraftConfig.FastTraining);
        Assert.IsTrue(project.TranslateConfig.DraftConfig.UseCheaperLlm);
        Assert.IsFalse(project.TranslateConfig.DraftConfig.UseEcho);
    }

    [Test]
    public async Task StartPreTranslationBuildAsync_SavesSendEmailOnBuildFinished()
    {
        // Set up test environment
        var env = new TestEnvironment();
        SFProject project = env.Projects.Get(Project02);
        Assert.IsNull(project.TranslateConfig.DraftConfig.SendEmailOnBuildFinished);

        // SUT
        await env.Service.StartPreTranslationBuildAsync(
            User01,
            new BuildConfig { ProjectId = Project02, SendEmailOnBuildFinished = true },
            CancellationToken.None
        );

        await env.SyncService.Received(1).SyncAsync(Arg.Any<SyncConfig>());
        env.BackgroundJobClient.Received(1).Create(Arg.Any<Job>(), Arg.Any<IState>());
        Assert.AreEqual(HangfireJobId, env.ProjectSecrets.Get(Project02).ServalData!.PreTranslationJobId);
        Assert.IsNotNull(env.ProjectSecrets.Get(Project02).ServalData?.PreTranslationQueuedAt);

        project = env.Projects.Get(Project02);
        Assert.IsTrue(project.TranslateConfig.DraftConfig.SendEmailOnBuildFinished);
    }

    [Test]
    public async Task StartPreTranslationBuildAsync_OnlySyncsEachProjectOnce()
    {
        // Set up test environment
        var env = new TestEnvironment();
        await env.Projects.UpdateAsync(
            p => p.Id == Project02,
            u =>
                u.Set(
                    s => s.TranslateConfig,
                    new TranslateConfig
                    {
                        DraftConfig = new DraftConfig
                        {
                            DraftingSources = [new TranslateSource { ProjectRef = Project01 }],
                            TrainingSources =
                            [
                                new TranslateSource { ProjectRef = Project01 },
                                new TranslateSource { ProjectRef = Project01 },
                            ],
                        },
                    }
                )
        );

        // SUT
        await env.Service.StartPreTranslationBuildAsync(
            User01,
            new BuildConfig { ProjectId = Project02 },
            CancellationToken.None
        );

        await env.ProjectService.Received(1).SyncAsync(User01, Project02);
        await env.SyncService.Received(1).SyncAsync(Arg.Any<SyncConfig>());
        env.BackgroundJobClient.Received(1).Create(Arg.Any<Job>(), Arg.Any<IState>());
        Assert.AreEqual(HangfireJobId, env.ProjectSecrets.Get(Project02).ServalData!.PreTranslationJobId);
        Assert.IsNotNull(env.ProjectSecrets.Get(Project02).ServalData?.PreTranslationQueuedAt);
        Assert.IsNull(env.ProjectSecrets.Get(Project02).ServalData?.PreTranslationErrorMessage);
    }

    [Test]
    public async Task StartPreTranslationBuildAsync_WillNotSyncSourceSeparatelyIfDuplicated()
    {
        // Set up test environment
        var env = new TestEnvironment();
        await env.Projects.UpdateAsync(
            p => p.Id == Project02,
            u =>
                u.Set(
                    s => s.TranslateConfig,
                    new TranslateConfig
                    {
                        DraftConfig = new DraftConfig
                        {
                            DraftingSources = [new TranslateSource { ProjectRef = Project01 }],
                            TrainingSources = [new TranslateSource { ProjectRef = Project01 }],
                        },
                        Source = new TranslateSource { ProjectRef = Project01 },
                    }
                )
        );

        // SUT
        await env.Service.StartPreTranslationBuildAsync(
            User01,
            new BuildConfig { ProjectId = Project02 },
            CancellationToken.None
        );

        await env.ProjectService.Received(1).SyncAsync(User01, Project02);
        await env.SyncService.DidNotReceive().SyncAsync(Arg.Any<SyncConfig>());
        env.BackgroundJobClient.Received(1).Create(Arg.Any<Job>(), Arg.Any<IState>());
        Assert.AreEqual(HangfireJobId, env.ProjectSecrets.Get(Project02).ServalData!.PreTranslationJobId);
        Assert.IsNotNull(env.ProjectSecrets.Get(Project02).ServalData?.PreTranslationQueuedAt);
        Assert.IsNull(env.ProjectSecrets.Get(Project02).ServalData?.PreTranslationErrorMessage);
    }

    [Test]
    public async Task UpdatePreTranslationTextDocumentsAsync_CreatesNewDocument()
    {
        // Set up test environment
        var env = new TestEnvironment();
        const int bookNum = 1;
        const int chapterNum = 0;
        string textDocumentId = TextDocument.GetDocId(Project01, bookNum, chapter: 1, TextDocument.Draft);
        await env.SetupTextDocumentAsync(
            textDocumentId,
            bookNum,
            chapterNum,
            scriptureRange: "GEN",
            alreadyExists: false
        );

        // SUT
        await env.Service.UpdatePreTranslationTextDocumentsAsync(Project01, ServalBuildId01, CancellationToken.None);

        await env
            .PreTranslationService.Received(1)
            .GetPreTranslationUsfmAsync(
                Project01,
                bookNum,
                chapterNum,
                Arg.Any<DraftUsfmConfig>(),
                CancellationToken.None
            );
        env.ParatextService.Received(1).GetChaptersAsUsj(Arg.Any<UserSecret>(), Paratext01, bookNum, TestUsfm);
        Assert.AreEqual(1, await env.TextDocuments.CountDocumentsAsync(_ => true));
        Assert.IsNotEmpty(env.TextDocuments.Get(textDocumentId).Content!);
    }

    [Test]
    public async Task UpdatePreTranslationTextDocumentsAsync_NoProjectSecret()
    {
        // Set up test environment
        var env = new TestEnvironment();
        await env.ProjectSecrets.DeleteAllAsync(_ => true);

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.UpdatePreTranslationTextDocumentsAsync(Project01, ServalBuildId01, CancellationToken.None)
        );
    }

    [Test]
    public async Task UpdatePreTranslationTextDocumentsAsync_NoProject()
    {
        // Set up test environment
        var env = new TestEnvironment();

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.UpdatePreTranslationTextDocumentsAsync(
                "invalid_project_id",
                ServalBuildId01,
                CancellationToken.None
            )
        );
    }

    [Test]
    public async Task UpdatePreTranslationTextDocumentsAsync_NoParallelCorpusId()
    {
        // Set up test environment
        var env = new TestEnvironment();

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.UpdatePreTranslationTextDocumentsAsync(Project02, ServalBuildId01, CancellationToken.None)
        );
    }

    [Test]
    public async Task UpdatePreTranslationTextDocumentsAsync_NoTranslationEngine()
    {
        // Set up test environment
        var env = new TestEnvironment();

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.UpdatePreTranslationTextDocumentsAsync(Project03, ServalBuildId01, CancellationToken.None)
        );
    }

    [Test]
    public async Task UpdatePreTranslationTextDocumentsAsync_NoParatextUser()
    {
        // Set up test environment
        var env = new TestEnvironment();
        await env.Projects.UpdateAsync(
            p => p.Id == Project01,
            u => u.Set(s => s.UserRoles, new Dictionary<string, string> { { User01, SFProjectRole.CommunityChecker } })
        );

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.UpdatePreTranslationTextDocumentsAsync(Project01, ServalBuildId01, CancellationToken.None)
        );
    }

    [Test]
    public async Task UpdatePreTranslationTextDocumentsAsync_BuildConfidence()
    {
        // Set up test environment
        var env = new TestEnvironment();
        await env.SetupDraftMetricsAsync(Project01, ServalBuildId01);
        const int bookNum = 1;
        const int chapterNum = 0;
        string textDocumentId = TextDocument.GetDocId(Project01, bookNum, chapter: 1, TextDocument.Draft);
        await env.SetupTextDocumentAsync(
            textDocumentId,
            bookNum,
            chapterNum,
            scriptureRange: "GEN",
            alreadyExists: false
        );

        // SUT
        await env.Service.UpdatePreTranslationTextDocumentsAsync(Project01, ServalBuildId01, CancellationToken.None);

        await env
            .PreTranslationService.Received(1)
            .GetPreTranslationUsfmAsync(
                Project01,
                bookNum,
                chapterNum,
                Arg.Any<DraftUsfmConfig>(),
                CancellationToken.None
            );

        await env.PreTranslationService.Received(1).GetVerseConfidencesAsync(Project01, CancellationToken.None);
        env.ParatextService.Received(1).GetChaptersAsUsj(Arg.Any<UserSecret>(), Paratext01, bookNum, TestUsfm);
        DraftMetrics draftMetrics = env.DraftMetrics.Get(DraftMetrics.GetDocId(Project01, ServalBuildId01));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await env.TextDocuments.CountDocumentsAsync(_ => true), Is.EqualTo(1));
            Assert.That(env.TextDocuments.Get(textDocumentId).Content, Is.Not.Empty);
            Assert.That(draftMetrics.BookConfidences, Has.Count.EqualTo(1));
            Assert.That(draftMetrics.ChapterConfidences, Has.Count.EqualTo(1));
            Assert.That(draftMetrics.VerseConfidences, Has.Count.EqualTo(1));
        }
    }

    [Test]
    public async Task UpdatePreTranslationTextDocumentsAsync_SupportsChapterRanges()
    {
        // Set up test environment
        var env = new TestEnvironment();
        const int bookNum = 1;
        string textDocumentId1 = TextDocument.GetDocId(Project01, bookNum, 2, TextDocument.Draft);
        await env.SetupTextDocumentAsync(textDocumentId1, bookNum, 2, scriptureRange: "GEN2,4", alreadyExists: false);
        string textDocumentId2 = TextDocument.GetDocId(Project01, bookNum, 4, TextDocument.Draft);
        await env.SetupTextDocumentAsync(textDocumentId2, bookNum, 4, scriptureRange: "GEN2,4", alreadyExists: false);
        await env.Projects.UpdateAsync(
            Project01,
            u => u.Set(p => p.TranslateConfig.DraftConfig.DraftedScriptureRange, "GEN1,3")
        );

        // SUT
        await env.Service.UpdatePreTranslationTextDocumentsAsync(Project01, ServalBuildId01, CancellationToken.None);

        await env
            .PreTranslationService.Received(1)
            .GetPreTranslationUsfmAsync(Project01, bookNum, 2, Arg.Any<DraftUsfmConfig>(), CancellationToken.None);
        await env
            .PreTranslationService.Received(1)
            .GetPreTranslationUsfmAsync(Project01, bookNum, 4, Arg.Any<DraftUsfmConfig>(), CancellationToken.None);
        env.ParatextService.Received(2).GetChaptersAsUsj(Arg.Any<UserSecret>(), Paratext01, bookNum, TestUsfm);
        Assert.AreEqual(2, await env.TextDocuments.CountDocumentsAsync(_ => true));
        Assert.IsNotEmpty(env.TextDocuments.Get(textDocumentId1).Content!);
        Assert.IsNotEmpty(env.TextDocuments.Get(textDocumentId2).Content!);
    }

    [Test]
    public async Task UpdatePreTranslationTextDocumentsAsync_UserCannotCreateDrafts()
    {
        // Set up test environment
        var env = new TestEnvironment();
        env.ProjectRights.HasRight(Arg.Any<SFProject>(), User01, SFProjectDomain.Drafts, Operation.Create)
            .Returns(false);

        // SUT
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            env.Service.UpdatePreTranslationTextDocumentsAsync(Project01, ServalBuildId01, CancellationToken.None)
        );
    }

    [Test]
    public async Task UpdatePreTranslationTextDocumentsAsync_UpdatesExistingDocument()
    {
        // Set up test environment
        var env = new TestEnvironment();
        const int bookNum = 1;
        const int chapterNum = 1;
        string textDocumentId = TextDocument.GetDocId(Project01, bookNum, chapterNum, TextDocument.Draft);
        await env.SetupTextDocumentAsync(
            textDocumentId,
            bookNum,
            chapterNum,
            scriptureRange: "GEN1",
            alreadyExists: true
        );

        // SUT
        await env.Service.UpdatePreTranslationTextDocumentsAsync(Project01, ServalBuildId01, CancellationToken.None);

        await env
            .PreTranslationService.Received(1)
            .GetPreTranslationUsfmAsync(
                Project01,
                bookNum,
                chapterNum,
                Arg.Any<DraftUsfmConfig>(),
                CancellationToken.None
            );
        env.ParatextService.Received(1).GetChaptersAsUsj(Arg.Any<UserSecret>(), Paratext01, bookNum, Arg.Any<string>());
        Assert.AreEqual(1, await env.TextDocuments.CountDocumentsAsync(_ => true));
        Assert.IsNotEmpty(env.TextDocuments.Get(textDocumentId).Content!);
    }

    private class TestEnvironment
    {
        public TestEnvironment()
        {
            BackgroundJobClient = Substitute.For<IBackgroundJobClient>();
            BackgroundJobClient.Create(Arg.Any<Job>(), Arg.Any<IState>()).Returns(HangfireJobId);
            DeltaUsxMapper = Substitute.For<IDeltaUsxMapper>();
            HangfireJobService = Substitute.For<IHangfireJobService>();
            DraftMetrics = new MemoryRepository<DraftMetrics>();
            EventMetricService = Substitute.For<IEventMetricService>();
            EventMetricService
                .GetEventMetricsAsync(
                    Arg.Any<string?>(),
                    Arg.Any<EventScope[]?>(),
                    Arg.Any<string[]?>(),
                    Arg.Any<DateTime?>(),
                    Arg.Any<DateTime?>(),
                    Arg.Any<int>(),
                    Arg.Any<int>()
                )
                .Returns(Task.FromResult(QueryResults<EventMetric>.Empty));
            ExceptionHandler = Substitute.For<IExceptionHandler>();
            var hubContext = Substitute.For<IHubContext<NotificationHub, INotifier>>();
            var draftHubContext = Substitute.For<IHubContext<DraftNotificationHub, IDraftNotifier>>();
            MachineProjectService = Substitute.For<IMachineProjectService>();
            MockLogger = new MockLogger<MachineApiService>();
            ParatextService = Substitute.For<IParatextService>();
            ParatextService
                .GetParatextSettings(Arg.Any<UserSecret>(), Arg.Any<string>())
                .Returns(new ParatextSettings { Versification = ScrVers.English });
            PreTranslationService = Substitute.For<IPreTranslationService>();
            ProjectSecrets = new MemoryRepository<SFProjectSecret>([
                new SFProjectSecret
                {
                    Id = Project01,
                    ServalData = new ServalData
                    {
                        ParallelCorpusIdForPreTranslate = ParallelCorpusId01,
                        PreTranslationEngineId = TranslationEngine01,
                    },
                },
                new SFProjectSecret
                {
                    Id = Project02,
                    ServalData = new ServalData { PreTranslationEngineId = TranslationEngine01 },
                },
                new SFProjectSecret { Id = Project03, ServalData = new ServalData() },
            ]);
            Projects = new MemoryRepository<SFProject>([
                new SFProject
                {
                    Id = Project01,
                    ShortName = "PR1",
                    TranslateConfig = new TranslateConfig
                    {
                        DraftConfig = new DraftConfig
                        {
                            LastSelectedTranslationScriptureRanges =
                            [
                                new ProjectScriptureRange { ScriptureRange = "GEN" },
                            ],
                            LastSelectedTrainingScriptureRanges =
                            [
                                new ProjectScriptureRange { ScriptureRange = "EXO" },
                            ],
                            UsfmConfig = new DraftUsfmConfig
                            {
                                ParagraphFormat = ParagraphBreakFormatOptions.MoveToEnd,
                            },
                            LastSelectedTrainingDataFiles = [TrainingDataId01],
                        },
                    },
                    ParatextId = Paratext01,
                    Texts =
                    [
                        new TextInfo
                        {
                            BookNum = 1,
                            Chapters = [new Chapter { Number = 3 }, new Chapter { Number = 4 }],
                        },
                    ],
                    UserRoles = new Dictionary<string, string> { { User01, SFProjectRole.Administrator } },
                },
                new SFProject
                {
                    Id = Project02,
                    ParatextId = Paratext02,
                    TranslateConfig = new TranslateConfig
                    {
                        DraftConfig = new DraftConfig
                        {
                            DraftingSources = [new TranslateSource { ProjectRef = Project03 }],
                            TrainingSources = [new TranslateSource { ProjectRef = Project03 }],
                            LastSelectedTranslationScriptureRanges =
                            [
                                new ProjectScriptureRange { ProjectId = Project03, ScriptureRange = "GEN" },
                            ],
                            LastSelectedTrainingScriptureRanges =
                            [
                                new ProjectScriptureRange { ProjectId = Project03, ScriptureRange = "EXO" },
                            ],
                        },
                    },
                    UserRoles = new Dictionary<string, string> { { User01, SFProjectRole.Administrator } },
                },
                new SFProject
                {
                    Id = Project03,
                    UserRoles = new Dictionary<string, string> { { User01, SFProjectRole.Translator } },
                },
            ]);
            TextDocuments = new MemoryRepository<TextDocument>();
            Texts = new MemoryRepository<TextData>();
            ProjectRights = Substitute.For<ISFProjectRights>();
            ProjectRights
                .HasRight(Arg.Any<SFProject>(), User01, SFProjectDomain.Drafts, Operation.Create)
                .Returns(true);
            ProjectService = Substitute.For<ISFProjectService>();
            ProjectService.SyncAsync(User01, Arg.Any<string>()).Returns(Task.FromResult(HangfireJobId));
            RealtimeService = new SFMemoryRealtimeService();
            RealtimeService.AddRepository("sf_projects", OTType.Json0, Projects);
            RealtimeService.AddRepository("text_documents", OTType.Json0, TextDocuments);
            RealtimeService.AddRepository("texts", OTType.RichText, Texts);
            SiteOptions = Options.Create(
                new SiteOptions
                {
                    Id = "sf",
                    IssuesEmail = "help@scriptureforge.org",
                    Origin = "https://scriptureforge.org",
                }
            );
            SiteConfigs = new MemoryRepository<SiteConfig>([
                new SiteConfig { Id = ObjectId.GenerateNewId().ToString(), Name = SiteOptions.Value.Id },
            ]);
            SyncService = Substitute.For<ISyncService>();
            SyncService.SyncAsync(Arg.Any<SyncConfig>()).Returns(Task.FromResult(HangfireJobId));
            TranslationBuildsClient = Substitute.For<ITranslationBuildsClient>();
            TranslationEnginesClient = Substitute.For<ITranslationEnginesClient>();
            TranslationEnginesClient
                .GetAsync(TranslationEngine01, CancellationToken.None)
                .Returns(Task.FromResult(new TranslationEngine()));
            TranslationEngineTypesClient = Substitute.For<ITranslationEngineTypesClient>();

            // Build the user secrets
            DateTime aSecondAgo = DateTime.Now - TimeSpan.FromSeconds(1);
            string accessToken1 = TokenHelper.CreateAccessToken(
                issuedAt: aSecondAgo - TimeSpan.FromMinutes(20),
                expiration: aSecondAgo,
                ParatextUserId01
            );
            UserSecrets = new MemoryRepository<UserSecret>([
                new UserSecret
                {
                    Id = User01,
                    ParatextTokens = new Tokens { AccessToken = accessToken1, RefreshToken = "refresh_token_1234" },
                },
            ]);

            Service = Substitute.ForPartsOf<MachineApiService>(
                BackgroundJobClient,
                DeltaUsxMapper,
                DraftMetrics,
                EventMetricService,
                ExceptionHandler,
                hubContext,
                draftHubContext,
                HangfireJobService,
                MockLogger,
                MachineProjectService,
                ParatextService,
                PreTranslationService,
                ProjectSecrets,
                ProjectRights,
                ProjectService,
                RealtimeService,
                SiteConfigs,
                SiteOptions,
                SyncService,
                TranslationBuildsClient,
                TranslationEnginesClient,
                TranslationEngineTypesClient,
                UserSecrets
            );
        }

        public IBackgroundJobClient BackgroundJobClient { get; }
        public IDeltaUsxMapper DeltaUsxMapper { get; }
        public IEventMetricService EventMetricService { get; }
        public IExceptionHandler ExceptionHandler { get; }

        /// <summary>
        /// Sets up the background job storage to contain a job that applies a draft.
        /// </summary>
        public void SetApplyJob(string curUserId, BackgroundJobState state, DraftApplyResult? result = null) =>
            HangfireJobService
                .GetJobInfo<DraftApplyResult>(HangfireJobId)
                .Returns(
                    new HangfireJobInfo<DraftApplyResult>(
                        state,
                        nameof(IMachineApiService.ApplyPreTranslationToProjectAsync),
                        [curUserId, Project01, "GEN", Project02, DateTime.UtcNow, CancellationToken.None],
                        result
                    )
                );

        public IHangfireJobService HangfireJobService { get; }
        public IMachineProjectService MachineProjectService { get; }
        public MockLogger<MachineApiService> MockLogger { get; }
        public IParatextService ParatextService { get; }
        public IPreTranslationService PreTranslationService { get; }
        public MemoryRepository<DraftMetrics> DraftMetrics { get; }
        public MemoryRepository<SFProject> Projects { get; }
        public MemoryRepository<SFProjectSecret> ProjectSecrets { get; }
        public MemoryRepository<SiteConfig> SiteConfigs { get; }
        public MemoryRepository<TextDocument> TextDocuments { get; }
        public MemoryRepository<TextData> Texts { get; }
        public ISFProjectRights ProjectRights { get; }
        public ISFProjectService ProjectService { get; }
        public SFMemoryRealtimeService RealtimeService { get; }
        public MachineApiService Service { get; }
        public IOptions<SiteOptions> SiteOptions { get; }
        public ISyncService SyncService { get; }
        public ITranslationBuildsClient TranslationBuildsClient { get; }
        public ITranslationEnginesClient TranslationEnginesClient { get; }
        public ITranslationEngineTypesClient TranslationEngineTypesClient { get; }
        public MemoryRepository<UserSecret> UserSecrets { get; }

        public void ConfigureDraft(
            string projectId,
            int bookNum,
            int numberOfChapters,
            bool bookExists,
            bool draftExists,
            bool canWriteBook,
            int writeChapters
        )
        {
            List<ChapterDelta> chapterDeltas = [];
            StringBuilder sb = new StringBuilder();
            sb.Append($"\\id {Canon.BookNumberToId(bookNum)}\r\n");
            List<string> usx = [];
            for (int chapterNum = 1; chapterNum <= numberOfChapters; chapterNum++)
            {
                // Build the USFM and USX for the chapter
                sb.Append($"\\c {chapterNum}\r\n\\p\r\n\\v 1 First verse\r\n\\v 2 Second verse, same as the first\r\n");
                usx.Add(
                    $"<usx version=\"3.0\"><book code=\"{Canon.BookNumberToId(bookNum)}\" style=\"id\"></book>"
                        + $"<chapter number=\"{chapterNum}\" style=\"c\" />"
                        + "<verse number=\"1\" style=\"v\" />First verse"
                        + "<verse number=\"2\" style=\"v\" />Second verse, same as the first"
                        + "</usx>"
                );

                // Return chapter deltas for that USFM
                JToken draftToken1 = JToken.Parse(
                    $"{{\"insert\": {{ \"chapter\": {{ \"number\": \"{chapterNum}\", \"style\": \"c\" }} }} }}"
                );
                JToken draftToken2 = JToken.Parse(
                    "{\"insert\": { \"verse\": { \"number\": \"1\", \"style\": \"v\" } } }"
                );
                JToken draftToken3 = JToken.Parse(
                    "{\"insert\": \"New verse 1 text\", \"attributes\": { \"segment\": \"verse_1_1\" } }"
                );
                JToken draftToken4 = JToken.Parse(
                    "{\"insert\": { \"verse\": { \"number\": \"2\", \"style\": \"v\" } } }"
                );
                JToken draftToken5 = JToken.Parse(
                    "{\"insert\": \"New verse 2 text\"," + "\"attributes\": { \"segment\": \"verse_1_2\" } }"
                );
                var chapterDelta = new ChapterDelta(
                    chapterNum,
                    2,
                    true,
                    new Delta([draftToken1, draftToken2, draftToken3, draftToken4, draftToken5])
                );
                chapterDeltas.Add(chapterDelta);

                // Create the book in the realtime server if required
                if (bookExists)
                {
                    JToken textToken1 = JToken.Parse(
                        $"{{\"insert\": {{ \"chapter\": {{ \"number\": \"{chapterNum}\", \"style\": \"c\" }} }} }}"
                    );
                    JToken textToken2 = JToken.Parse(
                        "{\"insert\": { \"verse\": { \"number\": \"1\", \"style\": \"v\" } } }"
                    );
                    JToken textToken3 = JToken.Parse(
                        "{\"insert\": { \"blank\": true }, \"attributes\": { \"segment\": \"verse_1_1\" } }"
                    );
                    JToken textToken4 = JToken.Parse(
                        "{\"insert\": { \"verse\": { \"number\": \"2\", \"style\": \"v\" } } }"
                    );
                    JToken textToken5 = JToken.Parse(
                        "{\"insert\": \"Old verse 2 text\"," + "\"attributes\": { \"segment\": \"verse_1_2\" } }"
                    );

                    TextData textData = new TextData(
                        new Delta([textToken1, textToken2, textToken3, textToken4, textToken5])
                    )
                    {
                        Id = TextData.GetTextDocId(projectId, bookNum, chapterNum),
                    };
                    Texts.Add(textData);
                }

                // Create a local copy of the draft in the realtime server if required
                if (draftExists)
                {
                    TextDocument textDocument = new TextDocument
                    {
                        Id = TextDocument.GetDocId(projectId, bookNum, chapterNum, TextDocument.Draft),
                        Type = Usj.UsjType,
                        Version = Usj.UsjVersion,
                        Content =
                        [
                            new UsjMarker
                            {
                                Type = "book",
                                Marker = "id",
                                Code = Canon.BookNumberToId(bookNum),
                            },
                            new UsjMarker
                            {
                                Type = "chapter",
                                Marker = "c",
                                Number = chapterNum.ToString(),
                            },
                            new UsjMarker
                            {
                                Type = "verse",
                                Marker = "v",
                                Number = "1",
                            },
                            "Previous verse 1 draft",
                        ],
                    };
                    TextDocuments.Add(textDocument);
                }
            }

            string usfm = sb.ToString();
            PreTranslationService
                .GetPreTranslationUsfmAsync(
                    projectId,
                    bookNum,
                    chapterNum: 0,
                    Arg.Any<DraftUsfmConfig>(),
                    CancellationToken.None
                )
                .Returns(Task.FromResult(usfm));

            ParatextService
                .GetChaptersAsUsj(Arg.Any<UserSecret>(), Paratext01, bookNum, usfm)
                .Returns(usx.Select(UsxToUsj.UsxStringToUsj));

            // Return the chapter deltas for the specific chapter
            DeltaUsxMapper
                .ToChapterDeltas(Arg.Any<XDocument>())
                .Returns(callInfo =>
                {
                    var usxDoc = callInfo.Arg<XDocument>();
                    string chapterNumber = usxDoc.Descendants("chapter").First().Attribute("number")!.Value;
                    return [chapterDeltas.Single(c => c.Number == int.Parse(chapterNumber))];
                });

            // Update the permissions for the user applying the draft
            ProjectService
                .When(x =>
                    x.UpdatePermissionsAsync(
                        Arg.Any<string>(),
                        Arg.Any<IDocument<SFProject>>(),
                        users: null,
                        books: Arg.Any<IReadOnlyList<int>>(),
                        CancellationToken.None
                    )
                )
                .Do(callInfo =>
                {
                    string userId = callInfo.ArgAt<string>(0);
                    var projectDoc = callInfo.ArgAt<IDocument<SFProject>>(1);
                    foreach (var text in projectDoc.Data!.Texts)
                    {
                        text.Permissions.TryAdd(
                            userId,
                            canWriteBook ? TextInfoPermission.Write : TextInfoPermission.Read
                        );
                        foreach (var chapter in text.Chapters)
                        {
                            // A user who cannot write the book has no chapter permissions from Paratext. They are
                            // only granted to administrators for added chapters, by UpdateParatextPermissionsForNewBooksAsync.
                            chapter.Permissions.TryAdd(
                                userId,
                                canWriteBook && chapter.Number <= writeChapters
                                    ? TextInfoPermission.Write
                                    : TextInfoPermission.Read
                            );
                        }
                    }
                });

            // Update the permissions for the user adding new books
            ParatextService
                .When(x =>
                    x.UpdateParatextPermissionsForNewBooksAsync(
                        Arg.Any<UserSecret>(),
                        Arg.Any<string>(),
                        Arg.Any<IDocument<SFProject>>(),
                        booksToUpdate: [],
                        currentUserOnly: false,
                        writeToParatext: false
                    )
                )
                .Do(callInfo =>
                {
                    UserSecret userSecret = callInfo.ArgAt<UserSecret>(0);
                    var projectDoc = callInfo.ArgAt<IDocument<SFProject>>(2);
                    foreach (var text in projectDoc.Data!.Texts)
                    {
                        text.Permissions.TryAdd(
                            userSecret.Id,
                            canWriteBook ? TextInfoPermission.Write : TextInfoPermission.Read
                        );
                        foreach (var chapter in text.Chapters)
                        {
                            chapter.Permissions.TryAdd(
                                userSecret.Id,
                                chapter.Number <= writeChapters ? TextInfoPermission.Write : TextInfoPermission.Read
                            );
                        }
                    }
                });

            // Update the permissions for  the user applying the draft to existing books
            ParatextService
                .When(x =>
                    x.UpdateParatextPermissionsForNewBooksAsync(
                        Arg.Any<UserSecret>(),
                        Arg.Any<string>(),
                        Arg.Any<IDocument<SFProject>>(),
                        booksToUpdate: Arg.Any<int[]>(),
                        currentUserOnly: true,
                        writeToParatext: false,
                        addedChapters: Arg.Any<IReadOnlyDictionary<int, int[]>?>()
                    )
                )
                .Do(callInfo =>
                {
                    UserSecret userSecret = callInfo.ArgAt<UserSecret>(0);
                    var projectDoc = callInfo.ArgAt<IDocument<SFProject>>(2);
                    int[] booksToUpdate = callInfo.ArgAt<int[]>(3);
                    var addedChapters = callInfo.ArgAt<IReadOnlyDictionary<int, int[]>?>(6);
                    foreach (var text in projectDoc.Data!.Texts.Where(t => booksToUpdate.Contains(t.BookNum)))
                    {
                        text.Permissions.TryAdd(
                            userSecret.Id,
                            canWriteBook ? TextInfoPermission.Write : TextInfoPermission.Read
                        );
                        int[] added = addedChapters?.GetValueOrDefault(text.BookNum) ?? [];
                        foreach (var chapter in text.Chapters)
                        {
                            // An administrator who cannot write the book is only given write permission on added chapters
                            bool writable =
                                chapter.Number <= writeChapters && (canWriteBook || added.Contains(chapter.Number));
                            chapter.Permissions[userSecret.Id] = writable
                                ? TextInfoPermission.Write
                                : TextInfoPermission.Read;
                        }
                    }
                });
        }

        public async Task VerifyDraftAsync(
            DraftApplyResult result,
            string targetProjectId,
            int numberOfChapters,
            bool bookExists,
            bool canWriteBook,
            int writeChapters
        )
        {
            if (targetProjectId == Project02)
            {
                await ParatextService
                    .Received()
                    .UpdateParatextPermissionsForNewBooksAsync(
                        Arg.Any<UserSecret>(),
                        Arg.Any<string>(),
                        Arg.Any<IDocument<SFProject>>(),
                        booksToUpdate: [],
                        currentUserOnly: false,
                        writeToParatext: false
                    );
            }
            else
            {
                await ProjectService
                    .Received()
                    .UpdatePermissionsAsync(
                        User01,
                        Arg.Any<IDocument<SFProject>>(),
                        users: null,
                        books: Arg.Any<IReadOnlyList<int>>(),
                        CancellationToken.None
                    );
            }

            ExceptionHandler.DidNotReceive().ReportException(Arg.Any<Exception>());

            await Assert.ThatAsync(
                () => TextDocuments.CountDocumentsAsync(t => t != null),
                Is.EqualTo(numberOfChapters)
            );

            // Project01 already has chapters 3 and 4 of the book. If the user cannot write to the book, but has write
            // permission on chapters, only the chapters added to the book are written, not the existing chapters.
            // A newly created book has no existing chapters, so all of its writable chapters are written.
            int existingChapters = targetProjectId == Project01 ? 2 : 0;
            bool canWriteAddedChaptersOnly = !canWriteBook && writeChapters > 0;

            int numberOfTexts = 0;
            if (canWriteBook && writeChapters > 0)
            {
                // The number of texts will correspond to the number of written chapters
                numberOfTexts = writeChapters;
            }
            else if (bookExists && targetProjectId == Project01)
            {
                // The number of texts will correspond to the number of chapters in the book to start with
                numberOfTexts = numberOfChapters;
            }
            else if (canWriteAddedChaptersOnly)
            {
                numberOfTexts = numberOfChapters - existingChapters;
            }

            await Assert.ThatAsync(
                () => Texts.CountDocumentsAsync(t => t.Id.Contains(targetProjectId)),
                Is.EqualTo(numberOfTexts)
            );

            Assert.That(
                result.ChangesSaved,
                Is.EqualTo((canWriteBook && writeChapters > 0) || canWriteAddedChaptersOnly)
            );
            if (writeChapters < numberOfChapters)
            {
                Assert.That(result.Failures, Is.Not.Empty);
            }
        }

        public TranslationBuild ConfigureTranslationBuild(TranslationBuild? translationBuild = null)
        {
            const string message = "Finalizing";
            const double percentCompleted = 0.95;
            const int revision = 553;
            const JobState state = JobState.Active;
            translationBuild ??= new TranslationBuild
            {
                Url = "https://example.com",
                Id = ServalBuildId01,
                Engine = { Id = "engineId", Url = "https://example.com" },
                Message = message,
                Progress = percentCompleted,
                Revision = revision,
                State = state,
            };
            TranslationEnginesClient
                .CancelBuildAsync(TranslationEngine01, CancellationToken.None)
                .Returns(Task.FromResult(translationBuild));
            TranslationEnginesClient
                .GetBuildAsync(TranslationEngine01, translationBuild.Id, minRevision: null, CancellationToken.None)
                .Returns(Task.FromResult(translationBuild));
            TranslationEnginesClient
                .GetCurrentBuildAsync(TranslationEngine01, minRevision: null, CancellationToken.None)
                .Returns(Task.FromResult(translationBuild));
            TranslationEnginesClient
                .GetAllBuildsAsync(TranslationEngine01, CancellationToken.None)
                .Returns(Task.FromResult<IList<TranslationBuild>>([translationBuild]));
            return translationBuild;
        }

        public QueryResults<EventMetric> GetEventMetricsForBuildCompleted(bool sendEmailOnBuildFinished) =>
            new QueryResults<EventMetric>
            {
                Results =
                [
                    new EventMetric
                    {
                        EventType = nameof(MachineApiService.StartPreTranslationBuildAsync),
                        Payload =
                        {
                            {
                                "buildConfig",
                                BsonDocument.Parse(
                                    JsonConvert.SerializeObject(
                                        new BuildConfig
                                        {
                                            ProjectId = Project01,
                                            SendEmailOnBuildFinished = sendEmailOnBuildFinished,
                                        }
                                    )
                                )
                            },
                        },
                        ProjectId = Project01,
                        Result = new BsonString(ServalBuildId01),
                        Scope = EventScope.Drafting,
                        UserId = User01,
                    },
                ],
                UnpagedCount = 1,
            };

        public async Task QueueBuildAsync(
            string sfProjectId,
            DateTime? dateTime,
            string? errorMessage = null,
            bool? preTranslationsRetrieved = null
        ) =>
            await ProjectSecrets.UpdateAsync(
                sfProjectId,
                u =>
                {
                    u.Set(p => p.ServalData!.PreTranslationJobId, HangfireJobId);
                    u.Set(p => p.ServalData!.PreTranslationQueuedAt, dateTime);
                    u.Set(p => p.ServalData!.PreTranslationsRetrieved, preTranslationsRetrieved);
                    if (string.IsNullOrWhiteSpace(errorMessage))
                    {
                        u.Unset(p => p.ServalData!.PreTranslationErrorMessage);
                    }
                    else
                    {
                        u.Set(p => p.ServalData!.PreTranslationErrorMessage, errorMessage);
                    }
                }
            );

        /// <summary>
        /// Sets up a text document and the API calls used to create and update it.
        /// </summary>
        /// <param name="textDocumentId">The id of the document.</param>
        /// <param name="bookNum">The book number.</param>
        /// <param name="chapterNum">The chapter number.</param>
        /// <param name="scriptureRange">The current scripture range.</param>
        /// <param name="alreadyExists">
        /// If <c>true</c>, ensure the document is already in <see cref="TextDocuments"/>, but with empty content.
        /// </param>
        public async Task SetupTextDocumentAsync(
            string textDocumentId,
            int bookNum,
            int chapterNum,
            string scriptureRange,
            bool alreadyExists
        )
        {
            await Projects.UpdateAsync(
                Project01,
                u => u.Set(p => p.TranslateConfig.DraftConfig.CurrentScriptureRange, scriptureRange)
            );
            PreTranslationService
                .GetPreTranslationUsfmAsync(
                    Project01,
                    bookNum,
                    chapterNum,
                    Arg.Any<DraftUsfmConfig>(),
                    CancellationToken.None
                )
                .Returns(Task.FromResult(TestUsfm));
            int preTranslationChapterNum = chapterNum == 0 ? 1 : chapterNum;
            PreTranslationService
                .GetVerseConfidencesAsync(Project01, CancellationToken.None)
                .Returns(
                    Task.FromResult<IEnumerable<VerseConfidence>>([
                        new VerseConfidence(
                            bookNum,
                            preTranslationChapterNum,
                            verseNum: 1,
                            confidence: 0.6020749899712906
                        ),
                    ])
                );
            ParatextService.GetChaptersAsUsj(Arg.Any<UserSecret>(), Paratext01, bookNum, TestUsfm).Returns([TestUsj]);

            if (alreadyExists)
            {
                TextDocuments.Add(new TextDocument(textDocumentId, TestEmptyUsj));

                // Add two ops for this text document
                Op[] ops =
                [
                    new Op
                    {
                        Metadata = new OpMetadata { Timestamp = DateTime.UtcNow.AddMinutes(-30) },
                        Version = 1,
                    },
                    new Op
                    {
                        Metadata = new OpMetadata
                        {
                            Timestamp = DateTime.UtcNow.AddMinutes(-10),
                            UserId = "user01",
                            Source = OpSource.Draft,
                        },
                        Version = 2,
                    },
                ];
                RealtimeService.GetRepository<TextDocument>().SetOps(textDocumentId, ops);
            }
        }

        public void SetupEventMetrics(
            string translationScriptureRange,
            string trainingScriptureRange,
            DateTime requestedDateTime
        )
        {
            string[] buildIds = [ServalBuildId01, ServalBuildId02];
            EventMetricService
                .GetEventMetricsAsync(Project01, Arg.Any<EventScope[]?>(), Arg.Any<string[]>())
                .Returns(
                    Task.FromResult(
                        new QueryResults<EventMetric>
                        {
                            Results = buildIds.Select(buildId => new EventMetric
                            {
                                Result = buildId,
                                EventType = "BuildProjectAsync",
                                Payload =
                                {
                                    {
                                        "buildConfig",
                                        BsonDocument.Parse(
                                            JsonConvert.SerializeObject(
                                                new BuildConfig
                                                {
                                                    TrainingScriptureRanges =
                                                    [
                                                        new ProjectScriptureRange
                                                        {
                                                            ProjectId = Project02,
                                                            ScriptureRange = trainingScriptureRange,
                                                        },
                                                    ],
                                                    TranslationScriptureRanges =
                                                    [
                                                        new ProjectScriptureRange
                                                        {
                                                            ProjectId = Project03,
                                                            ScriptureRange = translationScriptureRange,
                                                        },
                                                    ],
                                                    ProjectId = Project01,
                                                }
                                            )
                                        )
                                    },
                                },
                                ProjectId = Project01,
                                Scope = EventScope.Drafting,
                                TimeStamp = requestedDateTime,
                                UserId = User01,
                            }),
                            UnpagedCount = 1,
                        }
                    )
                );
        }

        /// <summary>
        /// Adds a draft text document for the specified chapter to the realtime service.
        /// </summary>
        public void AddDraftTextDocument(string projectId, int bookNum, int chapterNum) =>
            TextDocuments.Add(
                new TextDocument
                {
                    Id = TextDocument.GetDocId(projectId, bookNum, chapterNum, TextDocument.Draft),
                    Type = Usj.UsjType,
                    Version = Usj.UsjVersion,
                    Content =
                    [
                        new UsjMarker
                        {
                            Type = "chapter",
                            Marker = "c",
                            Number = chapterNum.ToString(),
                        },
                        new UsjMarker
                        {
                            Type = "verse",
                            Marker = "v",
                            Number = "1",
                        },
                        $"Chapter {chapterNum} verse 1",
                    ],
                }
            );

        /// <summary>
        /// Sets up pre-translation builds on Serval for Project01, with each build's translation scripture range
        /// and requested date recorded via a BuildProjectAsync event metric. A null scripture range simulates a
        /// legacy build recorded before event metrics existed.
        /// </summary>
        public void SetupPreTranslationBuilds(
            params (string BuildId, string? ScriptureRange, DateTime DateRequested, JobState State)[] builds
        )
        {
            TranslationEnginesClient
                .GetAllBuildsAsync(TranslationEngine01, CancellationToken.None)
                .Returns(
                    Task.FromResult<IList<TranslationBuild>>([
                        .. builds.Select(b => new TranslationBuild
                        {
                            Url = "https://example.com",
                            Id = b.BuildId,
                            Engine = new ResourceLink { Id = TranslationEngine01, Url = "https://example.com" },
                            Message = string.Empty,
                            Progress = 0,
                            Revision = 43,
                            State = b.State,
                            DateFinished = b.DateRequested.AddMinutes(30),
                        }),
                    ])
                );
            EventMetricService
                .GetEventMetricsAsync(Project01, Arg.Any<EventScope[]?>(), Arg.Any<string[]>())
                .Returns(
                    Task.FromResult(
                        new QueryResults<EventMetric>
                        {
                            Results = builds
                                .Where(b => b.ScriptureRange is not null)
                                .Select(b => new EventMetric
                                {
                                    Result = b.BuildId,
                                    EventType = "BuildProjectAsync",
                                    Payload =
                                    {
                                        {
                                            "buildConfig",
                                            BsonDocument.Parse(
                                                JsonConvert.SerializeObject(
                                                    new BuildConfig
                                                    {
                                                        TranslationScriptureRanges =
                                                        [
                                                            new ProjectScriptureRange
                                                            {
                                                                ProjectId = Project01,
                                                                ScriptureRange = b.ScriptureRange!,
                                                            },
                                                        ],
                                                        ProjectId = Project01,
                                                    }
                                                )
                                            )
                                        },
                                    },
                                    ProjectId = Project01,
                                    Scope = EventScope.Drafting,
                                    TimeStamp = b.DateRequested,
                                    UserId = User01,
                                }),
                            UnpagedCount = builds.Length,
                        }
                    )
                );
        }

        public async Task SetupDraftMetricsAsync(string sfProjectId, string buildId)
        {
            DraftMetrics.Add(
                new DraftMetrics
                {
                    Id = Models.DraftMetrics.GetDocId(sfProjectId, buildId),
                    BookConfidences = [new BookConfidence { BookNum = 1, Confidence = 0.6 }],
                    ChapterConfidences =
                    [
                        new ChapterConfidence
                        {
                            BookNum = 1,
                            ChapterNum = 1,
                            Confidence = 0.6,
                        },
                    ],
                    VerseConfidences =
                    [
                        new VerseConfidence
                        {
                            BookNum = 1,
                            ChapterNum = 1,
                            Verse = "1",
                            VerseNum = 1,
                            Confidence = 0.6,
                        },
                    ],
                }
            );
        }

        public static void AssertCoreBuildProperties(TranslationBuild translationBuild, ServalBuildDto? actual)
        {
            string buildDtoId = $"{Project01}.{translationBuild.Id}";
            Assert.IsNotNull(actual);
            Assert.AreEqual(translationBuild.Message, actual!.Message);
            Assert.AreEqual(translationBuild.Progress, actual.PercentCompleted);
            Assert.AreEqual(translationBuild.Revision, actual.Revision);
            Assert.AreEqual(translationBuild.State.ToString().ToUpperInvariant(), actual.State);
            Assert.AreEqual(buildDtoId, actual.Id);
            Assert.AreEqual(MachineApi.GetBuildHref(Project01, translationBuild.Id), actual.Href);
            Assert.AreEqual(Project01, actual.Engine.Id);
            Assert.AreEqual(MachineApi.GetEngineHref(Project01), actual.Engine.Href);
        }

        /// <summary>Used either to test the empty situation, or because it is not important for the test.</summary>
        public void SetEmptyDraftGenerationMetricAssociations()
        {
            // Mock for GetEventMetricsAsync in GetDraftGenerationRequestIdForBuildAsync
            EventMetricService
                .GetEventMetricsAsync(
                    Arg.Any<string?>(),
                    Arg.Any<EventScope[]?>(),
                    Arg.Any<string[]>(),
                    Arg.Any<DateTime?>(),
                    Arg.Any<DateTime?>(),
                    Arg.Any<int>(),
                    Arg.Any<int>()
                )
                .Returns(Task.FromResult(QueryResults<EventMetric>.Empty));
        }

        public void SetDraftGenerationMetricAssociation(string draftGenerationRequestId)
        {
            // Mock the event metrics service to return a build event with draftGenerationRequestId tag
            EventMetricService
                .GetEventMetricsAsync(
                    Arg.Any<string?>(),
                    Arg.Is<EventScope[]?>(s => s != null && s.Contains(EventScope.Drafting)),
                    Arg.Is<string[]>(t => t.Contains(nameof(Services.MachineProjectService.BuildProjectAsync))),
                    Arg.Any<DateTime?>(),
                    Arg.Any<DateTime?>(),
                    Arg.Any<int>(),
                    Arg.Any<int>()
                )
                .Returns(
                    Task.FromResult(
                        new QueryResults<EventMetric>
                        {
                            Results =
                            [
                                new EventMetric
                                {
                                    EventType = nameof(Services.MachineProjectService.BuildProjectAsync),
                                    ProjectId = Project01,
                                    Result = ServalBuildId01,
                                    Tags = new Dictionary<string, BsonValue>
                                    {
                                        {
                                            Services.MachineProjectService.DraftGenerationRequestIdKey,
                                            draftGenerationRequestId
                                        },
                                    },
                                },
                            ],
                            UnpagedCount = 1,
                        }
                    )
                );
        }
    }
}
