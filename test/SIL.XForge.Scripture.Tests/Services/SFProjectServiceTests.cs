#nullable disable warnings
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Driver;
using Newtonsoft.Json;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using NSubstitute.ReturnsExtensions;
using NUnit.Framework;
using SIL.Scripture;
using SIL.XForge.Configuration;
using SIL.XForge.DataAccess;
using SIL.XForge.EventMetrics;
using SIL.XForge.Models;
using SIL.XForge.Realtime;
using SIL.XForge.Scripture.Models;
using SIL.XForge.Scripture.Realtime;
using SIL.XForge.Services;
using SIL.XForge.Utils;
using Options = Microsoft.Extensions.Options.Options;

namespace SIL.XForge.Scripture.Services;

[TestFixture]
public class SFProjectServiceTests
{
    private const string Project01 = "project01";
    private const string Project02 = "project02";
    private const string Project03 = "project03";
    private const string Project04 = "project04";
    private const string Project05 = "project05";
    private const string Project06 = "project06";
    private const string Resource01 = "resource_project";
    private const string SourceOnly = "source_only";
    private const string Resource01PTId = "resid_is_16_char";
    private const string ResourceNeedsSync = "resource_sync_needed";
    private const string ResourceNeedsSyncPTId = "resource_sync_id";
    private const string User01 = "user01";
    private const string User02 = "user02";
    private const string User03 = "user03";
    private const string User04 = "user04";
    private const string User05 = "user05";
    private const string User06 = "user06";
    private const string User07 = "user07";
    private const string LinkExpiredUser = "linkexpireduser";
    private const string SiteId = "xf";
    private const string PTProjectIdNotYetInSF = "paratext_notYetInSF";
    private const string EventType01 = "eventType01";
    private const string Role01 = "role01";
    private static readonly string[] Permissions =
    [
        SFProjectRights.JoinRight(SFProjectDomain.Answers, Operation.Create),
        SFProjectRights.JoinRight(SFProjectDomain.AnswerComments, Operation.Create),
    ];

    [Test]
    public async Task InviteAsync_InvalidEmail()
    {
        var env = new TestEnvironment();
        const string email = "newuser@example.com";
        const string role = SFProjectRole.CommunityChecker;
        env.EmailService.ValidateEmail(email).Returns(false);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            env.Service.InviteAsync(
                User01,
                Project03,
                email,
                "en",
                role,
                TestEnvironment.WebsiteUrl,
                CancellationToken.None
            )
        );
    }

    [Test]
    public async Task InviteAsync_ProjectAdminSharingDisabled_UserInvited()
    {
        var env = new TestEnvironment();
        const string email = "newuser@example.com";
        const string role = SFProjectRole.CommunityChecker;

        await env.Service.InviteAsync(
            User01,
            Project01,
            email,
            "en",
            role,
            TestEnvironment.WebsiteUrl,
            CancellationToken.None
        );
        await env
            .EmailService.Received(1)
            .SendEmailAsync(
                email,
                Arg.Any<string>(),
                Arg.Is<string>(body =>
                    body.Contains($"http://localhost/projects/{Project01}?sharing=true&shareKey=1234abc")
                    && body.Contains("The project invitation link expires in 14 days")
                ),
                CancellationToken.None
            );
        SFProjectSecret projectSecret = env.ProjectSecrets.Get(Project01);
        Assert.That(projectSecret.ShareKeys.Single(sk => sk.Email == email).ProjectRole, Is.EqualTo(role));
    }

    [Test]
    public async Task InviteAsync_SpecificSharingEnabled_UserInvited()
    {
        var env = new TestEnvironment();
        const string email = "newuser@example.com";
        const string role = SFProjectRole.CommunityChecker;

        await env.Service.InviteAsync(
            User01,
            Project03,
            email,
            "en",
            role,
            TestEnvironment.WebsiteUrl,
            CancellationToken.None
        );
        await env
            .EmailService.Received(1)
            .SendEmailAsync(
                email,
                Arg.Any<string>(),
                Arg.Is<string>(body =>
                    body.Contains($"http://localhost/projects/{Project03}?sharing=true&shareKey=1234abc")
                    && body.Contains("The project invitation link expires in 14 days")
                ),
                CancellationToken.None
            );

        // Code was recorded in database and email address was encoded in ShareKeys
        SFProjectSecret projectSecret = env.ProjectSecrets.Get(Project03);
        Assert.That(projectSecret.ShareKeys.Single(sk => sk.Email == email).Key, Is.EqualTo("1234abc"));
        Assert.That(projectSecret.ShareKeys.Single(sk => sk.Email == email).ProjectRole, Is.EqualTo(role));
    }

    [Test]
    public async Task InviteAsync_SpecificSharingEnabled_InvitedWithTranslateRoles()
    {
        var env = new TestEnvironment();
        const string observerEmail = "sf_observer@example.com";
        const string observerKey = "sfobserverkey";
        env.SecurityService.GenerateKey().Returns(observerKey);
        await env.Service.InviteAsync(
            User02,
            Project04,
            observerEmail,
            "en",
            SFProjectRole.Viewer,
            TestEnvironment.WebsiteUrl,
            CancellationToken.None
        );
        SFProjectSecret projectSecret = env.ProjectSecrets.Get(Project04);
        Assert.That(
            projectSecret.ShareKeys.Any(s =>
                s.Email == observerEmail && s.Key == observerKey && s.ProjectRole == SFProjectRole.Viewer
            ),
            Is.True
        );
        await env
            .EmailService.Received(1)
            .SendEmailAsync(
                observerEmail,
                Arg.Any<string>(),
                Arg.Is<string>(body =>
                    body.Contains($"http://localhost/projects/{Project04}?sharing=true&shareKey={observerKey}")
                ),
                CancellationToken.None
            );

        const string reviewerEmail = "reviewer@example.com";
        const string reviewerKey = "reviewerKey";
        env.SecurityService.GenerateKey().Returns(reviewerKey);
        await env.Service.InviteAsync(
            User02,
            Project04,
            reviewerEmail,
            "en",
            SFProjectRole.Commenter,
            TestEnvironment.WebsiteUrl,
            CancellationToken.None
        );
        projectSecret = env.ProjectSecrets.Get(Project04);
        Assert.That(
            projectSecret.ShareKeys.Any(s =>
                s.Email == reviewerEmail && s.Key == reviewerKey && s.ProjectRole == SFProjectRole.Commenter
            ),
            Is.True
        );
        await env
            .EmailService.Received(1)
            .SendEmailAsync(
                reviewerEmail,
                Arg.Any<string>(),
                Arg.Is<string>(body =>
                    body.Contains($"http://localhost/projects/{Project04}?sharing=true&shareKey={reviewerKey}")
                ),
                CancellationToken.None
            );
    }

    [Test]
    public async Task InviteAsync_SpecificSharingEnabled_UserInvitedTwiceButWithSameCode()
    {
        var env = new TestEnvironment();
        const string email = "bob@example.com";
        const string initialRole = SFProjectRole.CommunityChecker;
        const string endingRole = SFProjectRole.Viewer;

        SFProjectSecret projectSecret = env.ProjectSecrets.Get(Project03);
        Assert.That(
            projectSecret.ShareKeys.Single(sk => sk.Email == email).ExpirationTime,
            Is.LessThan(DateTime.UtcNow.AddDays(2)),
            "setup"
        );
        var invitees = await env.Service.InvitedUsersAsync(User01, Project03);
        Assert.That(
            invitees.Select(i => i.Email),
            Is.EquivalentTo(
                new[] { "bob@example.com", "expired@example.com", "user03@example.com", "bill@example.com" }
            ),
            "setup"
        );
        Assert.That(invitees[0].Role == initialRole);

        await env.Service.InviteAsync(
            User01,
            Project03,
            email,
            "en",
            endingRole,
            TestEnvironment.WebsiteUrl,
            CancellationToken.None
        );
        // Invitation email was resent but with original code and updated time
        await env
            .EmailService.Received(1)
            .SendEmailAsync(
                Arg.Is(email),
                Arg.Any<string>(),
                Arg.Is<string>(body =>
                    body.Contains($"http://localhost/projects/{Project03}?sharing=true&shareKey=key1111")
                ),
                CancellationToken.None
            );

        projectSecret = env.ProjectSecrets.Get(Project03);
        Assert.That(
            projectSecret.ShareKeys.Single(sk => sk.Email == email).Key,
            Is.EqualTo("key1111"),
            "Code should not have been changed"
        );
        Assert.That(
            projectSecret.ShareKeys.Single(sk => sk.Email == email).ExpirationTime,
            Is.GreaterThan(DateTime.UtcNow.AddDays(13))
        );
        Assert.That(projectSecret.ShareKeys.Single(sk => sk.Email == email).ProjectRole, Is.EqualTo(endingRole));

        invitees = await env.Service.InvitedUsersAsync(User01, Project03);
        Assert.That(
            invitees.Select(i => i.Email),
            Is.EquivalentTo(["bob@example.com", "expired@example.com", "user03@example.com", "bill@example.com"])
        );
    }

    [Test]
    public async Task InviteAsync_SpecificSharingEnabledCodeExpired_UserInvitedWithNewCode()
    {
        var env = new TestEnvironment();
        const string email = "expired@example.com";
        const string role = SFProjectRole.CommunityChecker;

        SFProjectSecret projectSecret = env.ProjectSecrets.Get(Project03);
        Assert.That(
            projectSecret.ShareKeys.Any(sk => sk.Email == email && sk.ExpirationTime < DateTime.UtcNow),
            Is.True,
            "setup"
        );

        env.SecurityService.GenerateKey().Returns("newkey");
        await env.Service.InviteAsync(
            User01,
            Project03,
            email,
            "en",
            role,
            TestEnvironment.WebsiteUrl,
            CancellationToken.None
        );
        // Invitation email was sent with a new code
        await env
            .EmailService.Received(1)
            .SendEmailAsync(
                Arg.Is(email),
                Arg.Any<string>(),
                Arg.Is<string>(body =>
                    body.Contains($"http://localhost/projects/{Project03}?sharing=true&shareKey=newkey")
                ),
                CancellationToken.None
            );

        projectSecret = env.ProjectSecrets.Get(Project03);
        Assert.That(
            projectSecret.ShareKeys.Single(sk => sk.Email == email).Key,
            Is.EqualTo("newkey"),
            "Code should not have been changed"
        );
        Assert.That(projectSecret.ShareKeys.Single(sk => sk.Email == email).ProjectRole, Is.EqualTo(role));
    }

    [Test]
    public async Task InviteAsync_LinkSharingEnabled_UserInvited()
    {
        var env = new TestEnvironment();
        const string email = "newuser@example.com";
        const string role = SFProjectRole.CommunityChecker;
        // SUT
        await env.Service.InviteAsync(
            User02,
            Project02,
            email,
            "en",
            role,
            TestEnvironment.WebsiteUrl,
            CancellationToken.None
        );
        await env
            .EmailService.Received(1)
            .SendEmailAsync(
                email,
                Arg.Any<string>(),
                Arg.Is<string>(body =>
                    body.Contains($"http://localhost/projects/{Project02}?sharing=true&shareKey=1234abc")
                ),
                CancellationToken.None
            );
        SFProjectSecret projectSecret = env.ProjectSecrets.Get(Project02);
        Assert.That(projectSecret.ShareKeys.Single(sk => sk.Key == "1234abc").ProjectRole, Is.EqualTo(role));
    }

    [Test]
    public async Task InviteAsync_SendsCorrectEmailBody()
    {
        var env = new TestEnvironment();
        const string email = "newuser@example.com";
        const string role = SFProjectRole.CommunityChecker;

        // Set the inviter name to a value containing HTML to verify it is encoded in the body
        await env
            .RealtimeService.GetRepository<User>()
            .ReplaceAsync(
                new User
                {
                    Id = User01,
                    Email = "user01@example.com",
                    ParatextId = "pt-user01",
                    Name = "User <01>",
                    Roles = [SystemRole.User],
                    Sites = new Dictionary<string, Site>
                    {
                        {
                            SiteId,
                            new Site { Projects = { Project01, Project03, SourceOnly } }
                        },
                    },
                }
            );

        await env.Service.InviteAsync(
            User01,
            Project03,
            email,
            "en",
            role,
            TestEnvironment.WebsiteUrl,
            CancellationToken.None
        );

        const string url = "http://localhost/projects/project03?sharing=true&shareKey=1234abc&locale=en";
        const string expectedSubject = "You've been invited to the project project03 on xForge";
        string expectedBody =
            $"<p>Hello,<p>User &lt;01&gt; invites you to join the project03 project on xForge."
            + "<p>Just click the link below, choose how to log in, and you will be ready to start."
            + $"<p><p>To join, go to <a href=\"{url}\">{url}</a><p>"
            + "The project invitation link expires in 14 days."
            + "<p>If you are not already a xForge user, then after clicking the link, click <b>Sign Up</b> and do one of the following:"
            + "<ul><li>Click <b>Sign up with Paratext</b> and follow the instructions to access xForge using an existing Paratext account, or</li>"
            + "<li>Click <b>Sign up with Google</b> and follow the instructions to access xForge using an existing Google account (such as Gmail), or</li>"
            + "<li>Click <b>Sign up with Facebook</b> and follow the instructions to access xForge using an existing Facebook account, or</li>"
            + "<li>Enter your email address and a new password for your xForge account and click Sign up.</li></ul></p><p></p>"
            + "<p>Regards,<p>The xForge team</p>";
        await env.EmailService.Received(1).SendEmailAsync(email, expectedSubject, expectedBody, CancellationToken.None);
    }

    [Test]
    public async Task InviteAsync_SharingDisabled_ForbiddenError()
    {
        var env = new TestEnvironment();
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            env.Service.InviteAsync(
                User02,
                Project01,
                "newuser@example.com",
                "en",
                SFProjectRole.CommunityChecker,
                TestEnvironment.WebsiteUrl,
                CancellationToken.None
            )
        );
        await env
            .EmailService.DidNotReceiveWithAnyArgs()
            .SendEmailAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), CancellationToken.None);
    }

    [Test]
    public async Task InviteAsync_SpecificSharingEnabled_ProjectUserNotInvited()
    {
        var env = new TestEnvironment();
        const string email = "user02@example.com";
        const string role = SFProjectRole.CommunityChecker;
        SFProject project = env.GetProject(Project03);
        Assert.That(project.UserRoles.TryGetValue(User02, out string userRole), Is.True);
        Assert.That(userRole, Is.EqualTo(role), "setup - user should already be a project user");

        Assert.That(
            await env.Service.InviteAsync(
                User01,
                Project03,
                email,
                "en",
                role,
                TestEnvironment.WebsiteUrl,
                CancellationToken.None
            ),
            Is.False
        );
        project = env.GetProject(Project03);
        Assert.That(project.UserRoles.ContainsKey(User02), Is.True, "user should still be a project user");

        SFProjectSecret projectSecret = env.ProjectSecrets.Get(Project03);
        Assert.That(
            projectSecret.ShareKeys.Any(sk => sk.Email == email),
            Is.False,
            "no sharekey should have been added"
        );

        // Email should not have been sent
        await env
            .EmailService.DidNotReceiveWithAnyArgs()
            .SendEmailAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), CancellationToken.None);
    }

    [Test]
    public async Task InviteAsync_UserNotOnProject_ForbiddenError()
    {
        var env = new TestEnvironment();
        const string email = "newuser@example.com";
        const string role = SFProjectRole.CommunityChecker;
        await Assert.DoesNotThrowAsync(() =>
            env.Service.InviteAsync(
                User02,
                Project03,
                email,
                "en",
                role,
                TestEnvironment.WebsiteUrl,
                CancellationToken.None
            )
        );
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            env.Service.InviteAsync(
                User03,
                Project03,
                email,
                "en",
                role,
                TestEnvironment.WebsiteUrl,
                CancellationToken.None
            )
        );
    }

    [Test]
    public async Task ReserveLinkSharingKeyAsync_GenerateNewKeyIfMaxUsersReached()
    {
        var env = new TestEnvironment();
        SFProjectSecret projectSecret = env.ProjectSecrets.Get(Project06);

        Assert.That(
            projectSecret.ShareKeys.Any(sk =>
                sk.Key == "maxUsersReached"
                && sk.ShareLinkType == ShareLinkType.Recipient
                && sk.ProjectRole == SFProjectRole.Viewer
                && sk.UsersGenerated == 250
            ),
            Is.True,
            "setup"
        );
        env.SecurityService.GenerateKey().Returns("newKey");

        string shareLink = await env.Service.GetLinkSharingKeyAsync(
            User07,
            Project06,
            SFProjectRole.Viewer,
            ShareLinkType.Recipient,
            14
        );
        Assert.That(shareLink, Is.EqualTo("newKey"));
        projectSecret = env.ProjectSecrets.Get(Project06);
        Assert.That(
            projectSecret.ShareKeys.Any(sk =>
                sk.Key == "newKey"
                && sk.ShareLinkType == ShareLinkType.Recipient
                && sk.ProjectRole == SFProjectRole.Viewer
                && sk.Reserved == null
                && sk.UsersGenerated == 0
                && sk.ExpirationTime != null
            ),
            Is.True
        );
    }

    [Test]
    public async Task ReserveLinkSharingKeyAsync_GenerateNewKeyIfReserved()
    {
        var env = new TestEnvironment();
        SFProjectSecret projectSecret = env.ProjectSecrets.Get(Project06);

        Assert.That(
            projectSecret.ShareKeys.Any(sk =>
                sk.Key == "reservedKey"
                && sk.ShareLinkType == ShareLinkType.Recipient
                && sk.ProjectRole == SFProjectRole.Viewer
            ),
            Is.True,
            "setup"
        );
        env.SecurityService.GenerateKey().Returns("newKey");

        string shareLink = await env.Service.GetLinkSharingKeyAsync(
            User07,
            Project06,
            SFProjectRole.Viewer,
            ShareLinkType.Recipient,
            14
        );
        Assert.That(shareLink, Is.EqualTo("newKey"));
        projectSecret = env.ProjectSecrets.Get(Project06);
        Assert.That(
            projectSecret.ShareKeys.Any(sk =>
                sk.Key == "newKey"
                && sk.ShareLinkType == ShareLinkType.Recipient
                && sk.ProjectRole == SFProjectRole.Viewer
                && sk.Reserved == null
                && sk.ExpirationTime != null
            ),
            Is.True
        );
    }

    [Test]
    public void GetProjectSecret_ReturnsSecret()
    {
        var env = new TestEnvironment();
        var shareKey = "abcd";

        // SUT
        SFProjectSecret projectSecret = env.Service.GetProjectSecretByShareKey(shareKey);

        Assert.AreEqual(projectSecret.Id, Project01);
    }

    [Test]
    public void GetProjectSecret_ThrowsOnNotFound()
    {
        var env = new TestEnvironment();
        var shareKey = "invalid";

        // SUT
        Assert.Throws<DataNotFoundException>(() => env.Service.GetProjectSecretByShareKey(shareKey));
    }

    [Test]
    public async Task GetLinkSharingKeyAsync_LinkDoesNotExist_NewShareKeyCreated()
    {
        var env = new TestEnvironment();
        await env.Service.UpdateSettingsAsync(User01, Project03, new SFProjectSettings());
        SFProjectSecret projectSecret = env.ProjectSecrets.Get(Project03);
        Assert.That(projectSecret.ShareKeys.Any(sk => sk.Email == null), Is.False);
        env.SecurityService.GenerateKey().Returns("newkey");

        string shareLink = await env.Service.GetLinkSharingKeyAsync(
            User02,
            Project03,
            SFProjectRole.CommunityChecker,
            ShareLinkType.Anyone,
            14
        );
        Assert.That(shareLink, Is.EqualTo("newkey"));
        projectSecret = env.ProjectSecrets.Get(Project03);
        Assert.That(projectSecret.ShareKeys.Single(sk => sk.Email == null).Key, Is.EqualTo("newkey"));
    }

    [Test]
    public async Task GetLinkSharingKeyAsync_GeneratesNewLink_EachCall()
    {
        var env = new TestEnvironment();
        const string role = SFProjectRole.CommunityChecker;

        env.SecurityService.GenerateKey().Returns("key1");
        string shareLink1 = await env.Service.GetLinkSharingKeyAsync(User02, Project02, role, ShareLinkType.Anyone, 14);
        env.SecurityService.GenerateKey().Returns("key2");
        string shareLink2 = await env.Service.GetLinkSharingKeyAsync(User02, Project02, role, ShareLinkType.Anyone, 14);

        Assert.AreNotEqual(shareLink1, shareLink2);
    }

    [Test]
    public async Task GetLinkSharingKeyAsync_LinkHasExpired_NewShareKeyCreated()
    {
        var env = new TestEnvironment();
        const string role = SFProjectRole.Viewer;
        SFProjectSecret projectSecret = env.ProjectSecrets.Get(Project06);

        Assert.That(
            projectSecret.ShareKeys.Any(sk => sk.Key == "expiredKey" && sk.ExpirationTime < DateTime.Now),
            Is.True,
            "setup - a link sharing key should exist"
        );
        env.SecurityService.GenerateKey().Returns("newkey");
        string shareLink = await env.Service.GetLinkSharingKeyAsync(
            User07,
            Project06,
            role,
            ShareLinkType.Recipient,
            14
        );
        Assert.That(shareLink, Is.EqualTo("newkey"));
    }

    [Test]
    public async Task GetLinkSharingKeyAsync_LinkSharingDisabled_ForbiddenError()
    {
        var env = new TestEnvironment();
        SFProjectSecret projectSecret = env.ProjectSecrets.Get(Project01);
        Assert.That(projectSecret.ShareKeys.Count, Is.EqualTo(2));
        await Assert.ThrowsAsync<ForbiddenException>(async () =>
            await env.Service.GetLinkSharingKeyAsync(
                User02,
                Project01,
                SFProjectRole.CommunityChecker,
                ShareLinkType.Anyone,
                14
            )
        );
        projectSecret = env.ProjectSecrets.Get(Project01);
        Assert.That(projectSecret.ShareKeys.Count, Is.EqualTo(2));
    }

    [Test]
    public async Task GetLinkSharingKeyAsync_UserInvitesObserver_SucceedsForUsersWithRights()
    {
        var env = new TestEnvironment();
        string key = await env.Service.GetLinkSharingKeyAsync(
            User01,
            Project01,
            SFProjectRole.Viewer,
            ShareLinkType.Anyone,
            14
        );
        Assert.That(key, Is.Not.Null);
        // An sf observer should have rights to invite another observer
        key = await env.Service.GetLinkSharingKeyAsync(
            User06,
            Project01,
            SFProjectRole.Viewer,
            ShareLinkType.Anyone,
            30
        );
        Assert.That(key, Is.Not.Null);
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            env.Service.GetLinkSharingKeyAsync(User02, Project01, SFProjectRole.Viewer, ShareLinkType.Anyone, 30)
        );
    }

    [Test]
    public async Task GetLinkSharingKeyAsync_UserInvitesReviewer_SucceedsForAdmins()
    {
        var env = new TestEnvironment();
        string key = await env.Service.GetLinkSharingKeyAsync(
            User01,
            Project01,
            SFProjectRole.Commenter,
            ShareLinkType.Anyone,
            14
        );
        Assert.That(key, Is.Not.Null);
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            env.Service.GetLinkSharingKeyAsync(User02, Project01, SFProjectRole.Commenter, ShareLinkType.Anyone, 21)
        );
    }

    [Test]
    public async Task IncreaseShareKeyUsersGenerated()
    {
        var env = new TestEnvironment();
        var shareKey = "linksharing02";
        ValidShareKey validShareKey = await env.Service.CheckShareKeyValidity(shareKey);
        Assert.AreEqual(validShareKey.ShareKey.UsersGenerated, 0);

        // SUT
        await env.Service.IncreaseShareKeyUsersGenerated(shareKey);

        validShareKey = await env.Service.CheckShareKeyValidity(shareKey);
        Assert.AreEqual(validShareKey.ShareKey.UsersGenerated, 1);
    }

    [Test]
    public async Task JoinWithShareKeyAsync_LinkSharingDisabledAndUserOnProject_Success()
    {
        var env = new TestEnvironment();
        SFProject project = env.GetProject(Project01);
        Assert.That(project.UserRoles.ContainsKey(User02), Is.True, "setup");
        await Assert.DoesNotThrowAsync(() => env.Service.JoinWithShareKeyAsync(User02, "abcd"));
    }

    [Test]
    public async Task JoinWithShareKeyAsync_MissingUser()
    {
        var env = new TestEnvironment();
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.JoinWithShareKeyAsync("missing_user_id", "abcd")
        );
    }

    [Test]
    public async Task JoinWithShareKeyAsync_LinkSharingDisabledAndUserNotOnProject_Forbidden()
    {
        var env = new TestEnvironment();
        SFProject project = env.GetProject(Project02);
        Assert.That(project.UserRoles.ContainsKey(User03), Is.False, "setup");
        env.ProjectRights.RoleHasRight(
                project: Arg.Is<SFProject>(p => p.Id == Project02),
                role: SFProjectRole.CommunityChecker,
                SFProjectDomain.UserInvites,
                Operation.Create
            )
            .Returns(false);
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.JoinWithShareKeyAsync(User03, "linksharing02")
        );
    }

    [Test]
    public async Task JoinWithShareKeyAsync_LinkFromAdmin_SharingDisabledAndUserNotOnProject_Success()
    {
        var env = new TestEnvironment();
        SFProject project = env.GetProject(Project02);
        Assert.That(project.UserRoles.ContainsKey(User03), Is.False, "setup");
        env.ProjectRights.RoleHasRight(
                project: Arg.Is<SFProject>(p => p.Id == Project02),
                role: SFProjectRole.CommunityChecker,
                SFProjectDomain.UserInvites,
                Operation.Create
            )
            .Returns(false);
        await Assert.DoesNotThrowAsync(() => env.Service.JoinWithShareKeyAsync(User03, "reusableLinkFromAdmin"));
    }

    [Test]
    public async Task JoinWithShareKeyAsync_LinkSharingEnabled_UserJoined()
    {
        var env = new TestEnvironment();
        SFProject project = env.GetProject(Project02);
        Assert.That(project.UserRoles.ContainsKey(User03), Is.False, "setup");

        await env.Service.JoinWithShareKeyAsync(User03, "linksharing02");
        project = env.GetProject(Project02);
        Assert.That(project.UserRoles.TryGetValue(User03, out string userRole), Is.True);
        Assert.That(userRole, Is.EqualTo(SFProjectRole.CommunityChecker));
        User user = env.GetUser(User03);
        Assert.That(user.Sites[SiteId].Projects, Contains.Item(Project02));
    }

    [Test]
    public async Task JoinWithShareKeyAsync_LinkSharingEnabledAndUserHasPTRole_UserJoined()
    {
        var env = new TestEnvironment();
        SFProject project = env.GetProject(Project04);
        Assert.That(project.UserRoles.ContainsKey(User03), Is.False, "setup");
        env.ParatextService.TryGetProjectRoleAsync(Arg.Any<UserSecret>(), Arg.Any<string>(), CancellationToken.None)
            .Returns(Task.FromResult(new Attempt<string>(SFProjectRole.Translator)));

        await env.Service.JoinWithShareKeyAsync(User03, "linksharing04");
        project = env.GetProject(Project04);
        Assert.That(project.UserRoles.TryGetValue(User03, out string userRole), Is.True);
        Assert.That(userRole, Is.EqualTo(SFProjectRole.Translator));
        User user = env.GetUser(User03);
        Assert.That(user.Sites[SiteId].Projects, Contains.Item(Project04));
    }

    [Test]
    public async Task JoinWithShareKeyAsync_LinkSharingEnabledAndShareKeyExists_UserJoined()
    {
        var env = new TestEnvironment();
        SFProject project = env.GetProject(Project02);
        SFProjectSecret projectSecret = env.ProjectSecrets.Get(Project02);

        Assert.That(project.UserRoles.ContainsKey(User03), Is.False, "setup");
        Assert.That(projectSecret.ShareKeys.Any(sk => sk.Key == "existingkeyuser03"), Is.True, "setup");

        await env.Service.JoinWithShareKeyAsync(User03, "existingkeyuser03");
        project = env.GetProject(Project02);

        Assert.That(project.UserRoles.ContainsKey(User03), Is.True, "User should have been added to project");
    }

    [Test]
    public async Task JoinWithShareKeyAsync_CommunityCheckerCantUseReusable_WhenCheckingDisabled()
    {
        var env = new TestEnvironment();
        SFProject project = env.GetProject(Project06);
        SFProjectSecret projectSecret = env.ProjectSecrets.Get(Project06);

        Assert.That(project.CheckingConfig.CheckingEnabled, Is.False, "setup");
        Assert.That(project.UserRoles.ContainsKey(User03), Is.False, "setup");
        Assert.That(projectSecret.ShareKeys.Any(sk => sk.Key == "CheckerMultiUseFromNonAdmin"), Is.True, "setup");

        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.JoinWithShareKeyAsync(User03, "CheckerMultiUseFromNonAdmin")
        );
    }

    [Test]
    public async Task JoinWithShareKeyAsync_CommunityCheckerCantUseSingle_WhenCheckingDisabled()
    {
        var env = new TestEnvironment();
        SFProject project = env.GetProject(Project06);
        SFProjectSecret projectSecret = env.ProjectSecrets.Get(Project06);

        Assert.That(project.CheckingConfig.CheckingEnabled, Is.False, "setup");
        Assert.That(project.UserRoles.ContainsKey(User03), Is.False, "setup");
        Assert.That(projectSecret.ShareKeys.Any(sk => sk.Key == "CheckerSingleUse"), Is.True, "setup");

        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.JoinWithShareKeyAsync(User03, "CheckerSingleUse")
        );
    }

    [Test]
    public async Task JoinWithShareKeyAsync_SpecificSharingAlternateUser_UserJoined()
    {
        var env = new TestEnvironment();
        SFProject project = env.GetProject(Project03);

        Assert.That(project.UserRoles.ContainsKey(User04), Is.False, "setup");
        var invitees = await env.Service.InvitedUsersAsync(User01, Project03);
        Assert.That(
            invitees.Select(i => i.Email),
            Is.EquivalentTo(
                new[] { "bob@example.com", "expired@example.com", "user03@example.com", "bill@example.com" }
            ),
            "setup"
        );

        // Use the sharekey linked to user03
        await env.Service.JoinWithShareKeyAsync(User04, "key1234");
        project = env.GetProject(Project03);

        Assert.That(project.UserRoles.ContainsKey(User04), Is.True, "User should have been added to project");

        invitees = await env.Service.InvitedUsersAsync(User01, Project03);
        Assert.That(
            invitees.Select(i => i.Email),
            Is.EquivalentTo(new[] { "bob@example.com", "expired@example.com", "bill@example.com" })
        );
    }

    [Test]
    public async Task JoinWithShareKeyAsync_SpecificSharingLinkExpired_ExistingUser_Success()
    {
        var env = new TestEnvironment();

        await env.Service.JoinWithShareKeyAsync(User01, "onetimekeyalreadyused");
        SFProject project = env.GetProject(Project01);
        SFProjectSecret projectSecret = env.ProjectSecrets.Get(Project01);

        ShareKey oneTimeKeyUsed = projectSecret.ShareKeys.FirstOrDefault(sk => sk.Key == "onetimekeyalreadyused");

        Assert.That(oneTimeKeyUsed?.RecipientUserId != User01, Is.True, "setup");
        Assert.That(project.UserRoles.ContainsKey(User01), Is.True, "Existing users should have access to project.");
    }

    [Test]
    public async Task JoinWithShareKeyAsync_SpecificSharingLinkExpired_ForbiddenError()
    {
        var env = new TestEnvironment();
        SFProject project = env.GetProject(Project03);
        SFProjectSecret projectSecret = env.ProjectSecrets.Get(Project03);

        Assert.That(project.UserRoles.ContainsKey(LinkExpiredUser), Is.False, "setup");
        Assert.That(projectSecret.ShareKeys.Any(sk => sk.Email == "expired@example.com"), Is.True, "setup");

        await Assert.ThrowsAsync<DataNotFoundException>(
            () => env.Service.JoinWithShareKeyAsync(LinkExpiredUser, "keyexp"),
            "The user should be forbidden to join the project: Email was in ShareKeys, but code was expired."
        );

        var invitees = await env.Service.InvitedUsersAsync(User01, Project03);
        Assert.That(
            invitees.Select(i => i.Email),
            Is.EquivalentTo(
                new[] { "bob@example.com", "expired@example.com", "user03@example.com", "bill@example.com" }
            )
        );
    }

    [Test]
    public async Task JoinWithShareKeyAsync_ReusableSharingLinkExpired_ForbiddenError()
    {
        var env = new TestEnvironment();
        SFProject project = env.GetProject(Project06);

        Assert.That(project.UserRoles.ContainsKey(User03), Is.False, "setup");

        await Assert.ThrowsAsync<DataNotFoundException>(
            () => env.Service.JoinWithShareKeyAsync(User03, "expiredKeyReusable"),
            "The user should be forbidden to join the project: Code was expired."
        );
    }

    [Test]
    public async Task JoinWithShareKeyAsync_SpecificSharingAndWrongCode_ForbiddenError()
    {
        var env = new TestEnvironment();
        SFProject project = env.GetProject(Project03);
        SFProjectSecret projectSecret = env.ProjectSecrets.Get(Project03);

        Assert.That(project.UserRoles.ContainsKey(User03), Is.False, "setup");
        Assert.That(projectSecret.ShareKeys.Any(sk => sk.Email == "user03@example.com"), Is.True, "setup");

        await Assert.ThrowsAsync<DataNotFoundException>(
            () => env.Service.JoinWithShareKeyAsync(User03, "badcode"),
            "The user should be forbidden to join the project: Email address was in ShareKeys list, but wrong code was given."
        );
    }

    [Test]
    public async Task JoinWithShareKeyAsync_SpecificSharingAndRightKey_UserJoined()
    {
        var env = new TestEnvironment();
        SFProject project = env.GetProject(Project03);
        SFProjectSecret projectSecret = env.ProjectSecrets.Get(Project03);

        Assert.That(project.UserRoles.ContainsKey(User03), Is.False, "setup");
        Assert.That(projectSecret.ShareKeys.Any(sk => sk.Key == "key1234"), Is.True, "setup");
        Assert.That(projectSecret.ShareKeys.Count, Is.EqualTo(4), "setup");

        await env.Service.JoinWithShareKeyAsync(User03, "key1234");

        project = env.GetProject(Project03);

        Assert.That(project.UserRoles.ContainsKey(User03), Is.True, "User should have been added to project");
    }

    [Test]
    public async Task JoinWithShareKeyAsync_SpecificSharingAndRecipientPreviouslyJoined()
    {
        var env = new TestEnvironment();
        SFProjectSecret projectSecret = env.ProjectSecrets.Get(Project06);

        Assert.That(
            projectSecret.ShareKeys.Any(sk => sk.Key == "usedKey" && sk.RecipientUserId == User02),
            Is.True,
            "setup"
        );

        Assert.That(await env.Service.JoinWithShareKeyAsync(User02, "usedKey"), Is.EqualTo(Project06));
    }

    [Test]
    public async Task JoinWithShareKeyAsync_ShareDisabledAndKeyValid_UserJoined()
    {
        var env = new TestEnvironment();
        SFProject project = env.GetProject(Project03);
        SFProjectSecret projectSecret = env.ProjectSecrets.Get(Project03);

        Assert.That(project.UserRoles.ContainsKey(User03), Is.False, "setup");
        Assert.That(projectSecret.ShareKeys.Any(sk => sk.Key == "key1234"), Is.True, "setup");
        Assert.That(projectSecret.ShareKeys.Count, Is.EqualTo(4), "setup");

        await env.Service.SetRoleProjectPermissionsAsync(
            User01,
            Project03,
            SFProjectRole.CommunityChecker,
            permissions: []
        );
        await env.Service.JoinWithShareKeyAsync(User03, "key1234");

        project = env.GetProject(Project03);

        Assert.That(project.UserRoles.ContainsKey(User03), Is.True, "User should have been added to project");
    }

    [Test]
    public async Task JoinWithShareKeyAsync_PTUserHasPTPermissions()
    {
        // If a user is invited to a project, and goes to the invitation link, the user being added to the project
        // should have their PT permissions for text books and chapters.

        var env = new TestEnvironment();
        string project05PTId = "paratext_" + Project05;
        SFProject project = env.GetProject(Project05);
        SFProject resource = env.GetProject(Resource01);

        Assert.That(env.UserSecrets.Contains(User03), Is.True, "setup. PT user should have user secrets.");
        User user = env.GetUser(User03);
        Assert.That(user.ParatextId, Is.Not.Null, "setup. PT user should have a PT User ID.");

        string userRoleOnPTProject = SFProjectRole.Translator;
        Assert.That(
            userRoleOnPTProject,
            Is.Not.EqualTo(SFProjectRole.CommunityChecker),
            "setup. role should be different than community checker for purposes of part of what this test is testing."
        );
        string shareKeyCode = "key12345";
        ShareKey shareKeyForUserInvitation = env
            .ProjectSecrets.Get(project.Id)
            .ShareKeys.First((ShareKey shareKey) => shareKey.Key == shareKeyCode);
        Assert.That(
            shareKeyForUserInvitation.ProjectRole,
            Is.EqualTo(SFProjectRole.CommunityChecker),
            "setup. the user should be being invited as a community checker."
        );
        env.ParatextService.TryGetProjectRoleAsync(
                Arg.Any<UserSecret>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(Attempt.Success(userRoleOnPTProject)));
        string userDBLPermissionForResource = TextInfoPermission.Read;
        env.ParatextService.GetResourcePermissionAsync(Arg.Any<string>(), User03, Arg.Any<CancellationToken>())
            .Returns<Task<string>>(Task.FromResult(userDBLPermissionForResource));

        Assert.That(project.UserRoles.ContainsKey(User03), Is.False, "setup");
        Assert.That(project.Texts.First().Permissions.ContainsKey(User03), Is.False, "setup");
        Assert.That(project.Texts.First().Chapters.First().Permissions.ContainsKey(User03), Is.False, "setup");
        Assert.That(resource.UserRoles.ContainsKey(User03), Is.False, "setup");
        Assert.That(project.Texts.First().Permissions.ContainsKey(User03), Is.False, "setup");
        Assert.That(project.Texts.First().Chapters.First().Permissions.ContainsKey(User03), Is.False, "setup");

        var bookList = new List<int>() { 40, 41 };
        env.ParatextService.GetBookList(Arg.Any<UserSecret>(), Arg.Any<string>()).Returns(bookList);

        // PT will answer with these permissions.
        var ptBookPermissions = new Dictionary<string, string>()
        {
            { User03, TextInfoPermission.Read },
            { User01, TextInfoPermission.Read },
        };
        var ptChapterPermissions = new Dictionary<string, string>()
        {
            { User03, TextInfoPermission.Write },
            { User01, TextInfoPermission.Read },
        };
        var ptSourcePermissions = new Dictionary<string, string>()
        {
            { User03, userDBLPermissionForResource },
            { User01, TextInfoPermission.None },
        };
        const int bookValueToIndicateWholeResource = 0;
        const int chapterValueToIndicateWholeBook = 0;
        env.ParatextService.GetPermissionsAsync(
                Arg.Any<UserSecret>(),
                Arg.Is<SFProject>((SFProject project) => project.ParatextId == project05PTId),
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<int>(),
                chapterValueToIndicateWholeBook
            )
            .Returns(Task.FromResult(ptBookPermissions));
        env.ParatextService.GetPermissionsAsync(
                Arg.Any<UserSecret>(),
                Arg.Is<SFProject>((SFProject project) => project.ParatextId == project05PTId),
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<int>(),
                Arg.Is<int>((int arg) => arg > 0)
            )
            .Returns(Task.FromResult(ptChapterPermissions));
        env.ParatextService.GetPermissionsAsync(
                Arg.Any<UserSecret>(),
                Arg.Is<SFProject>((SFProject project) => project.ParatextId == Resource01PTId),
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                bookValueToIndicateWholeResource,
                chapterValueToIndicateWholeBook
            )
            .Returns(Task.FromResult(ptSourcePermissions));

        // SUT
        await env.Service.JoinWithShareKeyAsync(User03, shareKeyCode);

        project = env.GetProject(Project05);
        Assert.That(
            project.UserRoles.TryGetValue(User03, out string userRole),
            Is.True,
            "user should be added to project"
        );
        // This user was invited as a community checker (according to the share key). But their project role and
        // permissions will reflect what is set on the PT project. The user will have a translator role rather than
        // a community checker role.
        Assert.That(userRole, Is.EqualTo(userRoleOnPTProject));
        user = env.GetUser(User03);
        Assert.That(user.Sites[SiteId].Projects, Contains.Item(Project05));

        Assert.That(project.Texts.First().Permissions.ContainsKey(User03), Is.False);
        Assert.That(project.Texts.First().Chapters.First().Permissions[User03], Is.EqualTo(TextInfoPermission.Write));

        resource = env.GetProject(Resource01);
        Assert.That(
            resource.UserRoles.TryGetValue(User03, out string resourceUserRole),
            Is.True,
            "user should have been added to resource"
        );
        Assert.That(resourceUserRole, Is.EqualTo(SFProjectRole.PTObserver), "user role not set correctly on resource");
        Assert.That(user.Sites[SiteId].Projects, Contains.Item(Resource01), "user not added to resource correctly");
        // Book and chapter level read permissions are not written for resources
        Assert.That(resource.Texts.First().Permissions.ContainsKey(User03), Is.False);
        Assert.That(resource.Texts.First().Chapters.First().Permissions.ContainsKey(User03), Is.False);
    }

    [Test]
    public async Task JoinWithShareKeyAsync_NonPTUser()
    {
        var env = new TestEnvironment();
        SFProject project = env.GetProject(Project05);

        Assert.That(
            env.UserSecrets.Contains(User04),
            Is.False,
            "setup. Non-PT user is not expected to have user secrets."
        );
        User user = env.GetUser(User04);
        Assert.That(user.ParatextId, Is.Null, "setup. Non-PT user should not have a PT User ID.");

        Assert.That(project.UserRoles.ContainsKey(User04), Is.False, "setup");
        Assert.That(project.Texts.First().Permissions.ContainsKey(User04), Is.False, "setup");
        Assert.That(project.Texts.First().Chapters.First().Permissions.ContainsKey(User04), Is.False, "setup");

        // SUT
        await env.Service.JoinWithShareKeyAsync(User04, "key12345");

        project = env.GetProject(Project05);
        Assert.That(project.UserRoles.TryGetValue(User04, out string userRole), Is.True, "user was added to project");
        Assert.That(userRole, Is.EqualTo(SFProjectRole.CommunityChecker));
        user = env.GetUser(User04);
        Assert.That(user.Sites[SiteId].Projects, Contains.Item(Project05));

        Assert.That(
            project.Texts.First().Permissions.ContainsKey(User04),
            Is.False,
            "no permissions should have been specified for user"
        );
        Assert.That(
            project.Texts.First().Chapters.First().Permissions.ContainsKey(User04),
            Is.False,
            "no permissions should have been specified for user"
        );

        // The get permission methods shouldn't have even been called.
        await env
            .ParatextService.DidNotReceiveWithAnyArgs()
            .GetPermissionsAsync(
                Arg.Any<UserSecret>(),
                Arg.Any<SFProject>(),
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<int>(),
                Arg.Any<int>()
            );
        await env
            .ParatextService.DidNotReceiveWithAnyArgs()
            .GetResourcePermissionAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task JoinWithShareKeyAsync_PTUserButNotOfThisProjectAndCannotReadResource()
    {
        // The user joining the project _is_ a PT user, but they do not have a PT role on this particular project.
        // Further, they do not have permission to read the DBL resource.

        var env = new TestEnvironment();
        string project05PTId = "paratext_" + Project05;
        SFProject project = env.GetProject(Project05);
        SFProject resource = env.GetProject(Resource01);

        Assert.That(
            env.UserSecrets.Contains(User03),
            Is.True,
            "setup. This is a PT user and is expected to have user secrets."
        );
        User user = env.GetUser(User03);
        Assert.That(user.ParatextId, Is.Not.Null, "setup. PT user should have a PT User ID.");

        Assert.That(
            project.UserRoles.ContainsKey(User03),
            Is.False,
            "setup. User should not already be on the project."
        );
        Assert.That(
            project.Texts.First().Permissions.ContainsKey(User03),
            Is.False,
            "setup. User should not already have permissions on the project."
        );
        Assert.That(project.Texts.First().Chapters.First().Permissions.ContainsKey(User03), Is.False, "setup");
        Assert.That(
            resource.UserRoles.ContainsKey(User03),
            Is.False,
            "setup. User should not already be on the project."
        );
        Assert.That(
            resource.Texts.First().Permissions.ContainsKey(User03),
            Is.False,
            "setup. User should not have permissions."
        );
        Assert.That(resource.Texts.First().Chapters.First().Permissions.ContainsKey(User03), Is.False, "setup");

        // If the user is not a member of the paratext project, then
        // "GET https://registry-dev.paratext.org/api8/projects/PT_PROJECT_ID/members" will return a 404 Not Found,
        // and in ParatextService.CallApiAsync() there originates a System.Net.Http.HttpRequestException or perhaps
        // EdjCase.JsonRpc.Common.RpcException. Our test should not end up doing down a path that causes this
        // exception.
        env.ParatextService.GetParatextUsersAsync(
                Arg.Is<UserSecret>((UserSecret userSecret) => userSecret.Id == User03),
                Arg.Is((SFProject project) => project.ParatextId == project05PTId),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromException<IReadOnlyList<ParatextProjectUser>>(new HttpRequestException()));

        string userRoleOnPTProject = null;
        env.ParatextService.TryGetProjectRoleAsync(
                Arg.Any<UserSecret>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(Attempt.Failure(userRoleOnPTProject)));
        string userDBLPermissionForResource = TextInfoPermission.None;
        env.ParatextService.GetResourcePermissionAsync(Arg.Any<string>(), User03, Arg.Any<CancellationToken>())
            .Returns<Task<string>>(Task.FromResult(userDBLPermissionForResource));

        env.ParatextService.GetBookList(Arg.Any<UserSecret>(), Arg.Any<string>())
            .Returns(x => throw new Exception("Probably can not do this."));

        // PT could answer with these permissions.
        var ptBookPermissions = new Dictionary<string, string>()
        {
            { User02, TextInfoPermission.Read },
            { User01, TextInfoPermission.Read },
        };
        var ptChapterPermissions = new Dictionary<string, string>()
        {
            { User02, TextInfoPermission.Write },
            { User01, TextInfoPermission.Read },
        };
        var ptSourcePermissions = new Dictionary<string, string>()
        {
            { User02, TextInfoPermission.Read },
            { User01, TextInfoPermission.Read },
        };
        const int bookValueToIndicateWholeResource = 0;
        const int chapterValueToIndicateWholeBook = 0;
        env.ParatextService.GetPermissionsAsync(
                Arg.Any<UserSecret>(),
                Arg.Is<SFProject>((SFProject project) => project.ParatextId == project05PTId),
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<int>(),
                chapterValueToIndicateWholeBook
            )
            .Returns(Task.FromResult(ptBookPermissions));
        env.ParatextService.GetPermissionsAsync(
                Arg.Any<UserSecret>(),
                Arg.Is<SFProject>((SFProject project) => project.ParatextId == project05PTId),
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<int>(),
                Arg.Is<int>((int arg) => arg > 0)
            )
            .Returns(Task.FromResult(ptChapterPermissions));
        env.ParatextService.GetPermissionsAsync(
                Arg.Any<UserSecret>(),
                Arg.Is<SFProject>((SFProject project) => project.ParatextId == Resource01PTId),
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                bookValueToIndicateWholeResource,
                chapterValueToIndicateWholeBook
            )
            .Returns(Task.FromResult(ptSourcePermissions));

        // SUT
        await env.Service.JoinWithShareKeyAsync(User03, "key12345");

        project = env.GetProject(Project05);
        Assert.That(
            project.UserRoles.TryGetValue(User03, out string userRole),
            Is.True,
            "user should have been added to project"
        );
        Assert.That(userRole, Is.EqualTo(SFProjectRole.CommunityChecker));
        user = env.GetUser(User03);
        Assert.That(user.Sites[SiteId].Projects, Contains.Item(Project05), "user not added to project correctly");

        Assert.That(
            project.Texts.First().Permissions.ContainsKey(User03),
            Is.False,
            "no project permissions should have been specified for user"
        );
        Assert.That(
            project.Texts.First().Chapters.First().Permissions.ContainsKey(User03),
            Is.False,
            "no project permissions should have been specified for user"
        );

        // User03 is not added to the target or source, nor do they have any permissions listed in the source.
        resource = env.GetProject(Resource01);
        Assert.That(
            resource.UserRoles.ContainsKey(User03),
            Is.False,
            "user should not have been added to resource project"
        );
        Assert.That(
            resource.Texts.First().Permissions.ContainsKey(User03),
            Is.False,
            "user should not have permissions to resource"
        );
        Assert.That(
            resource.Texts.First().Chapters.First().Permissions.ContainsKey(User03),
            Is.False,
            "user should not have permissions to resource"
        );
        Assert.That(user.Sites[SiteId].Projects, Does.Not.Contain(Resource01), "user should not have been added to");

        // With the current implementation, both ParatextService.GetPermissionsAsync(for the source resource) and
        // ParatextService.GetPermissionsAsync(for the target project) should be called never. In a future change to
        // the SUT, it's okay if it is called, as long as the permissions don't get applied. But for now, not
        // getting called is a helpful indication of expected operation.
        // The mocks above regarding env.ParatextService.GetPermissionsAsync(for the target project) are left in
        // place in case they begin to be used.
        await env
            .ParatextService.DidNotReceive()
            .GetPermissionsAsync(
                Arg.Any<UserSecret>(),
                Arg.Is<SFProject>((SFProject sfProject) => sfProject.Id == Project05),
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<int>(),
                Arg.Any<int>()
            );
        await env
            .ParatextService.DidNotReceive()
            .GetPermissionsAsync(
                Arg.Any<UserSecret>(),
                Arg.Is<SFProject>((SFProject sfProject) => sfProject.Id == Resource01),
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<int>(),
                Arg.Any<int>()
            );

        // We may not be able to query a book list for the target project without the user having a PT project role,
        // or of the DBL resource, without the user having read permission.
        env.ParatextService.DidNotReceive().GetBookList(Arg.Any<UserSecret>(), project05PTId);
        env.ParatextService.DidNotReceive().GetBookList(Arg.Any<UserSecret>(), Resource01PTId);
    }

    [Test]
    public async Task JoinWithShareKeyAsync_PTUserButNotOfThisProjectYetReadsResource()
    {
        // The user joining the project _is_ a PT user, but they do not have a PT role on this particular project.
        // Though they do have permission to read the DBL resource.

        var env = new TestEnvironment();
        string project05PTId = "paratext_" + Project05;
        SFProject project = env.GetProject(Project05);
        SFProject resource = env.GetProject(Resource01);

        Assert.That(
            env.UserSecrets.Contains(User03),
            Is.True,
            "setup. This is a PT user and is expected to have user secrets."
        );
        User user = env.GetUser(User03);
        Assert.That(user.ParatextId, Is.Not.Null, "setup. PT user should have a PT User ID.");

        Assert.That(
            project.UserRoles.ContainsKey(User03),
            Is.False,
            "setup. User should not already be on the project."
        );
        Assert.That(
            project.Texts.First().Permissions.ContainsKey(User03),
            Is.False,
            "setup. User should not already have permissions on the project."
        );
        Assert.That(project.Texts.First().Chapters.First().Permissions.ContainsKey(User03), Is.False, "setup");
        Assert.That(
            resource.UserRoles.ContainsKey(User03),
            Is.False,
            "setup. User should not already be on the project, for purposes of testing that they are later."
        );
        Assert.That(
            resource.Texts.First().Permissions.ContainsKey(User03),
            Is.False,
            "setup. User should not already have permissions."
        );
        Assert.That(resource.Texts.First().Chapters.First().Permissions.ContainsKey(User03), Is.False, "setup");

        env.ParatextService.GetParatextUsersAsync(
                Arg.Is<UserSecret>((UserSecret userSecret) => userSecret.Id == User03),
                Arg.Is((SFProject project) => project.ParatextId == project05PTId),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromException<IReadOnlyList<ParatextProjectUser>>(new HttpRequestException()));

        string userRoleOnPTProject = null;
        env.ParatextService.TryGetProjectRoleAsync(
                Arg.Any<UserSecret>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(Attempt.Failure(userRoleOnPTProject)));
        string userDBLPermissionForResource = TextInfoPermission.Read;
        env.ParatextService.GetResourcePermissionAsync(Arg.Any<string>(), User03, Arg.Any<CancellationToken>())
            .Returns<Task<string>>(Task.FromResult(userDBLPermissionForResource));

        var bookList = new List<int>() { 40, 41 };
        env.ParatextService.GetBookList(Arg.Any<UserSecret>(), Arg.Any<string>()).Returns(bookList);

        // PT could answer with these permissions.
        var ptBookPermissions = new Dictionary<string, string>()
        {
            { User02, TextInfoPermission.Read },
            { User01, TextInfoPermission.Read },
        };
        var ptChapterPermissions = new Dictionary<string, string>()
        {
            { User02, TextInfoPermission.Write },
            { User01, TextInfoPermission.Read },
        };
        var ptSourcePermissions = new Dictionary<string, string>()
        {
            { User03, userDBLPermissionForResource },
            { User02, TextInfoPermission.Read },
            { User01, TextInfoPermission.Read },
        };
        const int bookValueToIndicateWholeResource = 0;
        const int chapterValueToIndicateWholeBook = 0;
        env.ParatextService.GetPermissionsAsync(
                Arg.Any<UserSecret>(),
                Arg.Is<SFProject>((SFProject project) => project.ParatextId == project05PTId),
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<int>(),
                chapterValueToIndicateWholeBook
            )
            .Returns(Task.FromResult(ptBookPermissions));
        env.ParatextService.GetPermissionsAsync(
                Arg.Any<UserSecret>(),
                Arg.Is<SFProject>((SFProject project) => project.ParatextId == project05PTId),
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<int>(),
                Arg.Is<int>((int arg) => arg > 0)
            )
            .Returns(Task.FromResult(ptChapterPermissions));
        env.ParatextService.GetPermissionsAsync(
                Arg.Any<UserSecret>(),
                Arg.Is<SFProject>((SFProject project) => project.ParatextId == Resource01PTId),
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                bookValueToIndicateWholeResource,
                chapterValueToIndicateWholeBook
            )
            .Returns(Task.FromResult(ptSourcePermissions));

        // SUT
        await env.Service.JoinWithShareKeyAsync(User03, "key12345");

        project = env.GetProject(Project05);
        Assert.That(
            project.UserRoles.TryGetValue(User03, out string userRole),
            Is.True,
            "user should have been added to project"
        );
        Assert.That(userRole, Is.EqualTo(SFProjectRole.CommunityChecker));
        user = env.GetUser(User03);
        Assert.That(user.Sites[SiteId].Projects, Contains.Item(Project05), "user not added to project correctly");

        Assert.That(
            project.Texts.First().Permissions.ContainsKey(User03),
            Is.False,
            "no project permissions should have been specified for user"
        );
        Assert.That(
            project.Texts.First().Chapters.First().Permissions.ContainsKey(User03),
            Is.False,
            "no project permissions should have been specified for user"
        );

        // User03 is not on project project05PTId, but they have access to the source resource. So
        // UpdatePermissionsAsync() should be inquiring about this and setting permissions as appropriate.
        await env
            .ParatextService.Received()
            .GetResourcePermissionAsync(Resource01PTId, User03, Arg.Any<CancellationToken>());
        resource = env.GetProject(Resource01);
        // Book and chapter level read permissions are not written for resources
        Assert.That(resource.Texts.First().Permissions.ContainsKey(User03), Is.False);
        Assert.That(resource.Texts.First().Chapters.First().Permissions.ContainsKey(User03), Is.False);
        Assert.That(
            resource.UserRoles.TryGetValue(User03, out string resourceUserRole),
            Is.True,
            "user should have been added to resource"
        );
        Assert.That(resourceUserRole, Is.EqualTo(SFProjectRole.PTObserver), "user role not set correctly on resource");
        Assert.That(user.Sites[SiteId].Projects, Contains.Item(Resource01), "user not added to resource correctly");

        // With the current implementation, ParatextService.GetPermissionsAsync(for the source resource) should be
        // called once, but ParatextService.GetPermissionsAsync(for the target project) should be called never. In
        // a future change to the SUT, it's okay if it is called for the target project, as long as the permissions
        // don't get applied. But for now, not getting called is a helpful indication of expected operation.
        // The mocks above regarding env.ParatextService.GetPermissionsAsync(for the target project) are left in
        // place in case they begin to be used.
        await env
            .ParatextService.DidNotReceive()
            .GetPermissionsAsync(
                Arg.Any<UserSecret>(),
                Arg.Is<SFProject>((SFProject sfProject) => sfProject.Id == Project05),
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<int>(),
                Arg.Any<int>()
            );
        await env
            .ParatextService.Received(1)
            .GetPermissionsAsync(
                Arg.Any<UserSecret>(),
                Arg.Is<SFProject>((SFProject sfProject) => sfProject.Id == Resource01),
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<int>(),
                Arg.Any<int>()
            );

        // We may not be able to query a book list for the target project without the user having a PT project role.
        env.ParatextService.DidNotReceive().GetBookList(Arg.Any<UserSecret>(), project05PTId);
        env.ParatextService.Received(1).GetBookList(Arg.Any<UserSecret>(), Resource01PTId);
    }

    [Test]
    public async Task JoinWithShareKeyAsync_ObserverInvitedToProject_AddedToProject()
    {
        var env = new TestEnvironment();
        SFProject project = env.GetProject(Project04);
        Assert.That(project.UserRoles.ContainsKey(User03), Is.False, "setup");

        await Assert.DoesNotThrowAsync(() => env.Service.JoinWithShareKeyAsync(User03, "linksharing04"));
        project = env.GetProject(Project04);
        Assert.That(project.UserRoles.ContainsKey(User03), Is.True, "user should be added to project");
    }

    [Test]
    public async Task IsAlreadyInvitedAsync_BadInput_False()
    {
        var env = new TestEnvironment();

        Assert.That(await env.Service.IsAlreadyInvitedAsync(User01, Project03, null), Is.False);

        Assert.That(await env.Service.IsAlreadyInvitedAsync(User01, Project03, ""), Is.False);

        Assert.That(await env.Service.IsAlreadyInvitedAsync(User01, Project03, "junk"), Is.False);

        Assert.That(await env.Service.IsAlreadyInvitedAsync(User02, Project02, "nothing"), Is.False);
    }

    [Test]
    public async Task IsAlreadyInvitedAsync_IsInvited_True()
    {
        var env = new TestEnvironment();

        Assert.That(await env.Service.IsAlreadyInvitedAsync(User01, Project03, "bob@example.com"), Is.True);
    }

    [Test]
    public async Task IsAlreadyInvitedAsync_NotInvitedButOnProject_False()
    {
        var env = new TestEnvironment();
        Assert.That(
            env.GetProject(Project03).UserRoles.GetValueOrDefault(User01, null),
            Is.EqualTo(SFProjectRole.Administrator)
        );
        Assert.That(await env.Service.IsAlreadyInvitedAsync(User01, Project03, "user01@example.com"), Is.False);
        Assert.That(
            env.GetProject(Project02).UserRoles.GetValueOrDefault(User04, null),
            Is.EqualTo(SFProjectRole.CommunityChecker)
        );
        Assert.That(await env.Service.IsAlreadyInvitedAsync(User04, Project02, "user01@example.com"), Is.False);
    }

    [Test]
    public async Task IsAlreadyInvitedAsync_NotInvitedOrOnProject_False()
    {
        var env = new TestEnvironment();

        Assert.That(await env.Service.IsAlreadyInvitedAsync(User01, Project03, "unheardof@example.com"), Is.False);
        Assert.That(await env.Service.IsAlreadyInvitedAsync(User04, Project02, "nobody@example.com"), Is.False);
    }

    [Test]
    public async Task IsAlreadyInvitedAsync_CheckingDisabledButCheckingSharingEnabled_Forbidden()
    {
        var env = new TestEnvironment();
        Assert.That(env.GetProject(Project06).CheckingConfig.CheckingEnabled, Is.False);
        Assert.That(
            env.GetProject(Project06).UserRoles.GetValueOrDefault(User01, null),
            Is.EqualTo(SFProjectRole.CommunityChecker)
        );

        await Assert.ThrowsAsync<ForbiddenException>(() =>
            env.Service.IsAlreadyInvitedAsync(User01, Project06, "user@example.com")
        );
    }

    [Test]
    public async Task IsAlreadyInvitedAsync_CheckingSharingDisabledTranslateSharingEnabled_False()
    {
        var env = new TestEnvironment();
        Assert.That(await env.Service.IsAlreadyInvitedAsync(User01, Project04, "user@example.com"), Is.False);
    }

    [Test]
    public async Task IsAlreadyInvitedAsync_InvitingUserNotOnProject_Forbidden()
    {
        var env = new TestEnvironment();
        Assert.That(env.GetProject(Project02).CheckingConfig.CheckingEnabled, Is.True);
        Assert.That(env.GetProject(Project02).UserRoles.GetValueOrDefault(User01, null), Is.Null);

        await Assert.ThrowsAsync<ForbiddenException>(() =>
            env.Service.IsAlreadyInvitedAsync(User01, Project02, "user@example.com")
        );
    }

    [Test]
    public async Task InvitedUsers_Reports()
    {
        var env = new TestEnvironment();
        // Project with no outstanding invitations
        Assert.That((await env.Service.InvitedUsersAsync(User01, Project01)).Count, Is.EqualTo(0));

        // Project with one specific shareKey and one link sharing shareKey record
        IReadOnlyList<InviteeStatus> invitees = await env.Service.InvitedUsersAsync(User02, Project02);
        Assert.That(invitees.Count, Is.EqualTo(1));
        Assert.That(invitees.Select(i => i.Email), Is.EquivalentTo(new string[] { "user03@example.com" }));

        // Project with several outstanding invitations
        invitees = await env.Service.InvitedUsersAsync(User01, Project03);
        Assert.That(invitees.Count, Is.EqualTo(4));
        string[] expectedEmailList =
        [
            "bob@example.com",
            "expired@example.com",
            "user03@example.com",
            "bill@example.com",
        ];
        Assert.That(invitees.Select(i => i.Email), Is.EquivalentTo(expectedEmailList));
    }

    [Test]
    public async Task InvitedUsers_SystemAdmin_NoSpecialAccess()
    {
        var env = new TestEnvironment();

        // User04 is a system admin, but not a project-admin or even a user on Project03
        Assert.That(env.GetProject(Project03).UserRoles.ContainsKey(User04), Is.False, "test setup");
        Assert.That(env.GetUser(User04).Roles.First(), Is.EqualTo(SystemRole.SystemAdmin), "test setup");

        await Assert.ThrowsAsync<ForbiddenException>(
            () => (env.Service.InvitedUsersAsync(User04, Project03)),
            "should have been forbidden"
        );
    }

    [Test]
    public async Task InvitedUsers_NonProjectAdmin_Forbidden()
    {
        var env = new TestEnvironment();
        // User02 is not an admin on Project01
        Assert.That(
            env.GetProject(Project01).UserRoles[User02],
            Is.Not.EqualTo(SFProjectRole.Administrator),
            "test setup"
        );
        Assert.That(env.GetUser(User02).Roles.First(), Is.Not.EqualTo(SystemRole.SystemAdmin), "test setup");
        await Assert.ThrowsAsync<ForbiddenException>(
            () => env.Service.InvitedUsersAsync(User02, Project01),
            "should have been forbidden"
        );
    }

    [Test]
    public async Task InvitedUsers_BadProject_Error()
    {
        var env = new TestEnvironment();

        await Assert.ThrowsAsync<DataNotFoundException>(() => env.Service.InvitedUsersAsync(User02, "bad-project-id"));
    }

    [Test]
    public async Task InvitedUsers_BadUser_Forbidden()
    {
        var env = new TestEnvironment();

        await Assert.ThrowsAsync<ForbiddenException>(() => env.Service.InvitedUsersAsync("bad-user-id", Project01));
    }

    [Test]
    public async Task RemoveUser_RemoveAnyShareKeys()
    {
        var env = new TestEnvironment();
        string requestingUser = User07;
        string userToRemove = User02;
        string projectId = Project06;

        Assert.That(
            env.ProjectSecrets.Get(projectId).ShareKeys.Any(sk => sk.RecipientUserId == userToRemove),
            Is.True,
            "setup"
        );

        await env.Service.RemoveUserAsync(requestingUser, projectId, userToRemove);

        Assert.That(
            env.ProjectSecrets.Get(projectId).ShareKeys.Any(sk => sk.RecipientUserId == userToRemove),
            Is.False
        );
    }

    [Test]
    public async Task RemoveUser_RemovesUsersWithMissingProjectUserConfig()
    {
        var env = new TestEnvironment();
        string requestingUser = User07;
        string userToRemove = User02;
        string projectId = Project06;
        string projectUserConfigId = SFProjectUserConfig.GetDocId(projectId, userToRemove);
        Assert.IsTrue(env.GetProject(projectId).UserRoles.ContainsKey(userToRemove));

        // Delete the project user config
        long deleted = await env
            .RealtimeService.GetRepository<SFProjectUserConfig>()
            .DeleteAllAsync(p => p.Id == projectUserConfigId);
        Assert.AreEqual(1, deleted);

        // SUT
        await env.Service.RemoveUserAsync(requestingUser, projectId, userToRemove);
        Assert.IsFalse(env.GetProject(projectId).UserRoles.ContainsKey(userToRemove));
    }

    [Test]
    public async Task UninviteUser_BadProject_Error()
    {
        var env = new TestEnvironment();
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.UninviteUserAsync(User02, "nonexistent-project", "some@email.com")
        );
    }

    [Test]
    public async Task UninviteUser_NonProjectAdmin_Error()
    {
        var env = new TestEnvironment();
        // User02 is not an admin on Project01
        Assert.That(
            env.GetProject(Project01).UserRoles[User02],
            Is.Not.EqualTo(SFProjectRole.Administrator),
            "test setup"
        );
        await Assert.ThrowsAsync<ForbiddenException>(
            () => env.Service.UninviteUserAsync(User02, Project01, "some@email.com"),
            "should have been forbidden"
        );
    }

    [Test]
    public async Task UninviteUser_BadEmail_Ignored()
    {
        var env = new TestEnvironment();
        var initialInvitationCount = 4;
        Assert.That(
            (await env.ProjectSecrets.GetAsync(Project03)).ShareKeys.Count,
            Is.EqualTo(initialInvitationCount),
            "test setup"
        );

        await env.Service.UninviteUserAsync(User01, Project03, "unknown@email.com");
        Assert.That(
            (await env.ProjectSecrets.GetAsync(Project03)).ShareKeys.Count,
            Is.EqualTo(initialInvitationCount),
            "should not have changed"
        );
    }

    [Test]
    public async Task UninviteUser_RemovesInvitation()
    {
        var env = new TestEnvironment();
        var initialInvitationCount = 4;
        Assert.That(
            (await env.ProjectSecrets.GetAsync(Project03)).ShareKeys.Count,
            Is.EqualTo(initialInvitationCount),
            "test setup"
        );
        Assert.That(
            (await env.ProjectSecrets.GetAsync(Project03)).ShareKeys.Any(sk => sk.Email == "bob@example.com"),
            Is.True,
            "test setup"
        );
        Assert.That(
            (await env.ProjectSecrets.GetAsync(Project03)).ShareKeys.Count,
            Is.EqualTo(initialInvitationCount),
            "test setup"
        );

        await env.Service.UninviteUserAsync(User01, Project03, "bob@example.com");
        Assert.That(
            (await env.ProjectSecrets.GetAsync(Project03)).ShareKeys.Count,
            Is.EqualTo(initialInvitationCount - 1),
            "unexpected number of outstanding invitations"
        );
        Assert.That(
            (await env.ProjectSecrets.GetAsync(Project03)).ShareKeys.Any(sk => sk.Email == "bob@example.com"),
            Is.False,
            "should not still have uninvited email address"
        );
    }

    [Test]
    public async Task UninviteUser_SystemAdmin_NoSpecialAccess()
    {
        var env = new TestEnvironment();
        // User04 is a system admin, but not a project-admin or even a user on Project03
        Assert.That(env.GetProject(Project03).UserRoles.ContainsKey(User04), Is.False, "test setup");
        Assert.That(env.GetUser(User04).Roles.First(), Is.EqualTo(SystemRole.SystemAdmin), "test setup");

        await Assert.ThrowsAsync<ForbiddenException>(
            () => env.Service.UninviteUserAsync(User04, Project03, "bob@example.com"),
            "should have been forbidden"
        );
    }

    [Test]
    public async Task AddUserAsync_AddsRoleAndIdToParatextUsers()
    {
        var env = new TestEnvironment();
        SFProject project = env.GetProject(Project02);

        Assert.That(project.UserRoles.ContainsKey(User01), Is.False, "setup");
        Assert.That(project.ParatextUsers.Exists(u => u.Username == "User 01"), Is.True, "setup");
        Assert.That(project.ParatextUsers.Exists(u => u.SFUserId == User01), Is.False, "setup");
        env.ParatextService.TryGetProjectRoleAsync(
                Arg.Any<UserSecret>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(Attempt.Success(SFProjectRole.Administrator)));

        await env.Service.AddUserAsync(User01, Project02, null);
        project = env.GetProject(Project02);

        Assert.That(project.UserRoles.ContainsKey(User01), Is.True, "User should have been added to project");
        Assert.That(
            project.ParatextUsers.Exists(u =>
                u.SFUserId == User01 && u.Username == "User 01" && u.Role == SFProjectRole.Administrator
            ),
            Is.True
        );
    }

    [Test]
    public async Task AddUserAsync_DoesNotAddExistingUser()
    {
        var env = new TestEnvironment();
        SFProject project = env.GetProject(Project02);
        User user = env.GetUser(User05);

        Assert.That(project.UserRoles.ContainsKey(User05), Is.False, "setup");
        Assert.That(project.ParatextUsers.Count, Is.EqualTo(3), "setup");
        Assert.That(project.ParatextUsers.Exists(u => u.Username == "User 05"), Is.True, "setup");
        Assert.That(user.Sites[SiteId].Projects.Count, Is.EqualTo(2), "setup");
        env.ParatextService.TryGetProjectRoleAsync(
                Arg.Any<UserSecret>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(Attempt.Success(SFProjectRole.Translator)));

        await env.Service.AddUserAsync(User05, Project02, null);
        project = env.GetProject(Project02);
        user = env.GetUser(User05);

        Assert.That(project.UserRoles.ContainsKey(User05), Is.True, "User should have been added to project");
        Assert.That(project.ParatextUsers.Count, Is.EqualTo(3), "No new ParatextUser should have been added");
        Assert.That(user.Sites[SiteId].Projects.Count, Is.EqualTo(2), "No new project should have been added");
    }

    [Test]
    public async Task AddUserAsync_ShareKeyExists_AddsUserAndRemovesKey()
    {
        var env = new TestEnvironment();
        SFProject project = env.GetProject(Project03);
        SFProjectSecret projectSecret = env.ProjectSecrets.Get(Project03);

        Assert.That(project.UserRoles.ContainsKey(User03), Is.False, "setup");
        Assert.That(projectSecret.ShareKeys.Any(sk => sk.Key == "key1234"), Is.True, "setup");
        env.ParatextService.TryGetProjectRoleAsync(
                Arg.Any<UserSecret>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(Attempt.Success(SFProjectRole.Translator)));

        await env.Service.AddUserAsync(User03, Project03, null);
        project = env.GetProject(Project03);

        Assert.That(project.UserRoles.ContainsKey(User03), Is.True, "User should have been added to project");
        Assert.That(project.ParatextUsers.Exists(u => u.SFUserId == User03 && u.Username == "User 03"), Is.True);
    }

    [Test]
    public async Task AddUserAsync_SourceProjectUnavailable_SkipProject()
    {
        var env = new TestEnvironment();
        env.ParatextService.TryGetProjectRoleAsync(Arg.Any<UserSecret>(), Arg.Any<string>(), CancellationToken.None)
            .Returns(Task.FromResult(Attempt.Success(SFProjectRole.Translator)));
        await Assert.DoesNotThrowAsync(() => env.Service.AddUserAsync(User03, Project04, SFProjectRole.Translator));
        var project = env.GetProject(Project04);
        Assert.That(project.UserRoles[User03], Is.EqualTo(SFProjectRole.Translator));
        Assert.That(project.ParatextUsers.Exists(u => u.SFUserId == User03 && u.Username == "User 03"), Is.True);
    }

    [Test]
    public async Task AddUserAsync_AlreadyExists()
    {
        var env = new TestEnvironment();
        env.ParatextService.TryGetProjectRoleAsync(
                Arg.Any<UserSecret>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(Attempt.Success(SFProjectRole.Translator)));
        SFProject existingSfProject = env.GetProject(Project01);
        Assert.IsTrue(existingSfProject.UserRoles.ContainsKey(User01));

        // SUT
        await env.Service.AddUserAsync(User01, Project01, projectRole: null);

        existingSfProject = env.GetProject(Project01);
        Assert.IsTrue(existingSfProject.UserRoles.ContainsKey(User01));
    }

    [Test]
    public async Task AddUserAsync_PTUserHasPTPermissions()
    {
        // If a user connects to an existing project from the Connect Project page, project text permissions should
        // be updated, so that the connecting user has permissions set that are from PT.

        var env = new TestEnvironment();
        string project05PTId = "paratext_" + Project05;
        SFProject project = env.GetProject(Project05);
        SFProject resource = env.GetProject(Resource01);

        Assert.That(env.UserSecrets.Contains(User03), Is.True, "setup. PT user should have user secrets.");
        User user = env.GetUser(User03);
        Assert.That(user.ParatextId, Is.Not.Null, "setup. PT user should have a PT User ID.");

        Assert.That(
            project.UserRoles.ContainsKey(User03),
            Is.False,
            "setup. User should not already be on the project."
        );
        Assert.That(
            project.Texts.First().Permissions.ContainsKey(User03),
            Is.False,
            "setup. User should not already have permissions on the project."
        );
        Assert.That(project.Texts.First().Chapters.First().Permissions.ContainsKey(User03), Is.False, "setup");
        Assert.That(
            resource.UserRoles.ContainsKey(User03),
            Is.False,
            "setup. User should not already be on the project, for purposes of testing that they are later."
        );
        Assert.That(
            resource.Texts.First().Permissions.ContainsKey(User03),
            Is.False,
            "setup. User should not already have permissions."
        );
        Assert.That(resource.Texts.First().Chapters.First().Permissions.ContainsKey(User03), Is.False, "setup");

        string userRoleOnPTProject = SFProjectRole.Translator;
        env.ParatextService.TryGetProjectRoleAsync(
                Arg.Any<UserSecret>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(Attempt.Success(userRoleOnPTProject)));
        string userDBLPermissionForResource = TextInfoPermission.Read;
        env.ParatextService.GetResourcePermissionAsync(Arg.Any<string>(), User03, Arg.Any<CancellationToken>())
            .Returns<Task<string>>(Task.FromResult(userDBLPermissionForResource));

        var bookList = new List<int>() { 40, 41 };
        env.ParatextService.GetBookList(Arg.Any<UserSecret>(), Arg.Any<string>()).Returns(bookList);

        // PT will answer with these permissions.
        var ptBookPermissions = new Dictionary<string, string>()
        {
            { User03, TextInfoPermission.Read },
            { User01, TextInfoPermission.Read },
        };
        var ptChapterPermissions = new Dictionary<string, string>()
        {
            { User03, TextInfoPermission.Write },
            { User01, TextInfoPermission.Read },
        };
        var ptSourcePermissions = new Dictionary<string, string>()
        {
            { User03, TextInfoPermission.Read },
            { User01, TextInfoPermission.None },
        };
        const int bookValueToIndicateWholeResource = 0;
        const int chapterValueToIndicateWholeBook = 0;
        env.ParatextService.GetPermissionsAsync(
                Arg.Any<UserSecret>(),
                Arg.Is<SFProject>((SFProject project) => project.ParatextId == project05PTId),
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<int>(),
                chapterValueToIndicateWholeBook
            )
            .Returns(Task.FromResult(ptBookPermissions));
        env.ParatextService.GetPermissionsAsync(
                Arg.Any<UserSecret>(),
                Arg.Is<SFProject>((SFProject project) => project.ParatextId == project05PTId),
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<int>(),
                Arg.Is<int>((int arg) => arg > 0)
            )
            .Returns(Task.FromResult(ptChapterPermissions));
        env.ParatextService.GetPermissionsAsync(
                Arg.Any<UserSecret>(),
                Arg.Is<SFProject>((SFProject project) => project.ParatextId == Resource01PTId),
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                bookValueToIndicateWholeResource,
                chapterValueToIndicateWholeBook
            )
            .Returns(Task.FromResult(ptSourcePermissions));

        string projectRoleSpecifiedFromConnectProjectPage = null;

        // SUT
        await env.Service.AddUserAsync(User03, Project05, projectRoleSpecifiedFromConnectProjectPage);

        project = env.GetProject(Project05);
        Assert.That(
            project.UserRoles.TryGetValue(User03, out string userRole),
            Is.True,
            "user should be added to project"
        );
        Assert.That(userRole, Is.EqualTo(userRoleOnPTProject));
        user = env.GetUser(User03);
        Assert.That(user.Sites[SiteId].Projects, Contains.Item(Project05));

        Assert.That(project.Texts.First().Permissions.ContainsKey(User03), Is.False);
        Assert.That(project.Texts.First().Chapters.First().Permissions[User03], Is.EqualTo(TextInfoPermission.Write));

        resource = env.GetProject(Resource01);
        // Book and chapter level read permissions are not written for resources
        Assert.That(resource.Texts.First().Permissions.ContainsKey(User03), Is.False);
        Assert.That(resource.Texts.First().Chapters.First().Permissions.ContainsKey(User03), Is.False);
        Assert.That(
            resource.UserRoles.TryGetValue(User03, out string resourceUserRole),
            Is.True,
            "user should have been added to resource"
        );
        Assert.That(resourceUserRole, Is.EqualTo(SFProjectRole.PTObserver), "user role not set correctly on resource");
        Assert.That(user.Sites[SiteId].Projects, Contains.Item(Resource01), "user not added to resource correctly");
    }

    [Test]
    public async Task AddUserAsync_HasSourceProjectRole_AddedToSourceProject()
    {
        var env = new TestEnvironment();
        SFProject project03 = env.GetProject(Project03);
        SFProject source = env.GetProject(SourceOnly);
        Assert.That(project03.UserRoles.ContainsKey(User03), Is.False, "setup");
        Assert.That(source.UserRoles.ContainsKey(User03), Is.False, "setup");
        User user = env.GetUser(User03);
        Assert.That(user.Sites[SiteId].Projects, Is.EquivalentTo(new[] { Project01 }));
        env.ParatextService.TryGetProjectRoleAsync(Arg.Any<UserSecret>(), Arg.Any<string>(), CancellationToken.None)
            .Returns(Task.FromResult(Attempt.Success(SFProjectRole.Translator)));

        await env.Service.AddUserAsync(User03, Project03, SFProjectRole.Translator);
        project03 = env.GetProject(Project03);
        source = env.GetProject(SourceOnly);
        Assert.That(project03.UserRoles.ContainsKey(User03), Is.True);
        Assert.That(project03.ParatextUsers.Exists(u => u.SFUserId == User03 && u.Username == "User 03"), Is.True);
        Assert.That(source.UserRoles.ContainsKey(User03), Is.True);
        user = env.GetUser(User03);
        Assert.That(user.Sites[SiteId].Projects, Is.EquivalentTo(new[] { Project01, Project03, SourceOnly }));
    }

    [Test]
    public async Task AddUserAsync_HasDraftingAndTrainingProjectRole_AddedToDraftingProject()
    {
        var env = new TestEnvironment();
        SFProject project03 = env.GetProject(Project03);
        TranslateSource translateSource = project03.TranslateConfig.Source;
        await env
            .RealtimeService.GetRepository<SFProject>()
            .UpdateAsync(
                Project03,
                u =>
                {
                    u.Set(p => p.TranslateConfig.DraftConfig.DraftingSources, [translateSource]);
                    u.Set(p => p.TranslateConfig.DraftConfig.TrainingSources, [translateSource]);
                    u.Unset(p => p.TranslateConfig.Source);
                }
            );

        // Ensure the projects are correctly configured
        SFProject source = env.GetProject(SourceOnly);
        Assert.That(project03.UserRoles.ContainsKey(User03), Is.False, "setup");
        Assert.That(source.UserRoles.ContainsKey(User03), Is.False, "setup");
        User user = env.GetUser(User03);
        Assert.That(user.Sites[SiteId].Projects, Is.EquivalentTo(new[] { Project01 }));
        env.ParatextService.TryGetProjectRoleAsync(Arg.Any<UserSecret>(), Arg.Any<string>(), CancellationToken.None)
            .Returns(Task.FromResult(Attempt.Success(SFProjectRole.Translator)));

        // SUT
        await env.Service.AddUserAsync(User03, Project03, SFProjectRole.Translator);
        project03 = env.GetProject(Project03);
        source = env.GetProject(SourceOnly);
        Assert.That(project03.UserRoles.ContainsKey(User03));
        Assert.That(source.UserRoles.ContainsKey(User03));
        user = env.GetUser(User03);
        Assert.That(user.Sites[SiteId].Projects, Is.EquivalentTo(new[] { Project01, Project03, SourceOnly }));
    }

    [Test]
    public async Task ReserveLinkSharingKeyAsync_MarkAsReserved()
    {
        var env = new TestEnvironment();
        SFProjectSecret projectSecret = env.ProjectSecrets.Get(Project06);

        Assert.That(
            projectSecret.ShareKeys.Any(sk =>
                sk.Key == "toBeReservedKey"
                && sk.ShareLinkType == ShareLinkType.Recipient
                && sk.ProjectRole == SFProjectRole.Commenter
                && sk.ExpirationTime == null
                && sk.Reserved == null
            ),
            Is.True,
            "setup"
        );

        await env.Service.ReserveLinkSharingKeyAsync(User07, "toBeReservedKey", 14);

        projectSecret = env.ProjectSecrets.Get(Project06);

        Assert.That(
            projectSecret.ShareKeys.Any(sk =>
                sk.Key == "toBeReservedKey"
                && sk.ShareLinkType == ShareLinkType.Recipient
                && sk.ProjectRole == SFProjectRole.Commenter
                && sk.ExpirationTime > DateTime.Now
                && sk.Reserved == true
            ),
            Is.True
        );
    }

    [Test]
    public async Task UpdatePermissionsAsync_SkipsBookNotInDB()
    {
        // If a user connects a new project, and we seek to set permissions for the user before actually
        // synchronizing the Scripture text, then we are missing texts on which to set permissions when running
        // UpdatePermissionsAsync(). So silently ignore missing books.
        // It also is conceivable that a race could occur where (1) a book is added in Paratext and SendReceived
        // to the Paratext servers, (2) a SF user clicks Synchronize in SF, (3) SF RunAsync() gets as far as
        // running ParatextService.SendReceiveAsync(), but doesn't yet add the new book from PT into the SF DB.
        // (4) Another SF user joins the SF project, causing UpdatePermissionsAsync() to be called.
        // (5) UpdatePermissionsAsync() queries for ParatextService.GetBookList(), and then tries to find the
        // books (including the new book) in the SF project. (6) It doesn't find the new book in SF.
        // Silently ignoring this situation will prevent a crash from 6. And whether the new user will have
        // permissions for the new book and its chapters will depend on how smart ParatextSyncRunner's project doc
        // is.

        string project01PTId = "paratext_" + Project01;
        var env = new TestEnvironment();
        SFProject sfProject = env.GetProject(Project01);
        // The SF DB should only have 2 books
        Assert.That(sfProject.Texts.Count, Is.LessThan(3), "setup");

        // But PT reports that there are 3 books.
        env.ParatextService.GetBookList(Arg.Any<UserSecret>(), project01PTId).Returns(new List<int>() { 40, 41, 42 });

        var ptBookPermissions = new Dictionary<string, string>()
        {
            { User01, TextInfoPermission.Read },
            { User02, TextInfoPermission.Write },
        };
        var ptChapterPermissions = new Dictionary<string, string>()
        {
            { User01, TextInfoPermission.Write },
            { User02, TextInfoPermission.Read },
        };
        const int chapterValueToIndicateWholeBook = 0;
        env.ParatextService.GetPermissionsAsync(
                Arg.Any<UserSecret>(),
                Arg.Is<SFProject>((SFProject project) => project.ParatextId == project01PTId),
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<int>(),
                chapterValueToIndicateWholeBook
            )
            .Returns(Task.FromResult(ptBookPermissions));
        env.ParatextService.GetPermissionsAsync(
                Arg.Any<UserSecret>(),
                Arg.Is<SFProject>((SFProject project) => project.ParatextId == project01PTId),
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<int>(),
                Arg.Is<int>((int arg) => arg > 0)
            )
            .Returns(Task.FromResult(ptChapterPermissions));

        sfProject = env.GetProject(Project01);
        Assert.That(sfProject.Texts.First().Permissions.Count, Is.EqualTo(0), "setup");
        Assert.That(sfProject.Texts.First().Chapters.First().Permissions.Count, Is.EqualTo(0), "setup");

        await using IConnection conn = await env.RealtimeService.ConnectAsync(User01);
        IDocument<SFProject> project01Doc = await conn.FetchAsync<SFProject>(Project01);

        // SUT
        await env.Service.UpdatePermissionsAsync(User01, project01Doc);

        // Permissions were set for the books and chapters that we were able to handle.
        sfProject = env.GetProject(Project01);
        Assert.That(sfProject.Texts.First().Permissions.ContainsKey(User01), Is.False);
        Assert.That(sfProject.Texts.First().Permissions[User02], Is.EqualTo(TextInfoPermission.Write));
        Assert.That(sfProject.Texts.First().Chapters.First().Permissions[User01], Is.EqualTo(TextInfoPermission.Write));
        Assert.That(sfProject.Texts.First().Chapters.First().Permissions[User02], Is.EqualTo(TextInfoPermission.Read));

        // SF should still only have the 2 books.
        Assert.That(sfProject.Texts.Count, Is.LessThan(3), "surprise");
    }

    [Test]
    public async Task UpdatePermissionsAsync_ThrowsIfUserHasNoSecrets()
    {
        string project01PTId = "paratext_" + Project01;
        var env = new TestEnvironment();
        env.ParatextService.GetBookList(Arg.Any<UserSecret>(), project01PTId).Returns(new List<int>() { 40, 41 });
        Assert.That(env.ProjectSecrets.Contains(User04), Is.False, "setup");

        await using IConnection conn = await env.RealtimeService.ConnectAsync(User04);
        IDocument<SFProject> project01Doc = await conn.FetchAsync<SFProject>(Project01);

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() => env.Service.UpdatePermissionsAsync(User04, project01Doc));
    }

    [Test]
    public async Task UpdatePermissionsAsync_SetsBookAndChapterPermissions()
    {
        var env = new TestEnvironment();
        string project01PTId = "paratext_" + Project01;

        env.ParatextService.GetBookList(Arg.Any<UserSecret>(), project01PTId).Returns(new List<int>() { 40, 41 });

        var ptBookPermissions = new Dictionary<string, string>
        {
            { User01, TextInfoPermission.Read },
            { User02, TextInfoPermission.Write },
        };
        var ptChapterPermissions = new Dictionary<string, string>
        {
            { User01, TextInfoPermission.Write },
            { User02, TextInfoPermission.Read },
        };
        const int chapterValueToIndicateWholeBook = 0;
        env.ParatextService.GetPermissionsAsync(
                Arg.Any<UserSecret>(),
                Arg.Is<SFProject>((SFProject project) => project.ParatextId == project01PTId),
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<int>(),
                chapterValueToIndicateWholeBook
            )
            .Returns(Task.FromResult(ptBookPermissions));
        env.ParatextService.GetPermissionsAsync(
                Arg.Any<UserSecret>(),
                Arg.Is<SFProject>((SFProject project) => project.ParatextId == project01PTId),
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<int>(),
                Arg.Is<int>((int arg) => arg > 0)
            )
            .Returns(Task.FromResult(ptChapterPermissions));

        SFProject sfProject = env.GetProject(Project01);
        Assert.That(sfProject.Texts.First().Permissions.Count, Is.EqualTo(0), "setup");
        Assert.That(sfProject.Texts.First().Chapters.First().Permissions.Count, Is.EqualTo(0), "setup");

        await using IConnection conn = await env.RealtimeService.ConnectAsync(User01);
        IDocument<SFProject> project01Doc = await conn.FetchAsync<SFProject>(Project01);

        // SUT
        await env.Service.UpdatePermissionsAsync(User01, project01Doc);

        sfProject = env.GetProject(Project01);
        Assert.That(sfProject.Texts.First().Permissions.ContainsKey(User01), Is.False);
        Assert.That(sfProject.Texts.First().Permissions[User02], Is.EqualTo(TextInfoPermission.Write));
        Assert.That(sfProject.Texts.First().Chapters.First().Permissions[User01], Is.EqualTo(TextInfoPermission.Write));
        Assert.That(sfProject.Texts.First().Chapters.First().Permissions[User02], Is.EqualTo(TextInfoPermission.Read));
    }

    [Test]
    public async Task UpdatePermissionsAsync_UserHasNoChapterPermission()
    {
        var env = new TestEnvironment();
        string project01PTId = "paratext_" + Project01;

        env.ParatextService.GetBookList(Arg.Any<UserSecret>(), project01PTId).Returns(new List<int>() { 40, 41 });

        var ptBookPermissions = new Dictionary<string, string>
        {
            { User01, TextInfoPermission.Read },
            { User02, TextInfoPermission.None },
        };
        var ptChapterPermissions = new Dictionary<string, string>
        {
            { User01, TextInfoPermission.Read },
            { User02, TextInfoPermission.None },
        };
        const int chapterValueToIndicateWholeBook = 0;
        env.ParatextService.GetPermissionsAsync(
                Arg.Any<UserSecret>(),
                Arg.Is<SFProject>((SFProject project) => project.ParatextId == project01PTId),
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<int>(),
                chapterValueToIndicateWholeBook
            )
            .Returns(Task.FromResult(ptBookPermissions));
        env.ParatextService.GetPermissionsAsync(
                Arg.Any<UserSecret>(),
                Arg.Is<SFProject>((SFProject project) => project.ParatextId == project01PTId),
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<int>(),
                Arg.Is<int>((int arg) => arg > 0)
            )
            .Returns(Task.FromResult(ptChapterPermissions));

        SFProject sfProject = env.GetProject(Project01);
        Assert.That(sfProject.Texts.First().Permissions.Count, Is.EqualTo(0), "setup");
        Assert.That(sfProject.Texts.First().Chapters.First().Permissions.Count, Is.EqualTo(0), "setup");

        await using IConnection conn = await env.RealtimeService.ConnectAsync(User01);
        IDocument<SFProject> project01Doc = await conn.FetchAsync<SFProject>(Project01);

        // SUT
        await env.Service.UpdatePermissionsAsync(User01, project01Doc);

        sfProject = env.GetProject(Project01);
        Assert.That(sfProject.Texts.First().Permissions.ContainsKey(User01), Is.False);
        Assert.That(sfProject.Texts.First().Permissions[User02], Is.EqualTo(TextInfoPermission.None));
        Assert.That(sfProject.Texts.First().Chapters.First().Permissions.ContainsKey(User01), Is.False);
        Assert.That(sfProject.Texts.First().Chapters.First().Permissions.ContainsKey(User02), Is.False);
    }

    [Test]
    public async Task UpdatePermissionsAsync_SetsResourcePermissions()
    {
        var env = new TestEnvironment();
        string project01PTId = "paratext_" + Project01;

        var bookList = new List<int> { 40, 41 };
        env.ParatextService.GetBookList(Arg.Any<UserSecret>(), Arg.Any<string>()).Returns(bookList);

        var ptBookPermissions = new Dictionary<string, string>
        {
            { User01, TextInfoPermission.Write },
            { User02, TextInfoPermission.Write },
        };
        var ptChapterPermissions = new Dictionary<string, string>
        {
            { User01, TextInfoPermission.Write },
            { User02, TextInfoPermission.Read },
        };
        var ptSourcePermissions = new Dictionary<string, string>
        {
            { User01, TextInfoPermission.Read },
            { User02, TextInfoPermission.None },
        };
        const int bookValueToIndicateWholeResource = 0;
        const int chapterValueToIndicateWholeBook = 0;
        env.ParatextService.GetPermissionsAsync(
                Arg.Any<UserSecret>(),
                Arg.Is<SFProject>((SFProject project) => project.ParatextId == project01PTId),
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<int>(),
                chapterValueToIndicateWholeBook
            )
            .Returns(Task.FromResult(ptBookPermissions));
        env.ParatextService.GetPermissionsAsync(
                Arg.Any<UserSecret>(),
                Arg.Is<SFProject>((SFProject project) => project.ParatextId == project01PTId),
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<int>(),
                Arg.Is<int>((int arg) => arg > 0)
            )
            .Returns(Task.FromResult(ptChapterPermissions));
        env.ParatextService.GetPermissionsAsync(
                Arg.Any<UserSecret>(),
                Arg.Is<SFProject>((SFProject project) => project.ParatextId == Resource01PTId),
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                bookValueToIndicateWholeResource,
                chapterValueToIndicateWholeBook
            )
            .Returns(Task.FromResult(ptSourcePermissions));

        SFProject sfProject = env.GetProject(Project01);
        Assert.That(sfProject.Texts.First().Permissions.Count, Is.EqualTo(0), "setup");
        Assert.That(sfProject.Texts.First().Chapters.First().Permissions.Count, Is.EqualTo(0), "setup");

        SFProject resource = env.GetProject(Resource01);
        Assert.That(resource.Texts.First().Permissions.Count, Is.EqualTo(0), "setup");
        Assert.That(resource.Texts.First().Chapters.First().Permissions.Count, Is.EqualTo(0), "setup");

        await using IConnection conn = await env.RealtimeService.ConnectAsync(User01);
        IDocument<SFProject> project01Doc = await conn.FetchAsync<SFProject>(Project01);
        IDocument<SFProject> resource01Doc = await conn.FetchAsync<SFProject>(Resource01);

        // SUT 1 - Setting target project permissions continues to work as expected.
        await env.Service.UpdatePermissionsAsync(User01, project01Doc);
        // SUT 2 - Resource permissions are set.
        await env.Service.UpdatePermissionsAsync(User01, resource01Doc);

        sfProject = env.GetProject(Project01);
        resource = env.GetProject(Resource01);
        Assert.That(sfProject.Texts.First().Permissions[User01], Is.EqualTo(TextInfoPermission.Write));
        Assert.That(sfProject.Texts.First().Permissions[User02], Is.EqualTo(TextInfoPermission.Write));
        Assert.That(sfProject.Texts.First().Chapters.First().Permissions.ContainsKey(User01), Is.False);
        Assert.That(sfProject.Texts.First().Chapters.First().Permissions[User02], Is.EqualTo(TextInfoPermission.Read));
        Assert.That(resource.Texts.First().Permissions.ContainsKey(User01), Is.False);
        Assert.That(resource.Texts.First().Permissions[User02], Is.EqualTo(TextInfoPermission.None));
        Assert.That(resource.Texts.First().Chapters.First().Permissions.ContainsKey(User01), Is.False);
        Assert.That(resource.Texts.First().Chapters.First().Permissions.ContainsKey(User02), Is.False);
    }

    [Test]
    public async Task IsSourceProject_TrueWhenProjectIsDraftingSource()
    {
        var env = new TestEnvironment();
        const string paratextId = "paratext_" + Project01;
        var draftSourceConfiguration = new DraftSourceConfiguration
        {
            DraftingSourcesParatextIds = [paratextId],
            TrainingSourcesParatextIds = [Resource01PTId],
        };
        Assert.That(env.Service.IsSourceProject(Project01), Is.False);

        await env.Service.UpdateDraftSourcesAsync(User01, Project03, draftSourceConfiguration);

        // SUT
        Assert.That(env.Service.IsSourceProject(Project01), Is.True);
    }

    [Test]
    public async Task IsSourceProject_TrueWhenProjectIsATrainingSource()
    {
        var env = new TestEnvironment();
        const string paratextId = "paratext_" + Project01;
        var draftSourceConfiguration = new DraftSourceConfiguration
        {
            DraftingSourcesParatextIds = [Resource01PTId],
            TrainingSourcesParatextIds = [paratextId],
        };
        Assert.That(env.Service.IsSourceProject(Project01), Is.False);

        await env.Service.UpdateDraftSourcesAsync(User01, Project03, draftSourceConfiguration);

        // SUT
        Assert.That(env.Service.IsSourceProject(Project01), Is.True);
    }

    [Test]
    public void IsSourceProject_TrueWhenProjectIsASourceProject()
    {
        var env = new TestEnvironment();
        Assert.That(env.Service.IsSourceProject(Resource01), Is.True);
        Assert.That(env.Service.IsSourceProject(Project01), Is.False);
        Assert.That(env.Service.IsSourceProject(SourceOnly), Is.True);
        Assert.That(env.Service.IsSourceProject("Bad project"), Is.False);
    }

    [Test]
    public async Task UpdateDraftSourcesAsync_CreatesResourceProject()
    {
        var env = new TestEnvironment();
        const string newResourceParatextId = "resource_project";
        var draftSourceConfiguration = new DraftSourceConfiguration
        {
            DraftingSourcesParatextIds = [newResourceParatextId],
            TrainingSourcesParatextIds = [newResourceParatextId],
        };
        env.ParatextService.GetResourcePermissionAsync(newResourceParatextId, Arg.Any<string>(), CancellationToken.None)
            .Returns(Task.FromResult(TextInfoPermission.Read));

        // Ensure that the new project does not exist
        Assert.That(
            env.RealtimeService.GetRepository<SFProject>().Query().Any(p => p.ParatextId == newResourceParatextId),
            Is.False
        );

        // SUT
        await env.Service.UpdateDraftSourcesAsync(User01, Project01, draftSourceConfiguration);

        SFProject project = env.GetProject(Project01);
        Assert.That(project.TranslateConfig.DraftConfig.DraftingSources[0].ProjectRef, Is.Not.Null);
        Assert.That(
            project.TranslateConfig.DraftConfig.DraftingSources[0].ParatextId,
            Is.EqualTo(newResourceParatextId)
        );
        Assert.That(project.TranslateConfig.DraftConfig.DraftingSources[0].Name, Is.EqualTo("ResourceProject"));
        Assert.That(project.TranslateConfig.DraftConfig.TrainingSources[0].ProjectRef, Is.Not.Null);
        Assert.That(
            project.TranslateConfig.DraftConfig.TrainingSources[0].ParatextId,
            Is.EqualTo(newResourceParatextId)
        );
        Assert.That(project.TranslateConfig.DraftConfig.TrainingSources[0].Name, Is.EqualTo("ResourceProject"));

        SFProject draftingSourceProject = env.GetProject(
            project.TranslateConfig.DraftConfig.DraftingSources[0].ProjectRef
        );
        Assert.That(draftingSourceProject.ParatextId, Is.EqualTo(newResourceParatextId));
        Assert.That(draftingSourceProject.Name, Is.EqualTo("ResourceProject"));

        await env.SyncService.Received(1).SyncAsync(Arg.Any<SyncConfig>());

        // Check that the project was created
        Assert.That(
            env.RealtimeService.GetRepository<SFProject>().Query().Any(p => p.ParatextId == newResourceParatextId),
            Is.True
        );

        // Ensure we only queried the list of resources once
        await env.ParatextService.Received(1).GetResourcesAsync(User01);
    }

    [Test]
    public async Task UpdateDraftSourcesAsync_AnotherUserOnTheProjectCannotRefreshToken()
    {
        var env = new TestEnvironment();
        const string newProjectParatextId = "changedId";
        var draftSourceConfiguration = new DraftSourceConfiguration
        {
            DraftingSourcesParatextIds = [newProjectParatextId],
            TrainingSourcesParatextIds = [newProjectParatextId],
        };
        env.ParatextService.TryGetProjectRoleAsync(
                Arg.Is<UserSecret>(u => u.Id == User02),
                newProjectParatextId,
                CancellationToken.None
            )
            .ThrowsAsync(new ParatextTokenExpiredException());

        // Ensure that the new project does not exist
        Assert.That(
            env.RealtimeService.GetRepository<SFProject>().Query().Any(p => p.ParatextId == newProjectParatextId),
            Is.False
        );

        // SUT
        await env.Service.UpdateDraftSourcesAsync(User01, Project01, draftSourceConfiguration);

        // Verify the drafting source property of the target project
        SFProject project = env.GetProject(Project01);
        Assert.That(project.TranslateConfig.DraftConfig.DraftingSources[0].ProjectRef, Is.Not.Null);
        Assert.That(
            project.TranslateConfig.DraftConfig.DraftingSources[0].ParatextId,
            Is.EqualTo(newProjectParatextId)
        );
        Assert.That(project.TranslateConfig.DraftConfig.DraftingSources[0].Name, Is.EqualTo("NewSource"));
        Assert.That(project.UserRoles, Contains.Key(User02));

        // Verify the project document that was created for the drafting source
        SFProject draftingSourceProject = env.GetProject(
            project.TranslateConfig.DraftConfig.DraftingSources[0].ProjectRef
        );
        Assert.That(draftingSourceProject.ParatextId, Is.EqualTo(newProjectParatextId));
        Assert.That(draftingSourceProject.Name, Is.EqualTo("NewSource"));
        Assert.That(draftingSourceProject.UserRoles, Does.Not.ContainKey(User02));

        // Verify that a sync is scheduled
        await env.SyncService.Received(1).SyncAsync(Arg.Any<SyncConfig>());

        // Verify that the drafting source project was created
        Assert.That(
            env.RealtimeService.GetRepository<SFProject>().Query().Any(p => p.ParatextId == newProjectParatextId),
            Is.True
        );
    }

    [Test]
    public async Task UpdateDraftSourcesAsync_DraftingSourcesCannotUseTargetProject()
    {
        var env = new TestEnvironment();
        const string paratextId = "paratext_" + Project01;
        var draftSourceConfiguration = new DraftSourceConfiguration
        {
            DraftingSourcesParatextIds = [paratextId],
            TrainingSourcesParatextIds = [Resource01PTId],
        };

        // SUT
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            env.Service.UpdateDraftSourcesAsync(User01, Project01, draftSourceConfiguration)
        );
    }

    [Test]
    public async Task UpdateDraftSourcesAsync_TrainingSourcesCannotUseTargetProject()
    {
        var env = new TestEnvironment();
        const string paratextId = "paratext_" + Project01;
        var draftSourceConfiguration = new DraftSourceConfiguration
        {
            DraftingSourcesParatextIds = [Resource01PTId],
            TrainingSourcesParatextIds = [paratextId],
        };

        // SUT
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            env.Service.UpdateDraftSourcesAsync(User01, Project01, draftSourceConfiguration)
        );
    }

    [Test]
    public async Task UpdateDraftSourcesAsync_SourcesCreatesProject()
    {
        var env = new TestEnvironment();
        const string newProjectParatextId = "changedId";
        var draftSourceConfiguration = new DraftSourceConfiguration
        {
            DraftingSourcesParatextIds = [newProjectParatextId],
            TrainingSourcesParatextIds = [newProjectParatextId],
        };

        // Ensure that the new project does not exist
        Assert.That(
            env.RealtimeService.GetRepository<SFProject>().Query().Any(p => p.ParatextId == newProjectParatextId),
            Is.False
        );

        // SUT
        await env.Service.UpdateDraftSourcesAsync(User01, Project01, draftSourceConfiguration);

        SFProject project = env.GetProject(Project01);
        Assert.That(project.TranslateConfig.DraftConfig.DraftingSources[0].ProjectRef, Is.Not.Null);
        Assert.That(
            project.TranslateConfig.DraftConfig.DraftingSources[0].ParatextId,
            Is.EqualTo(newProjectParatextId)
        );
        Assert.That(project.TranslateConfig.DraftConfig.DraftingSources[0].Name, Is.EqualTo("NewSource"));

        SFProject draftingSourceProject = env.GetProject(
            project.TranslateConfig.DraftConfig.DraftingSources[0].ProjectRef
        );
        Assert.That(draftingSourceProject.ParatextId, Is.EqualTo(newProjectParatextId));
        Assert.That(draftingSourceProject.Name, Is.EqualTo("NewSource"));

        await env.SyncService.Received(1).SyncAsync(Arg.Any<SyncConfig>());

        // Check that the project was created
        Assert.That(
            env.RealtimeService.GetRepository<SFProject>().Query().Any(p => p.ParatextId == newProjectParatextId),
            Is.True
        );
    }

    [Test]
    public async Task UpdateDraftSourcesAsync_SyncSourceProjectWhenSyncFailed()
    {
        var env = new TestEnvironment();
        const string newProjectParatextId = ResourceNeedsSyncPTId;
        var draftSourceConfiguration = new DraftSourceConfiguration
        {
            DraftingSourcesParatextIds = [newProjectParatextId],
            TrainingSourcesParatextIds = [newProjectParatextId],
        };

        // Ensure that the resource project exists in the database
        Assert.That(
            env.RealtimeService.GetRepository<SFProject>().Query().Any(p => p.ParatextId == newProjectParatextId),
            Is.True
        );

        // SUT
        await env.Service.UpdateDraftSourcesAsync(User01, Project01, draftSourceConfiguration);

        SFProject project = env.GetProject(Project01);
        Assert.That(project.TranslateConfig.DraftConfig.DraftingSources[0].ProjectRef, Is.Not.Null);
        Assert.That(
            project.TranslateConfig.DraftConfig.DraftingSources[0].ParatextId,
            Is.EqualTo(newProjectParatextId)
        );
        Assert.That(project.TranslateConfig.DraftConfig.DraftingSources[0].Name, Is.EqualTo("Resource Needs Sync"));

        SFProject draftingSourceProject = env.GetProject(
            project.TranslateConfig.DraftConfig.DraftingSources[0].ProjectRef
        );
        Assert.That(draftingSourceProject.ParatextId, Is.EqualTo(newProjectParatextId));
        Assert.That(draftingSourceProject.Name, Is.EqualTo("Resource Needs Sync"));

        await env.SyncService.Received(1).SyncAsync(Arg.Any<SyncConfig>());
    }

    [Test]
    public async Task UpdateDraftSourcesAsync_SyncTargetProjectWhenSyncFailed()
    {
        var env = new TestEnvironment();
        var draftSourceConfiguration = new DraftSourceConfiguration
        {
            DraftingSourcesParatextIds = [Resource01PTId],
            TrainingSourcesParatextIds = [Resource01PTId],
        };
        await env
            .RealtimeService.GetRepository<SFProject>()
            .UpdateAsync(Project01, u => u.Set(p => p.Sync.LastSyncSuccessful, false));

        // SUT
        await env.Service.UpdateDraftSourcesAsync(User01, Project01, draftSourceConfiguration);

        await env.SyncService.Received(1).SyncAsync(Arg.Any<SyncConfig>());
    }

    [Test]
    public async Task UpdateDraftSourcesAsync_NoDraftingSources()
    {
        var env = new TestEnvironment();
        var draftSourceConfiguration = new DraftSourceConfiguration
        {
            DraftingSourcesParatextIds = [],
            TrainingSourcesParatextIds = [Resource01PTId],
        };

        // SUT
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            env.Service.UpdateDraftSourcesAsync(User01, Project01, draftSourceConfiguration)
        );
    }

    [Test]
    public async Task UpdateDraftSourcesAsync_NoTrainingSources()
    {
        var env = new TestEnvironment();
        var draftSourceConfiguration = new DraftSourceConfiguration
        {
            DraftingSourcesParatextIds = [Resource01PTId],
            TrainingSourcesParatextIds = [],
        };

        // SUT
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            env.Service.UpdateDraftSourcesAsync(User01, Project01, draftSourceConfiguration)
        );
    }

    [Test]
    public async Task UpdateDraftSourcesAsync_UserIsConsultant_Forbidden()
    {
        var env = new TestEnvironment();
        var draftSourceConfiguration = new DraftSourceConfiguration();

        // SUT
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            env.Service.UpdateDraftSourcesAsync(User03, Project01, draftSourceConfiguration)
        );
    }

    [Test]
    public async Task UpdateDraftSourcesAsync_ProjectDoesNotExist()
    {
        var env = new TestEnvironment();
        var draftSourceConfiguration = new DraftSourceConfiguration();

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.UpdateDraftSourcesAsync(User01, "invalid_project", draftSourceConfiguration)
        );
    }

    [Test]
    public async Task UpdateSettingsAsync_TranslationSuggestionsEnabled_InvalidOperation()
    {
        var env = new TestEnvironment();

        // SUT
#pragma warning disable CS0618 // Type or member is obsolete
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            env.Service.UpdateSettingsAsync(
                User01,
                Project01,
                new SFProjectSettings { TranslationSuggestionsEnabled = true }
            )
        );
#pragma warning restore CS0618 // Type or member is obsolete
    }

    [Test]
    public async Task UpdateSettingsAsync_DraftingSourcesParatextIds_InvalidOperation()
    {
        var env = new TestEnvironment();

        // SUT
#pragma warning disable CS0618 // Type or member is obsolete
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            env.Service.UpdateSettingsAsync(
                User01,
                Project01,
                new SFProjectSettings { DraftingSourcesParatextIds = ["paratext_" + Project02] }
            )
        );
#pragma warning restore CS0618 // Type or member is obsolete
    }

    [Test]
    public async Task UpdateSettingsAsync_TrainingSourcesParatextIds_InvalidOperation()
    {
        var env = new TestEnvironment();

        // SUT
#pragma warning disable CS0618 // Type or member is obsolete
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            env.Service.UpdateSettingsAsync(
                User01,
                Project01,
                new SFProjectSettings { TrainingSourcesParatextIds = ["paratext_" + Project02] }
            )
        );
#pragma warning restore CS0618 // Type or member is obsolete
    }

    [Test]
    public async Task UpdateSettingsAsync_AlternateSourceEnabled_Forbidden()
    {
        var env = new TestEnvironment();

        // SUT
#pragma warning disable CS0618 // Type or member is obsolete
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            env.Service.UpdateSettingsAsync(
                User01,
                Project01,
                new SFProjectSettings { AdditionalTrainingDataFiles = ["paratext_" + Project02] }
            )
        );
#pragma warning restore CS0618 // Type or member is obsolete
    }

    [Test]
    public async Task UpdateSettingsAsync_UserIsTranslator_Forbidden()
    {
        var env = new TestEnvironment();

        // SUT
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            env.Service.UpdateSettingsAsync(User05, Project01, new SFProjectSettings { LynxAssessmentsEnabled = true })
        );
    }

    [Test]
    public async Task UpdateSettingsAsync_ProjectDoesNotExist()
    {
        var env = new TestEnvironment();

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.UpdateSettingsAsync(
                User01,
                "invalid_project",
                new SFProjectSettings { LynxAssessmentsEnabled = true }
            )
        );
    }

    [Test]
    public async Task UpdateSettingsAsync_SelectSourceProject_CanAddUserWhenProjectConfigExists()
    {
        var env = new TestEnvironment();
        env.RealtimeService.GetRepository<SFProjectUserConfig>()
            .Add(
                new SFProjectUserConfig
                {
                    Id = SFProjectUserConfig.GetDocId(Project02, User01),
                    ProjectRef = Project02,
                    OwnerRef = User01,
                }
            );
        env.ParatextService.TryGetProjectRoleAsync(Arg.Any<UserSecret>(), Arg.Any<string>(), CancellationToken.None)
            .Returns(Task.FromResult(new Attempt<string>(SFProjectRole.Translator)));
        await env.Service.UpdateSettingsAsync(
            User01,
            Project01,
            new SFProjectSettings { SourceParatextId = "paratext_" + Project02 }
        );

        SFProject project = env.GetProject(Project01);
        Assert.That(project.TranslateConfig.Source.ProjectRef, Is.EqualTo(Project02));
        SFProject source = env.GetProject(Project02);
        Assert.That(source.UserRoles.ContainsKey(User01), Is.True);
    }

    [Test]
    public async Task UpdateSettingsAsync_SelectSourceProject_PermissionsUpdated()
    {
        var env = new TestEnvironment();
        env.ParatextService.TryGetProjectRoleAsync(Arg.Any<UserSecret>(), Arg.Any<string>(), CancellationToken.None)
            .Returns(Task.FromResult(new Attempt<string>(SFProjectRole.Translator)));
        env.ParatextService.GetResourcePermissionAsync(Arg.Any<string>(), Arg.Any<string>(), CancellationToken.None)
            .Returns(Task.FromResult(TextInfoPermission.Read));
        env.ParatextService.GetPermissionsAsync(
                Arg.Any<UserSecret>(),
                Arg.Any<SFProject>(),
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                0,
                0,
                CancellationToken.None
            )
            .Returns(Task.FromResult(new Dictionary<string, string> { { User01, TextInfoPermission.Read } }));

        SFProject resource = env.GetProject(Resource01);
        Assert.That(resource.UserRoles.ContainsKey(User01), Is.True);
        Assert.That(resource.Texts.All(t => t.Permissions.ContainsKey(User01)), Is.False);

        env.ParatextService.GetBookList(Arg.Any<UserSecret>(), Resource01PTId)
            .Returns(resource.Texts.Select(t => t.BookNum).ToList());
        await env.Service.UpdateSettingsAsync(
            User01,
            Project03,
            new SFProjectSettings { SourceParatextId = Resource01PTId }
        );

        SFProject project = env.GetProject(Project01);
        Assert.That(project.TranslateConfig.Source.ProjectRef, Is.EqualTo(Resource01));
        env.BackgroundJobClient.Received(1).Create(Arg.Any<Job>(), Arg.Any<IState>());
        await env
            .ParatextService.Received(1)
            .GetPermissionsAsync(
                Arg.Any<UserSecret>(),
                Arg.Is<SFProject>(p => p.ParatextId == Resource01PTId),
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<int>(),
                Arg.Any<int>()
            );
        resource = env.GetProject(Resource01);
        Assert.That(resource.UserRoles.ContainsKey(User01), Is.True);
        // Book and chapter level read permissions are not written for resources
        Assert.That(resource.Texts.All(t => t.Permissions.ContainsKey(User01)), Is.False);
    }

    [Test]
    public async Task UpdateSettingsAsync_SelectSourceProject_Sync()
    {
        var env = new TestEnvironment();
        await env.Service.UpdateSettingsAsync(
            User02,
            Project02,
            new SFProjectSettings { SourceParatextId = "changedId" }
        );

        SFProject project = env.GetProject(Project02);
        Assert.That(project.TranslateConfig.Source!.ParatextId, Is.EqualTo("changedId"));
        Assert.That(project.TranslateConfig.Source.Name, Is.EqualTo("NewSource"));

        await env.SyncService.Received().SyncAsync(Arg.Any<SyncConfig>());
    }

    [Test]
    public async Task UpdateSettingsAsync_UnsetSourceProject_Sync()
    {
        var env = new TestEnvironment();
        await env.Service.UpdateSettingsAsync(
            User01,
            Project01,
            new SFProjectSettings { SourceParatextId = SFProjectService.ProjectSettingValueUnset }
        );

        SFProject project = env.GetProject(Project01);
        Assert.That(project.TranslateConfig.Source, Is.Null);

        await env.SyncService.Received().SyncAsync(Arg.Any<SyncConfig>());
    }

    [Test]
    public async Task UpdateSettingsAsync_EnableChecking_Sync()
    {
        var env = new TestEnvironment();

        await env.Service.UpdateSettingsAsync(User01, Project01, new SFProjectSettings { CheckingEnabled = true });

        SFProject project = env.GetProject(Project01);
        Assert.That(project.CheckingConfig.CheckingEnabled, Is.True);

        await env.SyncService.Received().SyncAsync(Arg.Any<SyncConfig>());
    }

    [Test]
    public async Task DeleteProjectAsync_MissingProject()
    {
        var env = new TestEnvironment();
        await env.RealtimeService.GetRepository<SFProject>().DeleteAllAsync(_ => true);

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() => env.Service.DeleteProjectAsync(User01, Project01));
    }

    [Test]
    public async Task DeleteProjectAsync_MissingUser()
    {
        var env = new TestEnvironment();
        await env.RealtimeService.GetRepository<User>().DeleteAllAsync(_ => true);

        // SUT
        await Assert.ThrowsAsync<ForbiddenException>(() => env.Service.DeleteProjectAsync(User01, Project01));
    }

    [Test]
    public async Task DeleteProjectAsync_Success()
    {
        var env = new TestEnvironment();
        string ptProjectDir = Path.Join("xforge", "sync", "paratext_" + Project01);
        env.FileSystemService.DirectoryExists(ptProjectDir).Returns(true);
        Assert.That(env.ProjectSecrets.Contains(Project01), Is.True, "setup");

        // SUT 1
        await env.Service.DeleteProjectAsync(User01, Project01);

        env.Logger.AssertHasEvent(
            e => e.Message!.Contains(Project01) && e.Message.Contains(User01),
            "The deletion should be logged"
        );
        await env
            .EventMetricService.Received(1)
            .SaveEventMetricAsync(
                Project01,
                User01,
                nameof(SFProjectService.DeleteProjectAsync),
                EventScope.Settings,
                Arg.Any<Dictionary<string, object>>(),
                Arg.Any<object?>(),
                Arg.Any<TimeSpan?>(),
                Arg.Any<Exception?>()
            );
        Assert.That(env.ContainsProject(Project01), Is.False);
        User user = env.GetUser(User01);
        Assert.That(user.Sites[SiteId].Projects, Does.Not.Contain(Project01));
        await env.MachineProjectService.Received().RemoveProjectAsync(Project01, CancellationToken.None);
        env.FileSystemService.Received().DeleteDirectory(ptProjectDir);
        Assert.That(env.ProjectSecrets.Contains(Project01), Is.False);

        ptProjectDir = Path.Join("xforge", "sync", "pt_source_no_suggestions");
        env.FileSystemService.DirectoryExists(ptProjectDir).Returns(true);
        Assert.That(env.GetProject(Project03).TranslateConfig.Source, Is.Not.Null);

        // SUT 2
        await env.Service.DeleteProjectAsync(User01, SourceOnly);

        env.Logger.AssertHasEvent(
            e => e.Message!.Contains(SourceOnly) && e.Message.Contains(User01),
            "The deletion should be logged"
        );
        await env
            .EventMetricService.Received(1)
            .SaveEventMetricAsync(
                SourceOnly,
                User01,
                nameof(SFProjectService.DeleteProjectAsync),
                EventScope.Settings,
                Arg.Any<Dictionary<string, object>>(),
                Arg.Any<object?>(),
                Arg.Any<TimeSpan?>(),
                Arg.Any<Exception?>()
            );
        await env.MachineProjectService.Received().RemoveProjectAsync(SourceOnly, CancellationToken.None);
        env.FileSystemService.Received().DeleteDirectory(ptProjectDir);
        Assert.That(env.ContainsProject(SourceOnly), Is.False);
        Assert.That(env.GetUser(User01).Sites[SiteId].Projects, Does.Not.Contain(SourceOnly));
        Assert.That(env.GetProject(Project02).TranslateConfig.Source, Is.Null);
    }

    [Test]
    public async Task DeleteProjectAsync_SyncRunning()
    {
        var env = new TestEnvironment();

        // Update the project as syncing
        await env
            .RealtimeService.GetRepository<SFProject>()
            .UpdateAsync(Project01, u => u.Set(p => p.Sync.QueuedCount, 1));

        // SUT
        await Assert.ThrowsAsync<InvalidOperationException>(() => env.Service.DeleteProjectAsync(User01, Project01));
    }

    [Test]
    public async Task CreateProjectAsync_NotExisting_Created()
    {
        var env = new TestEnvironment();
        int projectCount = env.RealtimeService.GetRepository<SFProject>().Query().Count();
        env.ParatextService.TryGetProjectRoleAsync(
                Arg.Any<UserSecret>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(Attempt.Success(SFProjectRole.Administrator)));
        // SUT
        string sfProjectId = await env.Service.CreateProjectAsync(
            User01,
            new SFProjectCreateSettings() { ParatextId = "ptProject123" }
        );
        Assert.That(env.ContainsProject(sfProjectId), Is.True);
        Assert.That(
            env.RealtimeService.GetRepository<SFProject>().Query().Count(),
            Is.EqualTo(projectCount + 1),
            "should have increased"
        );
        _ = env.RealtimeService.GetRepository<SFProject>().Get(sfProjectId);
    }

    [Test]
    public async Task CreateProjectAsync_Target_Created_Before_Source()
    {
        var env = new TestEnvironment();
        int projectCount = env.RealtimeService.GetRepository<SFProject>().Query().Count();
        env.ParatextService.TryGetProjectRoleAsync(
                Arg.Any<UserSecret>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(Attempt.Success(SFProjectRole.Administrator)));
        env.ParatextService.GetResourcePermissionAsync(Arg.Any<string>(), User01, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(TextInfoPermission.Read));
        // SUT
        string sfProjectId = await env.Service.CreateProjectAsync(
            User01,
            new SFProjectCreateSettings() { ParatextId = "ptProject123", SourceParatextId = "resource_project" }
        );
        Assert.That(env.ContainsProject(sfProjectId), Is.True);
        Assert.That(
            env.RealtimeService.GetRepository<SFProject>().Query().Count(),
            Is.EqualTo(projectCount + 2),
            "should have increased"
        );

        // The source should have a later ID than the target in the project repository
        var projects = env
            .RealtimeService.GetRepository<SFProject>()
            .Query()
            .Where(p => p.ParatextId == "ptProject123" || p.ParatextId == "resource_project")
            .OrderBy(p => p.Id);
        Assert.That(projects.First().ParatextId, Is.EqualTo("ptProject123"), "target has the first id");
        Assert.That(projects.Last().ParatextId, Is.EqualTo("resource_project"), "source has the last id");

        // The source should appear after the target in the user's project array
        User user = env.GetUser(User01);
        Assert.That(user.Sites[SiteId].Projects.Skip(3).First(), Is.EqualTo(projects.First().Id), "target is first");
        Assert.That(user.Sites[SiteId].Projects.Last(), Is.EqualTo(projects.Last().Id), "source is last");
    }

    [Test]
    public async Task CreateProjectAsync_DirectoryExisting_Error()
    {
        var env = new TestEnvironment();
        int projectCount = env.RealtimeService.GetRepository<SFProject>().Query().Count();
        env.ParatextService.TryGetProjectRoleAsync(
                Arg.Any<UserSecret>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(Attempt.Success(SFProjectRole.Administrator)));
        SFProject existingSfProject = env.GetProject(Project01);
        string ptProjectDir = Path.Join("xforge", "sync", "paratext_" + Project01);
        env.FileSystemService.DirectoryExists(ptProjectDir).Returns(true);
        Assert.That(env.ProjectSecrets.Contains(Project01), Is.True, "setup");
        InvalidOperationException thrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            env.Service.CreateProjectAsync(
                User01,
                new SFProjectCreateSettings() { ParatextId = existingSfProject.ParatextId }
            )
        );
        Assert.That(thrown.Message, Does.Contain("A directory for this project already exists."));
        Assert.That(
            env.RealtimeService.GetRepository<SFProject>().Query().Count(),
            Is.EqualTo(projectCount),
            "should not have changed"
        );
    }

    [Test]
    public async Task CreateProjectAsync_AlreadyExists_Error()
    {
        var env = new TestEnvironment();
        int projectCount = env.RealtimeService.GetRepository<SFProject>().Query().Count();
        env.ParatextService.TryGetProjectRoleAsync(
                Arg.Any<UserSecret>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(Attempt.Success(SFProjectRole.Administrator)));
        SFProject existingSfProject = env.GetProject(Project01);
        // SUT
        InvalidOperationException thrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            env.Service.CreateProjectAsync(
                User01,
                new SFProjectCreateSettings() { ParatextId = existingSfProject.ParatextId }
            )
        );
        Assert.That(thrown.Message, Does.Contain(SFProjectService.ErrorAlreadyConnectedKey));
        Assert.That(
            env.RealtimeService.GetRepository<SFProject>().Query().Count(),
            Is.EqualTo(projectCount),
            "should not have changed"
        );
    }

    [Test]
    public async Task CreateProjectAsync_RequestingPTUserHasPTPermissions()
    {
        // If a user connects a project that was not yet in SF via the Connect Project page, project text
        // permissions should be set so that the connecting user has permissions set that are from PT.

        var env = new TestEnvironment();
        string targetProjectPTId = PTProjectIdNotYetInSF;
        string sourceProjectPTId = Resource01PTId;
        SFProject resource = env.GetProject(Resource01);

        Assert.That(env.UserSecrets.Contains(User03), Is.True, "setup. PT user should have user secrets.");
        User user = env.GetUser(User03);
        Assert.That(user.ParatextId, Is.Not.Null, "setup. PT user should have a PT User ID.");
        Assert.That(env.ContainsProject(targetProjectPTId), Is.False, "setup. No such SF should exist yet.");

        Assert.That(
            resource.UserRoles.ContainsKey(User03),
            Is.False,
            "setup. User should not already be on the project, for purposes of testing that they are later."
        );
        Assert.That(resource.Texts.First().Permissions.ContainsKey(User03), Is.False, "setup");
        Assert.That(resource.Texts.First().Chapters.First().Permissions.ContainsKey(User03), Is.False, "setup");

        string userRoleOnPTProject = SFProjectRole.Administrator;
        env.ParatextService.TryGetProjectRoleAsync(
                Arg.Any<UserSecret>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(Attempt.Success(userRoleOnPTProject)));
        string userDBLPermissionForResource = TextInfoPermission.Read;
        env.ParatextService.GetResourcePermissionAsync(Arg.Any<string>(), User03, Arg.Any<CancellationToken>())
            .Returns<Task<string>>(Task.FromResult(userDBLPermissionForResource));

        var bookList = new List<int>() { 40, 41 };
        env.ParatextService.GetBookList(Arg.Any<UserSecret>(), Arg.Any<string>()).Returns(bookList);

        // PT will answer with these permissions.
        // Note that in the case of checking permissions for the target project, SF won't actually get to the
        // point where it queries for the PT permissions. But leaving these settings here in case
        // UpdatePermissionsAsync() is later modified and it starts doing that.
        var ptBookPermissions = new Dictionary<string, string>()
        {
            { User03, TextInfoPermission.Read },
            { User01, TextInfoPermission.Read },
        };
        var ptChapterPermissions = new Dictionary<string, string>()
        {
            { User03, TextInfoPermission.Write },
            { User01, TextInfoPermission.Read },
        };
        var ptSourcePermissions = new Dictionary<string, string>()
        {
            { User03, userDBLPermissionForResource },
            { User01, TextInfoPermission.None },
        };
        const int bookValueToIndicateWholeResource = 0;
        const int chapterValueToIndicateWholeBook = 0;
        env.ParatextService.GetPermissionsAsync(
                Arg.Any<UserSecret>(),
                Arg.Is<SFProject>((SFProject project) => project.ParatextId == targetProjectPTId),
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<int>(),
                chapterValueToIndicateWholeBook
            )
            .Returns(Task.FromResult(ptBookPermissions));
        env.ParatextService.GetPermissionsAsync(
                Arg.Any<UserSecret>(),
                Arg.Is<SFProject>((SFProject project) => project.ParatextId == targetProjectPTId),
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<int>(),
                Arg.Is<int>((int arg) => arg > 0)
            )
            .Returns(Task.FromResult(ptChapterPermissions));
        env.ParatextService.GetPermissionsAsync(
                Arg.Any<UserSecret>(),
                Arg.Is<SFProject>((SFProject project) => project.ParatextId == sourceProjectPTId),
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                bookValueToIndicateWholeResource,
                chapterValueToIndicateWholeBook
            )
            .Returns(Task.FromResult(ptSourcePermissions));

        resource = env.GetProject(Resource01);
        Assert.That(
            resource.Texts.First().Permissions.Count,
            Is.EqualTo(0),
            "setup. User should not have permissions on resource yet."
        );
        Assert.That(resource.Texts.First().Chapters.First().Permissions.Count, Is.EqualTo(0), "setup");

        // SUT
        string sfProjectId = await env.Service.CreateProjectAsync(
            User03,
            new SFProjectCreateSettings { ParatextId = targetProjectPTId, SourceParatextId = sourceProjectPTId }
        );

        SFProject project = env.GetProject(sfProjectId);
        Assert.That(
            project.UserRoles.TryGetValue(User03, out string userRole),
            Is.True,
            "user should be added to project"
        );
        Assert.That(userRole, Is.EqualTo(userRoleOnPTProject));
        user = env.GetUser(User03);
        Assert.That(user.Sites[SiteId].Projects, Contains.Item(sfProjectId), "user not added to project correctly");

        // Initially connecting a project should have called Sync, or SF is not going to fetch books and set
        // permissions on them.
        await env
            .SyncService.Received()
            .SyncAsync(Arg.Is<SyncConfig>(s => s.ProjectId == sfProjectId && s.UserId == User03));

        // Don't check that permissions were added to the target project, because we mock the Sync functionality.
        // But we can show that source resource permissions were set:

        resource = env.GetProject(Resource01);
        // Book and chapter level read permissions are not written for resources
        Assert.That(resource.Texts.First().Permissions.ContainsKey(User03), Is.False);
        Assert.That(resource.Texts.First().Chapters.First().Permissions.ContainsKey(User03), Is.False);
        Assert.That(
            resource.UserRoles.TryGetValue(User03, out string resourceUserRole),
            Is.True,
            "user should have been added to resource"
        );
        Assert.That(resourceUserRole, Is.EqualTo(SFProjectRole.PTObserver), "user role not set correctly on resource");
        Assert.That(user.Sites[SiteId].Projects, Contains.Item(Resource01), "user not added to resource correctly");
    }

    [Test]
    public async Task CreateResourceProjectAsync_NotExisting_Created()
    {
        var env = new TestEnvironment();
        int projectCount = env.RealtimeService.GetRepository<SFProject>().Query().Count();
        // SUT
        string sfProjectId = await env.Service.CreateResourceProjectAsync(User01, "resource_project", addUser: false);
        Assert.That(env.ContainsProject(sfProjectId), Is.True);
        Assert.That(
            env.RealtimeService.GetRepository<SFProject>().Query().Count(),
            Is.EqualTo(projectCount + 1),
            "should have increased"
        );
    }

    [Test]
    public async Task CreateResourceProjectAsync_AlreadyExists_Error()
    {
        var env = new TestEnvironment();
        int projectCount = env.RealtimeService.GetRepository<SFProject>().Query().Count();
        SFProject existingSfProject = env.GetProject(Resource01);
        // SUT
        InvalidOperationException thrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            env.Service.CreateResourceProjectAsync(User01, existingSfProject.ParatextId, addUser: false)
        );
        Assert.That(thrown.Message, Does.Contain(SFProjectService.ErrorAlreadyConnectedKey));
        Assert.That(
            env.RealtimeService.GetRepository<SFProject>().Query().Count(),
            Is.EqualTo(projectCount),
            "should not have changed"
        );
    }

    [Test]
    public async Task CreateResourceProjectAsync_AlreadyExists_AddUser()
    {
        var env = new TestEnvironment();
        env.ParatextService.GetResourcePermissionAsync(Arg.Any<string>(), Arg.Any<string>(), CancellationToken.None)
            .Returns(Task.FromResult(TextInfoPermission.Read));
        SFProject existingSfProject = env.GetProject(Resource01);
        // SUT
        Assert.IsFalse(existingSfProject.UserRoles.ContainsKey(User03));
        string actual = await env.Service.CreateResourceProjectAsync(
            User03,
            existingSfProject.ParatextId,
            addUser: true
        );
        Assert.AreEqual(existingSfProject.Id, actual);
        existingSfProject = env.GetProject(Resource01);
        Assert.IsTrue(existingSfProject.UserRoles.ContainsKey(User03));
    }

    [Test]
    public async Task CreateResourceProjectAsync_AlreadyExists_AddUserAlreadyExists()
    {
        var env = new TestEnvironment();
        env.ParatextService.GetResourcePermissionAsync(Arg.Any<string>(), Arg.Any<string>(), CancellationToken.None)
            .Returns(Task.FromResult(TextInfoPermission.None));
        SFProject existingSfProject = env.GetProject(Resource01);
        // SUT
        Assert.IsTrue(existingSfProject.UserRoles.ContainsKey(User01));
        string actual = await env.Service.CreateResourceProjectAsync(
            User01,
            existingSfProject.ParatextId,
            addUser: true
        );
        Assert.AreEqual(existingSfProject.Id, actual);
        existingSfProject = env.GetProject(Resource01);
        Assert.IsTrue(existingSfProject.UserRoles.ContainsKey(User01));
    }

    [Test]
    public async Task CreateResourceProjectAsync_NotExisting_AddUser()
    {
        var env = new TestEnvironment();
        env.ParatextService.GetResourcePermissionAsync(Arg.Any<string>(), Arg.Any<string>(), CancellationToken.None)
            .Returns(Task.FromResult(TextInfoPermission.Read));
        int projectCount = env.RealtimeService.GetRepository<SFProject>().Query().Count();
        // SUT
        string sfProjectId = await env.Service.CreateResourceProjectAsync(User01, "resource_project", addUser: true);
        Assert.That(env.ContainsProject(sfProjectId), Is.True);
        SFProject project = env.GetProject(sfProjectId);
        Assert.That(project.UserRoles.ContainsKey(User01), Is.True);
        Assert.That(
            env.RealtimeService.GetRepository<SFProject>().Query().Count(),
            Is.EqualTo(projectCount + 1),
            "should have increased"
        );
    }

    [Test]
    public async Task AddUserToResourceProjectAsync_UserResourcePermission()
    {
        var env = new TestEnvironment();
        env.ParatextService.GetResourcePermissionAsync(Arg.Any<string>(), User02, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(TextInfoPermission.Read));

        User user = env.GetUser(User02);
        Assert.That(user.Sites[SiteId].Projects.Contains(Resource01), Is.False, "setup");

        await env.Service.AddUserAsync(User02, Resource01, null);

        user = env.GetUser(User02);
        Assert.That(user.Sites[SiteId].Projects.Contains(Resource01), Is.True, "User can access resource");
    }

    [Test]
    public async Task AddUserToResourceProjectAsync_UserResourceNoPermission()
    {
        var env = new TestEnvironment();
        env.ParatextService.GetResourcePermissionAsync(Arg.Any<string>(), User01, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(TextInfoPermission.None));

        User user = env.GetUser(User01);
        Assert.That(user.Sites[SiteId].Projects.Contains(Resource01), Is.False, "setup");

        await Assert.ThrowsAsync<ForbiddenException>(() => env.Service.AddUserAsync(User01, Resource01, null));

        user = env.GetUser(User01);
        Assert.That(user.Sites[SiteId].Projects.Contains(Resource01), Is.False, "user cannot access resource");
    }

    [Test]
    public async Task CancelSyncAsync_AdministratorsCanCancelSyncProject()
    {
        // Setup
        var env = new TestEnvironment();

        // SUT
        await Assert.DoesNotThrowAsync(() => env.Service.CancelSyncAsync(User01, Project01));
    }

    [Test]
    public async Task CancelSyncAsync_TranslatorsCancelCanSyncProject()
    {
        // Setup
        var env = new TestEnvironment();

        // SUT
        await Assert.DoesNotThrowAsync(() => env.Service.CancelSyncAsync(User05, Project01));
    }

    [Test]
    public async Task CancelSyncAsync_ObserversCanCancelSyncResource()
    {
        // Setup
        var env = new TestEnvironment();

        // SUT
        await Assert.DoesNotThrowAsync(() => env.Service.CancelSyncAsync(User01, Resource01));
    }

    [Test]
    public async Task CancelSyncAsync_ObserversCannotCancelSyncProject()
    {
        // Setup
        var env = new TestEnvironment();

        // SUT
        await Assert.ThrowsAsync<ForbiddenException>(() => env.Service.CancelSyncAsync(User02, Project01));
    }

    [Test]
    public async Task CancelSyncAsync_UsersNotInProjectCannotCancelSync()
    {
        // Setup
        var env = new TestEnvironment();

        // SUT
        await Assert.ThrowsAsync<ForbiddenException>(() => env.Service.CancelSyncAsync(User03, Project01));
    }

    [Test]
    public async Task SyncAsync_AdministratorsCanSyncProject()
    {
        // Setup
        var env = new TestEnvironment();

        // SUT
        string actual = await env.Service.SyncAsync(User01, Project01);
        Assert.AreEqual("jobId", actual);
    }

    [Test]
    public async Task SyncAsync_TranslatorsCanSyncProject()
    {
        // Setup
        var env = new TestEnvironment();

        // SUT
        string actual = await env.Service.SyncAsync(User05, Project01);
        Assert.AreEqual("jobId", actual);
    }

    [Test]
    public async Task SyncAsync_ObserversCanSyncResource()
    {
        // Setup
        var env = new TestEnvironment();

        // SUT
        string actual = await env.Service.SyncAsync(User01, Resource01);
        Assert.AreEqual("jobId", actual);
    }

    [Test]
    public async Task SyncAsync_ObserversCannotSyncProject()
    {
        // Setup
        var env = new TestEnvironment();

        // SUT
        await Assert.ThrowsAsync<ForbiddenException>(() => env.Service.SyncAsync(User02, Project01));
    }

    [Test]
    public async Task SyncAsync_NoArchivesAccess()
    {
        // Setup
        var env = new TestEnvironment();
        env.ParatextService.CanUserAuthenticateToPTArchivesAsync(User01).Returns(false);

        // SUT
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => env.Service.SyncAsync(User01, Project01));
    }

    [Test]
    public async Task SyncAsync_NoRegistryAccess()
    {
        // Setup
        var env = new TestEnvironment();
        env.ParatextService.CanUserAuthenticateToPTRegistryAsync(Arg.Any<UserSecret>()).Returns(false);

        // SUT
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => env.Service.SyncAsync(User01, Project01));
    }

    [Test]
    public async Task SyncAsync_TokensExpiredAccessingArchives()
    {
        // Setup
        var env = new TestEnvironment();
        env.ParatextService.CanUserAuthenticateToPTArchivesAsync(User01).Throws(new ParatextTokenExpiredException());

        // SUT
        await Assert.ThrowsAsync<ParatextTokenExpiredException>(() => env.Service.SyncAsync(User01, Project01));
    }

    [Test]
    public async Task SyncAsync_TokensExpiredAccessingRegistry()
    {
        // Setup
        var env = new TestEnvironment();
        env.ParatextService.CanUserAuthenticateToPTRegistryAsync(Arg.Any<UserSecret>())
            .Throws(new ParatextTokenExpiredException());

        // SUT
        await Assert.ThrowsAsync<ParatextTokenExpiredException>(() => env.Service.SyncAsync(User01, Project01));
    }

    [Test]
    public async Task SyncAsync_ProjectDoesNotExist()
    {
        // Setup
        var env = new TestEnvironment();

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() => env.Service.SyncAsync(User01, "invalid_project"));
    }

    [Test]
    public async Task SyncAsync_UserDoesNotExist()
    {
        // Setup
        var env = new TestEnvironment();
        await env.UserSecrets.DeleteAsync(User01);

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() => env.Service.SyncAsync(User01, Project01));
    }

    [Test]
    public async Task EnsureWritingSystemTagIsSetAsync_DoesNotUpdateIfNoChanges()
    {
        // Setup
        var env = new TestEnvironment();

        // SUT
        await env.Service.EnsureWritingSystemTagIsSetAsync(User01, Project01);

        // If the writing system tags are updated, the projects must be retrieved
        // We check that this is not called, to ensure that it was not updated
        await env.ParatextService.DidNotReceive().GetProjectsAsync(Arg.Any<UserSecret>());
    }

    [Test]
    public async Task EnsureWritingSystemTagIsSetAsync_DoesNotUpdateIfNotInRegistry()
    {
        // Setup
        var env = new TestEnvironment();
        IReadOnlyList<ParatextProject> ptProjects = Array.Empty<ParatextProject>();
        env.ParatextService.GetProjectsAsync(Arg.Any<UserSecret>()).Returns(Task.FromResult(ptProjects));

        // SUT
        await env.Service.EnsureWritingSystemTagIsSetAsync(User01, Project04);

        // Ensure that our mock GetProjectsAsync created above is called
        await env.ParatextService.Received(1).GetProjectsAsync(Arg.Any<UserSecret>());

        Assert.IsNull(env.GetProject(Project04).WritingSystem.Tag);
        Assert.IsNull(env.GetProject(Project04).TranslateConfig.Source.WritingSystem.Tag);
    }

    [Test]
    public async Task EnsureWritingSystemTagIsSetAsync_UpdatesTagsIfMissing()
    {
        // Setup
        const string languageTag01 = "languageTag01";
        const string languageTag02 = "languageTag02";
        var env = new TestEnvironment();
        IReadOnlyList<ParatextProject> ptProjects = new[]
        {
            new ParatextProject { ProjectId = Project04, LanguageTag = languageTag01 },
            new ParatextProject
            {
                ParatextId = env.GetProject(Project04).TranslateConfig.Source.ParatextId,
                LanguageTag = languageTag02,
            },
        };
        env.ParatextService.GetProjectsAsync(Arg.Any<UserSecret>()).Returns(Task.FromResult(ptProjects));

        // SUT
        await env.Service.EnsureWritingSystemTagIsSetAsync(User01, Project04);

        // Ensure that our mock GetProjectsAsync created above is called
        await env.ParatextService.Received(1).GetProjectsAsync(Arg.Any<UserSecret>());

        Assert.AreEqual(languageTag01, env.GetProject(Project04).WritingSystem.Tag);
        Assert.AreEqual(languageTag02, env.GetProject(Project04).TranslateConfig.Source.WritingSystem.Tag);
    }

    [Test]
    public async Task CreateAudioTimingData_CreatesTextAudioDoc()
    {
        var env = new TestEnvironment();
        const int book = 40;
        const int chapter = 1;
        var timingData = new List<AudioTiming>();
        const string audioUrl = "http://example.com/audio.mp3";
        string id = TextAudio.GetDocId(Project01, book, chapter);

        // Verify that the audio document does not exist in the project
        var project = env.GetProject(Project01);
        Assert.IsNull(project.Texts.Single(t => t.BookNum == book).Chapters.Single(c => c.Number == chapter).HasAudio);
        Assert.IsFalse(env.RealtimeService.GetRepository<TextAudio>().Contains(id));

        // SUT
        await env.Service.CreateAudioTimingData(User01, Project01, book, chapter, timingData, audioUrl);

        // Verify TextAudio document
        TextAudio textAudio = env.RealtimeService.GetRepository<TextAudio>().Get(id);
        Assert.AreEqual(User01, textAudio.OwnerRef);
        Assert.AreEqual(Project01, textAudio.ProjectRef);
        Assert.AreEqual(id, textAudio.DataId);
        Assert.AreEqual("audio/mp3", textAudio.MimeType);
        Assert.AreEqual(audioUrl, textAudio.AudioUrl);
        Assert.AreEqual(timingData, textAudio.Timings);

        // Verify project document
        project = env.GetProject(Project01);
        Assert.IsTrue(project.Texts.Single(t => t.BookNum == book).Chapters.Single(c => c.Number == chapter).HasAudio);
    }

    [Test]
    public async Task CreateAudioTimingData_ProjectMustExist()
    {
        var env = new TestEnvironment();
        const int book = 40;
        const int chapter = 1;
        var timingData = new List<AudioTiming>();
        const string audioUrl = "http://example.com/audio.mp3";

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.CreateAudioTimingData(User01, "invalid_project", book, chapter, timingData, audioUrl)
        );
    }

    [Test]
    public async Task CreateAudioTimingData_TranslatorsCannotUpload()
    {
        var env = new TestEnvironment();
        const int book = 40;
        const int chapter = 1;
        var timingData = new List<AudioTiming>();
        const string audioUrl = "http://example.com/audio.mp3";

        // SUT
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            env.Service.CreateAudioTimingData(User05, Project01, book, chapter, timingData, audioUrl)
        );
    }

    [Test]
    public async Task CreateAudioTimingData_CanUploadWithPermission()
    {
        var env = new TestEnvironment();
        const int book = 40;
        const int chapter = 1;
        var timingData = new List<AudioTiming>();
        const string audioUrl = "http://example.com/audio.mp3";

        // SUT
        await Assert.DoesNotThrowAsync(() =>
            env.Service.CreateAudioTimingData(User03, Project01, book, chapter, timingData, audioUrl)
        );
    }

    [Test]
    public async Task CreateAudioTimingData_UpdatesTextAudioDoc()
    {
        var env = new TestEnvironment();
        const int book = 41;
        const int chapter = 1;
        var timingData = new List<AudioTiming>
        {
            new AudioTiming
            {
                From = 0.1,
                TextRef = "MRK 1:1",
                To = 1.1,
            },
            new AudioTiming
            {
                From = 1.1,
                TextRef = "MRK 1:2",
                To = 2.2,
            },
        };
        const string audioUrl = "http://example.com/audio.mp3";
        string id = TextAudio.GetDocId(Project01, book, chapter);

        // Verify that the audio document exists in the project
        var project = env.GetProject(Project01);
        Assert.IsTrue(project.Texts.Single(t => t.BookNum == book).Chapters.Single(c => c.Number == chapter).HasAudio);
        Assert.IsTrue(env.RealtimeService.GetRepository<TextAudio>().Contains(id));

        // SUT
        await env.Service.CreateAudioTimingData(User01, Project01, book, chapter, timingData, audioUrl);

        // Verify updated TextAudio document
        TextAudio textAudio = env.RealtimeService.GetRepository<TextAudio>().Get(id);
        Assert.AreEqual("audio/mp3", textAudio.MimeType);
        Assert.AreEqual(audioUrl, textAudio.AudioUrl);
        Assert.AreEqual(timingData.Count, textAudio.Timings.Count);

        // Verify project document
        project = env.GetProject(Project01);
        Assert.IsTrue(project.Texts.Single(t => t.BookNum == book).Chapters.Single(c => c.Number == chapter).HasAudio);
    }

    [Test]
    public async Task DeleteAudioTimingData_DeletesTextAudioDoc()
    {
        var env = new TestEnvironment();
        const int book = 41;
        const int chapter = 1;
        string id = TextAudio.GetDocId(Project01, book, chapter);

        // Verify that the audio document exists in the project
        var project = env.GetProject(Project01);
        Assert.IsTrue(project.Texts.Single(t => t.BookNum == book).Chapters.Single(c => c.Number == chapter).HasAudio);
        Assert.IsTrue(env.RealtimeService.GetRepository<TextAudio>().Contains(id));

        // SUT
        await env.Service.DeleteAudioTimingData(User01, Project01, book, chapter);

        // Verify deletion of TextAudio document
        Assert.IsFalse(env.RealtimeService.GetRepository<TextAudio>().Contains(id));

        // Verify project document
        project = env.GetProject(Project01);
        Assert.IsFalse(project.Texts.Single(t => t.BookNum == book).Chapters.Single(c => c.Number == chapter).HasAudio);
    }

    [Test]
    public async Task DeleteAudioTimingData_ProjectMustExist()
    {
        var env = new TestEnvironment();
        const int book = 40;
        const int chapter = 1;

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.DeleteAudioTimingData(User01, "invalid_project", book, chapter)
        );
    }

    [Test]
    public async Task DeleteAudioTimingData_TextAudioDocMustExist()
    {
        var env = new TestEnvironment();
        const int book = 40;
        const int chapter = 1;

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.DeleteAudioTimingData(User01, Project01, book, chapter)
        );
    }

    [Test]
    public async Task DeleteAudioTimingData_TranslatorsCannotDelete()
    {
        var env = new TestEnvironment();
        const int book = 40;
        const int chapter = 1;

        // SUT
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            env.Service.DeleteAudioTimingData(User05, Project01, book, chapter)
        );
    }

    [Test]
    public async Task SetPreTranslate_RequiresSystemAdminOrServalAdmin()
    {
        var env = new TestEnvironment();
        // SUT 1
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            env.Service.SetPreTranslateAsync(User03, [SystemRole.User], Project01, false)
        );
        // SUT 2
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            env.Service.SetPreTranslateAsync(User03, [SystemRole.None], Project01, false)
        );
        // SUT 3
        await Assert.DoesNotThrowAsync(() =>
            env.Service.SetPreTranslateAsync(User03, [SystemRole.SystemAdmin], Project01, false)
        );
        // SUT 4
        await Assert.DoesNotThrowAsync(() =>
            env.Service.SetPreTranslateAsync(User03, [SystemRole.ServalAdmin], Project01, false)
        );
    }

    [Test]
    public async Task SetPreTranslate_Success()
    {
        var env = new TestEnvironment();

        Assert.That(env.GetProject(Project02).TranslateConfig.PreTranslate, Is.EqualTo(false));
        // SUT 1
        await env.Service.SetPreTranslateAsync(User01, [SystemRole.SystemAdmin], Project02, true);
        Assert.That(env.GetProject(Project02).TranslateConfig.PreTranslate, Is.EqualTo(true));

        Assert.That(env.GetProject(Project01).TranslateConfig.PreTranslate, Is.EqualTo(true));
        // SUT 2
        await env.Service.SetPreTranslateAsync(User01, [SystemRole.ServalAdmin], Project01, false);
        Assert.That(env.GetProject(Project01).TranslateConfig.PreTranslate, Is.EqualTo(false));
    }

    [Test]
    public async Task CreateAudioTimingData_CanDeleteWithPermission()
    {
        var env = new TestEnvironment();
        const int book = 40;
        const int chapter = 1;
        var timingData = new List<AudioTiming>();
        const string audioUrl = "http://example.com/audio.mp3";

        await env.Service.CreateAudioTimingData(User03, Project01, book, chapter, timingData, audioUrl);

        // SUT
        await Assert.DoesNotThrowAsync(() => env.Service.DeleteAudioTimingData(User03, Project01, book, chapter));
    }

    [Test]
    public async Task GetProjectIdFromParatextIdAsync_RequiresServalAdminOrSystemAdmin()
    {
        var env = new TestEnvironment();
        string? paratextId = env.GetProject(Project01).ParatextId;
        Assert.IsNotNull(paratextId, "setup");

        await Assert.ThrowsAsync<ForbiddenException>(() =>
            env.Service.GetProjectIdFromParatextIdAsync([SystemRole.User], paratextId!)
        );
        await Assert.DoesNotThrowAsync(() =>
            env.Service.GetProjectIdFromParatextIdAsync([SystemRole.SystemAdmin], paratextId!)
        );
        await Assert.DoesNotThrowAsync(() =>
            env.Service.GetProjectIdFromParatextIdAsync([SystemRole.ServalAdmin], paratextId!)
        );
    }

    [Test]
    public async Task GetProjectIdFromParatextIdAsync_ParatextIdRequired()
    {
        var env = new TestEnvironment();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            env.Service.GetProjectIdFromParatextIdAsync([SystemRole.ServalAdmin], "  ")
        );
    }

    [Test]
    public async Task GetProjectIdFromParatextIdAsync_ProjectMustExist()
    {
        var env = new TestEnvironment();
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.GetProjectIdFromParatextIdAsync([SystemRole.ServalAdmin], "missing-pt-id")
        );
    }

    [Test]
    public async Task GetProjectIdFromParatextIdAsync_ReturnsProjectId()
    {
        var env = new TestEnvironment();
        string? paratextId = env.GetProject(Project01).ParatextId;
        Assert.IsNotNull(paratextId, "setup");

        string projectId = await env.Service.GetProjectIdFromParatextIdAsync([SystemRole.ServalAdmin], paratextId!);

        Assert.AreEqual(Project01, projectId);
    }

    [Test]
    public async Task SetServalConfigAsync_AllowsNull()
    {
        var env = new TestEnvironment();

        // SUT
        await env.Service.SetServalConfigAsync(User01, [SystemRole.ServalAdmin], Project01, servalConfig: null);

        // Verify project document
        SFProject project = env.GetProject(Project01);
        Assert.IsNull(project.TranslateConfig.DraftConfig.ServalConfig);
    }

    [Test]
    public async Task SetServalConfigAsync_BlocksInvalidJson()
    {
        var env = new TestEnvironment();
        const string servalConfig = "this_is_not_json";

        // SUT
        await Assert.ThrowsAsync<JsonReaderException>(() =>
            env.Service.SetServalConfigAsync(User01, [SystemRole.ServalAdmin], Project01, servalConfig)
        );
    }

    [Test]
    public async Task SetServalConfigAsync_ChangesWhiteSpaceToNull()
    {
        var env = new TestEnvironment();
        const string servalConfig = "  ";

        // SUT
        await env.Service.SetServalConfigAsync(User01, [SystemRole.ServalAdmin], Project01, servalConfig);

        // Verify project document
        SFProject project = env.GetProject(Project01);
        Assert.IsNull(project.TranslateConfig.DraftConfig.ServalConfig);
    }

    [Test]
    public async Task SetServalConfigAsync_ProjectMustExist()
    {
        var env = new TestEnvironment();
        const string servalConfig = "{ config: true }";

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.SetServalConfigAsync(User01, [SystemRole.ServalAdmin], "invalid_project", servalConfig)
        );
    }

    [Test]
    public async Task SetServalConfigAsync_UpdatesProjectDocument()
    {
        var env = new TestEnvironment();
        const string servalConfig = "{ updatedConfig: true }";

        // Verify project document
        SFProject project = env.GetProject(Project01);
        Assert.IsNotNull(project.TranslateConfig.DraftConfig.ServalConfig);

        // SUT
        await env.Service.SetServalConfigAsync(User01, [SystemRole.ServalAdmin], Project01, servalConfig);

        // Verify project document
        project = env.GetProject(Project01);
        Assert.AreEqual(project.TranslateConfig.DraftConfig.ServalConfig, servalConfig);
    }

    [Test]
    public async Task SetServalConfigAsync_UserMustBeServalAdmin()
    {
        var env = new TestEnvironment();
        const string servalConfig = "{ config: true }";

        // SUT
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            env.Service.SetServalConfigAsync(User01, [SystemRole.User], Project01, servalConfig)
        );
    }

    [Test]
    public async Task SetDraftSourcesAsync_RequiresServalAdmin()
    {
        var env = new TestEnvironment();

        // SUT
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            env.Service.SetDraftSourcesAsync(
                User01,
                [SystemRole.User],
                Project01,
                ["paratext_" + Project02],
                ["paratext_" + Project03]
            )
        );
    }

    [Test]
    public async Task SetDraftSourcesAsync_UpdatesDraftingAndTrainingSourcesFromDatabase()
    {
        var env = new TestEnvironment();

        // SUT — ServalAdmin sets sources by Paratext ID; source projects already exist in the DB
        await env.Service.SetDraftSourcesAsync(
            User01,
            [SystemRole.ServalAdmin],
            Project01,
            draftingSourcesParatextIds: ["paratext_" + Project02],
            trainingSourcesParatextIds: ["paratext_" + Project03]
        );

        // Verify project document
        SFProject project = env.GetProject(Project01);
        Assert.That(project.TranslateConfig.DraftConfig.DraftingSources, Has.Count.EqualTo(1));
        Assert.That(
            project.TranslateConfig.DraftConfig.DraftingSources![0].ParatextId,
            Is.EqualTo("paratext_" + Project02)
        );
        Assert.That(project.TranslateConfig.DraftConfig.DraftingSources[0].ProjectRef, Is.EqualTo(Project02));
        Assert.That(project.TranslateConfig.DraftConfig.TrainingSources, Has.Count.EqualTo(1));
        Assert.That(
            project.TranslateConfig.DraftConfig.TrainingSources![0].ParatextId,
            Is.EqualTo("paratext_" + Project03)
        );
        Assert.That(project.TranslateConfig.DraftConfig.TrainingSources[0].ProjectRef, Is.EqualTo(Project03));

        // Verify Paratext credential lookup was never needed
        _ = env.ParatextService.DidNotReceive().GetProjectsAsync(Arg.Any<UserSecret>());
    }

    [Test]
    public async Task SetDraftSourcesAsync_ThrowsWhenSourceNotInDatabase()
    {
        var env = new TestEnvironment();

        // SUT — a Paratext ID that does not correspond to any SFProject in the DB
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.SetDraftSourcesAsync(
                User01,
                [SystemRole.ServalAdmin],
                Project01,
                draftingSourcesParatextIds: ["paratext_nonexistent"],
                trainingSourcesParatextIds: []
            )
        );
    }

    [Test]
    public async Task SetUsfmConfigAsync_UpdatesUsfmConfig()
    {
        var env = new TestEnvironment();
        SFProject project = env.GetProject(Project01);
        Assert.That(
            project.TranslateConfig.DraftConfig.UsfmConfig.ParagraphFormat,
            Is.EqualTo(ParagraphBreakFormatOptions.BestGuess)
        );
        Assert.That(
            project.TranslateConfig.DraftConfig.UsfmConfig.QuoteFormat,
            Is.EqualTo(QuoteStyleOptions.Denormalized)
        );

        // SUT
        DraftUsfmConfig config = new DraftUsfmConfig
        {
            ParagraphFormat = ParagraphBreakFormatOptions.Remove,
            QuoteFormat = QuoteStyleOptions.Normalized,
        };
        await env.Service.SetUsfmConfigAsync(User01, Project01, config);
        project = env.GetProject(Project01);
        Assert.That(
            project.TranslateConfig.DraftConfig.UsfmConfig.ParagraphFormat,
            Is.EqualTo(ParagraphBreakFormatOptions.Remove)
        );
        Assert.That(
            project.TranslateConfig.DraftConfig.UsfmConfig.QuoteFormat,
            Is.EqualTo(QuoteStyleOptions.Normalized)
        );
    }

    [Test]
    public async Task SetUsfmConfigAsync_ProjectMustExist()
    {
        var env = new TestEnvironment();
        DraftUsfmConfig config = new DraftUsfmConfig();

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.SetUsfmConfigAsync(User01, "invalid_project", config)
        );
    }

    [Test]
    public async Task SetUsfmConfigAsync_UserIsNotParatext()
    {
        var env = new TestEnvironment();
        DraftUsfmConfig config = new DraftUsfmConfig();

        // SUT
        await Assert.ThrowsAsync<ForbiddenException>(() => env.Service.SetUsfmConfigAsync(User02, Project01, config));
    }

    [Test]
    [Obsolete]
    public async Task AddChaptersAsync_BookMustBeInProject()
    {
        var env = new TestEnvironment();
        const int book = 42;
        int[] chapters = [3];

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.AddChaptersAsync(User01, Project01, book, chapters)
        );
    }

    [Test]
    [Obsolete]
    public async Task AddChaptersAsync_UserMustHaveBookPermission()
    {
        var env = new TestEnvironment();
        const int book = 40;
        int[] chapters = [3];

        // SUT
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            env.Service.AddChaptersAsync(User01, Project01, book, chapters)
        );
    }

    [Test]
    [Obsolete]
    public async Task AddChaptersAsync_Success()
    {
        var env = new TestEnvironment();
        const int book = 41;
        int[] chapters = [3];

        TextInfo text = env.GetProject(Project01).Texts.Single(t => t.BookNum == book);
        Assert.That(text.Chapters.Select(c => c.Number), Is.EquivalentTo(new[] { 1, 2 }));

        // SUT
        await env.Service.AddChaptersAsync(User01, Project01, book, chapters);
        text = env.GetProject(Project01).Texts.Single(t => t.BookNum == book);
        Assert.That(text.Chapters.Select(c => c.Number), Is.EquivalentTo(new[] { 1, 2, 3 }));
        Assert.That(text.Chapters.Single(c => c.Number == 3).Permissions[User01], Is.EqualTo(TextInfoPermission.Write));
    }

    [Test]
    [Obsolete]
    public async Task AddChaptersAsync_SuccessSkipsExistingChapters()
    {
        var env = new TestEnvironment();
        const int book = 41;
        int[] chapters = [2, 3];

        TextInfo text = env.GetProject(Project01).Texts.Single(t => t.BookNum == book);
        Assert.That(text.Chapters.Select(c => c.Number), Is.EquivalentTo(new[] { 1, 2 }));

        // SUT
        await env.Service.AddChaptersAsync(User01, Project01, book, chapters);
        text = env.GetProject(Project01).Texts.Single(t => t.BookNum == book);
        Assert.That(text.Chapters.Select(c => c.Number), Is.EquivalentTo(new[] { 1, 2, 3 }));
        Assert.That(text.Chapters.Single(c => c.Number == 1).Permissions, Is.Empty);
        Assert.That(text.Chapters.Single(c => c.Number == 2).Permissions, Is.Empty);
    }

    [Test]
    public async Task AddUserFeedbackAsync_Success()
    {
        var env = new TestEnvironment();
        var feedbackParams = new UserFeedbackParams
        {
            Type = FeedbackType.HowSfImpactedProject,
            Source = FeedbackSourcePage.GenerateDraftPage,
            Permission = FeedbackPermission.PublishPublic,
            Feedback = "Great feature!",
        };

        // SUT
        await env.Service.AddUserFeedbackAsync(User01, Project01, feedbackParams);

        UserFeedback userFeedback = env.UserFeedback.Query().Single();
        Assert.That(userFeedback.ProjectRef, Is.EqualTo(Project01));
        Assert.That(userFeedback.UserRef, Is.EqualTo(User01));
        Assert.That(userFeedback.Type, Is.EqualTo(FeedbackType.HowSfImpactedProject));
        Assert.That(userFeedback.Source, Is.EqualTo(FeedbackSourcePage.GenerateDraftPage));
        Assert.That(userFeedback.FeedbackPermission, Is.EqualTo(FeedbackPermission.PublishPublic));
        Assert.That(userFeedback.Feedback, Is.EqualTo("Great feature!"));
        Assert.That(userFeedback.DateSubmitted, Is.EqualTo(DateTime.UtcNow).Within(TimeSpan.FromMinutes(1)));
    }

    [Test]
    public async Task AddUserFeedbackAsync_SetsDraftFeedbackSubmissionDate()
    {
        var env = new TestEnvironment();
        var feedbackParams = new UserFeedbackParams
        {
            Type = FeedbackType.HowSfImpactedProject,
            Source = FeedbackSourcePage.GenerateDraftPage,
            Permission = FeedbackPermission.PublishPublic,
            Feedback = "Great feature!",
        };

        // SUT
        await env.Service.AddUserFeedbackAsync(User01, Project01, feedbackParams);

        SFProjectUserConfig userConfig = env
            .RealtimeService.GetRepository<SFProjectUserConfig>()
            .Query()
            .Single(c => c.Id == SFProjectUserConfig.GetDocId(Project01, User01));
        Assert.That(
            userConfig.DraftFeedbackSubmissionDate,
            Is.EqualTo(DateTime.UtcNow).Within(TimeSpan.FromMinutes(1))
        );
    }

    [Test]
    public async Task AddUserFeedbackAsync_OtherSource_DoesNotSetDraftFeedbackSubmissionDate()
    {
        var env = new TestEnvironment();
        var feedbackParams = new UserFeedbackParams
        {
            Type = FeedbackType.HowSfImpactedProject,
            Source = "other_page",
            Permission = FeedbackPermission.PublishPublic,
            Feedback = "Great feature!",
        };

        // SUT
        await env.Service.AddUserFeedbackAsync(User01, Project01, feedbackParams);

        SFProjectUserConfig userConfig = env
            .RealtimeService.GetRepository<SFProjectUserConfig>()
            .Query()
            .Single(c => c.Id == SFProjectUserConfig.GetDocId(Project01, User01));
        Assert.That(userConfig.DraftFeedbackSubmissionDate, Is.Null);
    }

    [Test]
    public async Task AddUserFeedbackAsync_EmptyProjectString_Success()
    {
        var env = new TestEnvironment();
        var feedbackParams = new UserFeedbackParams
        {
            Type = FeedbackType.HowSfImpactedProject,
            Source = FeedbackSourcePage.GenerateDraftPage,
            Permission = FeedbackPermission.PublishPublic,
            Feedback = "Great feature!",
        };

        // SUT
        await Assert.DoesNotThrowAsync(() => env.Service.AddUserFeedbackAsync(User01, string.Empty, feedbackParams));
    }

    [Test]
    public async Task AddUserFeedbackAsync_ProjectDoesNotExist()
    {
        var env = new TestEnvironment();
        var feedbackParams = new UserFeedbackParams
        {
            Type = FeedbackType.HowSfImpactedProject,
            Source = FeedbackSourcePage.GenerateDraftPage,
            Permission = FeedbackPermission.PublishPublic,
            Feedback = "Project does not exist.",
        };

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.AddUserFeedbackAsync(User01, "invalid_project", feedbackParams)
        );
    }

    [Test]
    public async Task AddUserFeedbackAsync_UserNotOnProject()
    {
        var env = new TestEnvironment();
        var feedbackParams = new UserFeedbackParams
        {
            Type = FeedbackType.HowSfImpactedProject,
            Source = FeedbackSourcePage.GenerateDraftPage,
            Permission = FeedbackPermission.PublishPublic,
            Feedback = "User not on project.",
        };

        // SUT
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            env.Service.AddUserFeedbackAsync(User04, Project01, feedbackParams)
        );
    }

    [Test]
    public async Task SetDraftAppliedAsync_BookMustBeInProject()
    {
        var env = new TestEnvironment();
        const int book = 39;
        const int chapter = 1;
        const bool draftApplied = true;
        const int lastVerse = 25;

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.SetDraftAppliedAsync(User01, Project01, book, chapter, draftApplied, lastVerse)
        );
    }

    [Test]
    public async Task SetDraftAppliedAsync_ChapterMustBeInBook()
    {
        var env = new TestEnvironment();
        const int book = 40;
        const int chapter = 2;
        const bool draftApplied = true;
        const int lastVerse = 25;

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.SetDraftAppliedAsync(User01, Project01, book, chapter, draftApplied, lastVerse)
        );
    }

    [Test]
    public async Task SetDraftAppliedAsync_ProjectMustExist()
    {
        var env = new TestEnvironment();
        const int book = 40;
        const int chapter = 1;
        const bool draftApplied = true;
        const int lastVerse = 25;

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.SetDraftAppliedAsync(User01, "invalid_project", book, chapter, draftApplied, lastVerse)
        );
    }

    [Test]
    public async Task SetDraftAppliedAsync_ProjectMustNotBeResource()
    {
        var env = new TestEnvironment();
        const int book = 40;
        const int chapter = 1;
        const bool draftApplied = true;
        const int lastVerse = 25;

        // SUT
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            env.Service.SetDraftAppliedAsync(User01, Resource01, book, chapter, draftApplied, lastVerse)
        );
    }

    [Test]
    public async Task SetDraftAppliedAsync_RequiresAtLeastBookPermission()
    {
        var env = new TestEnvironment();
        const int book = 40;
        const int chapter = 1;
        const bool draftApplied = true;
        const int lastVerse = 25;

        // Grant User01 write permission to the book
        await env
            .RealtimeService.GetRepository<SFProject>()
            .UpdateAsync(
                Project01,
                u =>
                    u.Set(
                        p => p.Texts[0].Permissions,
                        new Dictionary<string, string> { { User01, TextInfoPermission.Write } }
                    )
            );

        // SUT
        await env.Service.SetDraftAppliedAsync(User01, Project01, book, chapter, draftApplied, lastVerse);

        SFProject project = env.GetProject(Project01);
        Assert.IsTrue(project.Texts[0].Chapters[0].DraftApplied);
        Assert.IsTrue(project.Texts[0].Chapters[0].LastVerse == lastVerse);
    }

    [Test]
    public async Task SetDraftAppliedAsync_Success()
    {
        var env = new TestEnvironment();
        const int book = 40;
        const int chapter = 1;
        const bool draftApplied = true;
        const int lastVerse = 25;

        // Grant User01 write permission
        await env
            .RealtimeService.GetRepository<SFProject>()
            .UpdateAsync(
                Project01,
                u =>
                    u.Set(
                        p => p.Texts[0].Chapters[0].Permissions,
                        new Dictionary<string, string> { { User01, TextInfoPermission.Write } }
                    )
            );

        // SUT
        await env.Service.SetDraftAppliedAsync(User01, Project01, book, chapter, draftApplied, lastVerse);

        SFProject project = env.GetProject(Project01);
        Assert.IsTrue(project.Texts[0].Chapters[0].DraftApplied);
        Assert.IsTrue(project.Texts[0].Chapters[0].LastVerse == lastVerse);
    }

    [Test]
    public async Task SetDraftAppliedAsync_UserMustHaveParatextRole()
    {
        var env = new TestEnvironment();
        const int book = 40;
        const int chapter = 1;
        const bool draftApplied = true;
        const int lastVerse = 25;

        // SUT
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            env.Service.SetDraftAppliedAsync(User02, Project01, book, chapter, draftApplied, lastVerse)
        );
    }

    [Test]
    public async Task SetDraftAppliedAsync_UserMustHavePermissionRecord()
    {
        var env = new TestEnvironment();
        const int book = 40;
        const int chapter = 1;
        const bool draftApplied = true;
        const int lastVerse = 25;

        // SUT
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            env.Service.SetDraftAppliedAsync(User01, Project01, book, chapter, draftApplied, lastVerse)
        );
    }

    [Test]
    public async Task SetDraftAppliedAsync_UserMustHaveWritePermission()
    {
        var env = new TestEnvironment();
        const int book = 40;
        const int chapter = 1;
        const bool draftApplied = true;
        const int lastVerse = 25;

        // Grant User01 read permission
        await env
            .RealtimeService.GetRepository<SFProject>()
            .UpdateAsync(
                Project01,
                u =>
                    u.Set(
                        p => p.Texts[0].Chapters[0].Permissions,
                        new Dictionary<string, string> { { User01, TextInfoPermission.Read } }
                    )
            );

        // SUT
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            env.Service.SetDraftAppliedAsync(User01, Project01, book, chapter, draftApplied, lastVerse)
        );
    }

    [Test]
    public async Task SetIsValidAsync_BookMustBeInProject()
    {
        var env = new TestEnvironment();
        const int book = 39;
        const int chapter = 1;
        const bool isValid = true;

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.SetIsValidAsync(User01, Project01, book, chapter, isValid)
        );
    }

    [Test]
    public async Task SetIsValidAsync_ChapterMustBeInBook()
    {
        var env = new TestEnvironment();
        const int book = 40;
        const int chapter = 2;
        const bool isValid = true;

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.SetIsValidAsync(User01, Project01, book, chapter, isValid)
        );
    }

    [Test]
    public async Task SetIsValidAsync_ProjectMustExist()
    {
        var env = new TestEnvironment();
        const int book = 40;
        const int chapter = 1;
        const bool isValid = true;

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.SetIsValidAsync(User01, "invalid_project", book, chapter, isValid)
        );
    }

    [Test]
    public async Task SetIsValidAsync_ProjectMustNotBeResource()
    {
        var env = new TestEnvironment();
        const int book = 40;
        const int chapter = 1;
        const bool isValid = true;

        // SUT
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            env.Service.SetIsValidAsync(User01, Resource01, book, chapter, isValid)
        );
    }

    [Test]
    public async Task SetIsValidAsync_RequiresAtLeastBookPermission()
    {
        var env = new TestEnvironment();
        const int book = 40;
        const int chapter = 1;
        const bool isValid = true;

        // Grant User01 write permission
        await env
            .RealtimeService.GetRepository<SFProject>()
            .UpdateAsync(
                Project01,
                u =>
                    u.Set(
                        p => p.Texts[0].Permissions,
                        new Dictionary<string, string> { { User01, TextInfoPermission.Write } }
                    )
            );

        // SUT
        await env.Service.SetIsValidAsync(User01, Project01, book, chapter, isValid);

        Assert.IsTrue(env.GetProject(Project01).Texts[0].Chapters[0].IsValid);
    }

    [Test]
    public async Task SetIsValidAsync_Success()
    {
        var env = new TestEnvironment();
        const int book = 40;
        const int chapter = 1;
        const bool isValid = true;

        // Grant User01 write permission
        await env
            .RealtimeService.GetRepository<SFProject>()
            .UpdateAsync(
                Project01,
                u =>
                    u.Set(
                        p => p.Texts[0].Chapters[0].Permissions,
                        new Dictionary<string, string> { { User01, TextInfoPermission.Write } }
                    )
            );

        // SUT
        await env.Service.SetIsValidAsync(User01, Project01, book, chapter, isValid);

        Assert.IsTrue(env.GetProject(Project01).Texts[0].Chapters[0].IsValid);
    }

    [Test]
    public async Task SetIsValidAsync_UserMustHaveParatextRole()
    {
        var env = new TestEnvironment();
        const int book = 40;
        const int chapter = 1;
        const bool isValid = true;

        // SUT
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            env.Service.SetIsValidAsync(User02, Project01, book, chapter, isValid)
        );
    }

    [Test]
    public async Task SetIsValidAsync_UserMustHavePermissionRecord()
    {
        var env = new TestEnvironment();
        const int book = 40;
        const int chapter = 1;
        const bool isValid = true;

        // SUT
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            env.Service.SetIsValidAsync(User01, Project01, book, chapter, isValid)
        );
    }

    [Test]
    public async Task SetIsValidAsync_UserMustHaveWritePermission()
    {
        var env = new TestEnvironment();
        const int book = 40;
        const int chapter = 1;
        const bool isValid = true;

        // Grant User01 read permission
        await env
            .RealtimeService.GetRepository<SFProject>()
            .UpdateAsync(
                Project01,
                u =>
                    u.Set(
                        p => p.Texts[0].Chapters[0].Permissions,
                        new Dictionary<string, string> { { User01, TextInfoPermission.Read } }
                    )
            );

        // SUT
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            env.Service.SetIsValidAsync(User01, Project01, book, chapter, isValid)
        );
    }

    [Test]
    public async Task TransceleratorQuestionsAsync_Forbidden()
    {
        var env = new TestEnvironment();

        // SUT
        await Assert.ThrowsAsync<ForbiddenException>(() => env.Service.TransceleratorQuestionsAsync(User02, Project01));
    }

    [Test]
    public async Task TransceleratorQuestionsAsync_Success()
    {
        var env = new TestEnvironment();

        // SUT
        await env.Service.TransceleratorQuestionsAsync(User01, Project01);
        env.TransceleratorService.Received().Questions(Arg.Any<string>());
    }

    [Test]
    public async Task SetRoleProjectPermissionsAsync_AdminCannotGrantPermissionsTheyDoNotHave()
    {
        var env = new TestEnvironment();
        env.ProjectRights.HasPermissions(Arg.Is<SFProject>(p => p.Id == Project05), User01, Permissions).Returns(false);

        // SUT
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            env.Service.SetRoleProjectPermissionsAsync(User01, Project05, Role01, Permissions)
        );
    }

    [Test]
    public async Task SetRoleProjectPermissionsAsync_AdminHasPermission()
    {
        var env = new TestEnvironment();
        Project project = env.GetProject(Project05);
        Assert.AreEqual(0, project.RolePermissions.Count, "setup");

        // Admin can give a role question permission
        await env.Service.SetRoleProjectPermissionsAsync(User01, Project05, Role01, Permissions);
        project = env.GetProject(Project05);
        Assert.AreEqual(1, project.RolePermissions.Count);
        project.RolePermissions.TryGetValue(Role01, out string[] value);
        Assert.AreEqual(Permissions, value);

        // Admin can revoke permission, which removes the key value pair from the RolePermissions property
        await env.Service.SetRoleProjectPermissionsAsync(User01, Project05, Role01, []);
        project = env.GetProject(Project05);
        Assert.AreEqual(0, project.RolePermissions.Count);
    }

    [Test]
    public async Task SetRoleProjectPermissionsAsync_NonAdminDoesNotHavePermission()
    {
        var env = new TestEnvironment();
        Project project = env.GetProject(Project05);
        Assert.AreEqual(0, project.RolePermissions.Count, "setup");

        // SUT
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            env.Service.SetRoleProjectPermissionsAsync(User02, Project05, Role01, Permissions)
        );

        // Permissions are not updated
        project = env.GetProject(Project05);
        Assert.AreEqual(0, project.RolePermissions.Count);
    }

    [Test]
    public async Task SetUserProjectPermissionsAsync_AdminCannotGrantPermissionsTheyDoNotHave()
    {
        var env = new TestEnvironment();
        env.ProjectRights.HasPermissions(Arg.Is<SFProject>(p => p.Id == Project05), User01, Permissions).Returns(false);

        // SUT
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            env.Service.SetUserProjectPermissionsAsync(User01, Project05, User02, Permissions)
        );
    }

    [Test]
    public async Task SetUserProjectPermissionsAsync_AdminHasPermission()
    {
        var env = new TestEnvironment();
        Project project = env.GetProject(Project05);
        Assert.AreEqual(0, project.UserPermissions.Count, "setup");

        // Admin can give user question permission
        await env.Service.SetUserProjectPermissionsAsync(User01, Project05, User02, Permissions);
        project = env.GetProject(Project05);
        Assert.AreEqual(1, project.UserPermissions.Count);
        project.UserPermissions.TryGetValue(User02, out string[] value);
        Assert.AreEqual(Permissions, value);

        // Admin can revoke permission, which removes the key value pair from the UserPermissions property
        await env.Service.SetUserProjectPermissionsAsync(User01, Project05, User02, []);
        project = env.GetProject(Project05);
        Assert.AreEqual(0, project.UserPermissions.Count);
    }

    [Test]
    public async Task SetUserProjectPermissionsAsync_NonAdminDoesNotHavePermission()
    {
        var env = new TestEnvironment();
        Project project = env.GetProject(Project05);
        Assert.AreEqual(0, project.UserPermissions.Count, "setup");

        // SUT
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            env.Service.SetUserProjectPermissionsAsync(User02, Project05, User02, Permissions)
        );

        // Permissions are not updated
        project = env.GetProject(Project05);
        Assert.AreEqual(0, project.UserPermissions.Count);
    }

    [Test]
    public async Task GetEventMetrics_InvalidPageIndex()
    {
        var env = new TestEnvironment();

        // SUT
        await Assert.ThrowsAsync<FormatException>(() =>
            env.Service.GetEventMetricsAsync(
                User01,
                systemRoles: [SystemRole.User],
                Project01,
                scopes: null,
                eventTypes: null,
                pageIndex: -1,
                pageSize: 0
            )
        );
    }

    [Test]
    public async Task GetEventMetrics_InvalidPageSize()
    {
        var env = new TestEnvironment();

        // SUT
        await Assert.ThrowsAsync<FormatException>(() =>
            env.Service.GetEventMetricsAsync(
                User01,
                systemRoles: [SystemRole.User],
                Project01,
                scopes: null,
                eventTypes: null,
                pageIndex: 0,
                pageSize: 0
            )
        );
    }

    [Test]
    public async Task GetEventMetrics_InvalidProject()
    {
        var env = new TestEnvironment();

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.GetEventMetricsAsync(
                User01,
                systemRoles: [SystemRole.User],
                projectId: "invalid_project",
                scopes: null,
                eventTypes: null,
                pageIndex: 0,
                pageSize: 10
            )
        );
    }

    [Test]
    public async Task GetEventMetrics_ProjectAdmin()
    {
        var env = new TestEnvironment();
        var expected = new QueryResults<EventMetric> { Results = [new EventMetric()], UnpagedCount = 1 };
        env.EventMetricService.GetEventMetricsAsync(
                Project01,
                scopes: Arg.Is<EventScope[]?>(s => s[0] == EventScope.Checking),
                eventTypes: Arg.Is<string[]?>(s => s[0] == EventType01),
                pageIndex: 0,
                pageSize: 10
            )
            .Returns(expected);

        // SUT
        QueryResults<EventMetric> actual = await env.Service.GetEventMetricsAsync(
            User01,
            systemRoles: [SystemRole.User],
            Project01,
            scopes: [EventScope.Checking],
            eventTypes: [EventType01],
            pageIndex: 0,
            pageSize: 10
        );
        Assert.AreEqual(expected, actual);
        await env
            .EventMetricService.Received()
            .GetEventMetricsAsync(
                Project01,
                scopes: Arg.Is<EventScope[]?>(s => s[0] == EventScope.Checking),
                eventTypes: Arg.Is<string[]?>(s => s[0] == EventType01),
                pageIndex: 0,
                pageSize: 10
            );
    }

    [Test]
    public async Task GetEventMetrics_ServalAdmin()
    {
        var env = new TestEnvironment();
        var expected = new QueryResults<EventMetric> { Results = [new EventMetric()], UnpagedCount = 1 };
        env.EventMetricService.GetEventMetricsAsync(
                Project01,
                scopes: null,
                eventTypes: null,
                pageIndex: 0,
                pageSize: 10
            )
            .Returns(expected);

        // SUT
        QueryResults<EventMetric> actual = await env.Service.GetEventMetricsAsync(
            User06,
            systemRoles: [SystemRole.ServalAdmin],
            Project01,
            scopes: null,
            eventTypes: null,
            pageIndex: 0,
            pageSize: 10
        );
        Assert.AreEqual(expected, actual);
        await env
            .EventMetricService.Received()
            .GetEventMetricsAsync(Project01, scopes: null, eventTypes: null, pageIndex: 0, pageSize: 10);
    }

    [Test]
    public async Task GetEventMetrics_SystemAdmin()
    {
        var env = new TestEnvironment();
        var expected = new QueryResults<EventMetric> { Results = [new EventMetric()], UnpagedCount = 1 };
        env.EventMetricService.GetEventMetricsAsync(
                Project01,
                scopes: null,
                eventTypes: null,
                pageIndex: 0,
                pageSize: 10
            )
            .Returns(expected);

        // SUT
        QueryResults<EventMetric> actual = await env.Service.GetEventMetricsAsync(
            User06,
            systemRoles: [SystemRole.SystemAdmin],
            Project01,
            scopes: null,
            eventTypes: null,
            pageIndex: 0,
            pageSize: 10
        );
        Assert.AreEqual(expected, actual);
        await env
            .EventMetricService.Received()
            .GetEventMetricsAsync(Project01, scopes: null, eventTypes: null, pageIndex: 0, pageSize: 10);
    }

    [Test]
    public async Task GetEventMetrics_UserForbidden()
    {
        var env = new TestEnvironment();

        // SUT
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            env.Service.GetEventMetricsAsync(
                User05,
                systemRoles: [SystemRole.User],
                Project01,
                scopes: null,
                eventTypes: null,
                pageIndex: 0,
                pageSize: 10
            )
        );
    }

    [Test]
    public async Task GetSyncMetrics_InvalidPageIndex()
    {
        var env = new TestEnvironment();

        // SUT
        await Assert.ThrowsAsync<FormatException>(() =>
            env.Service.GetSyncMetricsAsync(
                User01,
                systemRoles: [SystemRole.User],
                Project01,
                pageIndex: -1,
                pageSize: 10
            )
        );
    }

    [Test]
    public async Task GetSyncMetrics_InvalidPageSize()
    {
        var env = new TestEnvironment();

        // SUT
        await Assert.ThrowsAsync<FormatException>(() =>
            env.Service.GetSyncMetricsAsync(
                User01,
                systemRoles: [SystemRole.User],
                Project01,
                pageIndex: 0,
                pageSize: 0
            )
        );
    }

    [Test]
    public async Task GetSyncMetrics_InvalidProject()
    {
        var env = new TestEnvironment();

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.GetSyncMetricsAsync(
                User01,
                systemRoles: [SystemRole.User],
                projectId: "invalid_project",
                pageIndex: 0,
                pageSize: 10
            )
        );
    }

    [Test]
    public async Task GetSyncMetrics_UserForbidden()
    {
        var env = new TestEnvironment();

        // SUT
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            env.Service.GetSyncMetricsAsync(
                User05,
                systemRoles: [SystemRole.User],
                Project01,
                pageIndex: 0,
                pageSize: 10
            )
        );
    }

    [Test]
    public async Task GetSyncMetrics_UserWithEditRightDoesNotSeeErrorDetails()
    {
        var env = new TestEnvironment();
        env.AddSyncMetrics();
        env.ProjectRights.HasRight(
                Arg.Is<SFProject>(p => p.Id == Project01),
                User02,
                SFProjectDomain.Texts,
                Operation.Edit
            )
            .Returns(true);

        // SUT
        QueryResults<SyncMetricsDisplay> actual = await env.Service.GetSyncMetricsAsync(
            User02,
            systemRoles: [SystemRole.User],
            Project01,
            pageIndex: 0,
            pageSize: 10
        );
        Assert.AreEqual(2, actual.UnpagedCount);
        Assert.IsTrue(actual.Results.All(r => r.ErrorDetails == null));
    }

    [Test]
    public async Task GetSyncMetrics_ServalAdminSeesErrorDetails()
    {
        var env = new TestEnvironment();
        env.AddSyncMetrics();

        // SUT
        QueryResults<SyncMetricsDisplay> actual = await env.Service.GetSyncMetricsAsync(
            User06,
            systemRoles: [SystemRole.ServalAdmin],
            Project01,
            pageIndex: 0,
            pageSize: 10
        );

        // Sorted by date queued descending, and only sync metrics for this project are returned
        Assert.AreEqual(2, actual.UnpagedCount);
        SyncMetricsDisplay[] results = [.. actual.Results];
        Assert.AreEqual("syncMetrics02", results[0].Id);
        Assert.AreEqual(SyncStatus.Failed, results[0].Status);
        Assert.AreEqual("An error occurred", results[0].ErrorDetails);
        Assert.AreEqual(User01, results[0].UserRef);
        Assert.AreEqual("syncMetrics01", results[1].Id);
    }

    [Test]
    public async Task GetSyncMetrics_SystemAdminSeesErrorDetails()
    {
        var env = new TestEnvironment();
        env.AddSyncMetrics();

        // SUT
        QueryResults<SyncMetricsDisplay> actual = await env.Service.GetSyncMetricsAsync(
            User06,
            systemRoles: [SystemRole.SystemAdmin],
            Project01,
            pageIndex: 0,
            pageSize: 10
        );
        Assert.AreEqual("An error occurred", actual.Results.First().ErrorDetails);
    }

    [Test]
    public async Task GetSyncMetrics_Pagination()
    {
        var env = new TestEnvironment();
        env.AddSyncMetrics();

        // SUT
        QueryResults<SyncMetricsDisplay> actual = await env.Service.GetSyncMetricsAsync(
            User06,
            systemRoles: [SystemRole.ServalAdmin],
            Project01,
            pageIndex: 1,
            pageSize: 1
        );
        Assert.AreEqual(2, actual.UnpagedCount);
        Assert.AreEqual(1, actual.Results.Count());
        Assert.AreEqual("syncMetrics01", actual.Results.First().Id);
    }

    [Test]
    public async Task SyncUserRoleAsync_DowngradesRole()
    {
        var env = new TestEnvironment();
        var user = env.GetProject(Project01).UserRoles[User01];
        Assert.AreEqual(SFProjectRole.Administrator, user);
        SFProject project = env.GetProject(Project01);
        Assert.IsFalse(
            project.ParatextUsers.Exists(u => u.Username == "User 01" && u.Role == SFProjectRole.Translator),
            "setup"
        );

        // SUT
        env.ParatextService.TryGetProjectRoleAsync(Arg.Any<UserSecret>(), Arg.Any<string>(), CancellationToken.None)
            .Returns(Task.FromResult(Attempt.Success(SFProjectRole.Translator)));
        await env.Service.SyncUserRoleAsync(User01, Project01);
        project = env.GetProject(Project01);
        user = project.UserRoles[User01];
        Assert.AreEqual(SFProjectRole.Translator, user);
        Assert.IsTrue(project.ParatextUsers.Exists(u => u.Username == "User 01" && u.Role == SFProjectRole.Translator));
        await env.SyncService.DidNotReceive().SyncAsync(Arg.Any<SyncConfig>());
    }

    [Test]
    public async Task SyncUserRoleAsync_ForbiddenError()
    {
        var env = new TestEnvironment();
        var user = env.GetProject(Project01).UserRoles[User01];
        Assert.AreEqual(SFProjectRole.Administrator, user);

        // SUT
        env.ParatextService.TryGetProjectRoleAsync(Arg.Any<UserSecret>(), Arg.Any<string>(), CancellationToken.None)
            .Returns(Task.FromResult(Attempt.Failure(SFProjectRole.Translator)));
        await Assert.ThrowsAsync<ForbiddenException>(async () =>
            await env.Service.SyncUserRoleAsync(User01, Project01)
        );
    }

    [Test]
    public async Task SyncUserRoleAsync_UpgradesRole()
    {
        var env = new TestEnvironment();
        var user = env.GetProject(Project01).UserRoles[User03];
        Assert.AreEqual(SFProjectRole.Consultant, user);
        SFProject project = env.GetProject(Project01);
        Assert.IsFalse(
            project.ParatextUsers.Exists(u => u.Username == "User 03" && u.Role == SFProjectRole.Translator),
            "setup"
        );

        // SUT
        env.ParatextService.TryGetProjectRoleAsync(Arg.Any<UserSecret>(), Arg.Any<string>(), CancellationToken.None)
            .Returns(Task.FromResult(Attempt.Success(SFProjectRole.Translator)));
        await env.Service.SyncUserRoleAsync(User03, Project01);
        project = env.GetProject(Project01);
        user = project.UserRoles[User03];
        Assert.AreEqual(SFProjectRole.Translator, user);
        Assert.IsTrue(project.ParatextUsers.Exists(u => u.Username == "User 03" && u.Role == SFProjectRole.Translator));
        await env.SyncService.Received().SyncAsync(Arg.Any<SyncConfig>());
    }

    [Test]
    public async Task GetProjectProgressAsync_UserNotOnProject_Forbidden()
    {
        var env = new TestEnvironment();
        await Assert.ThrowsAsync<ForbiddenException>(() => env.Service.GetProjectProgressAsync(User04, Project01));
    }

    [Test]
    public async Task GetProjectProgressAsync_UserOnProject_ReturnsCalculatedProgress()
    {
        var env = new TestEnvironment();
        BookProgress[] progress =
        [
            new BookProgress
            {
                BookId = "RUT",
                Verses = 85,
                BlankVerses = 12,
            },
        ];
        env.TextProgressService.GetBookProgressAsync(Project01, Arg.Any<ScrVers>()).Returns(Task.FromResult(progress));

        Assert.That(await env.Service.GetProjectProgressAsync(User01, Project01), Is.EqualTo(progress));
    }

    [Test]
    public async Task GetProjectProgressAsync_UsesTheProjectVersification()
    {
        var env = new TestEnvironment();
        env.ParatextService.GetProjectVersification(Arg.Any<string>()).Returns(ScrVers.Original);

        await env.Service.GetProjectProgressAsync(User01, Project01);

        env.ParatextService.Received().GetProjectVersification(env.GetProject(Project01).ParatextId);
        await env.TextProgressService.Received().GetBookProgressAsync(Project01, ScrVers.Original);
    }

    [Test]
    public async Task GetProjectProgressAsync_NoLocalRepository_UsesTheDefaultVersification()
    {
        var env = new TestEnvironment();
        env.ParatextService.GetProjectVersification(Arg.Any<string>()).ReturnsNull();

        await env.Service.GetProjectProgressAsync(User01, Project01);

        await env.TextProgressService.Received().GetBookProgressAsync(Project01, VerseRef.defaultVersification);
    }

    [Test]
    public async Task UpdateProjectReferencesAsync_NoMatchingSources()
    {
        var env = new TestEnvironment();

        // SUT
        await env.Service.UpdateProjectReferencesAsync(Project01, new ParatextSettings());
        Assert.That(env.RealtimeService.GetRepository<SFProject>().EntitiesUpdated, Is.False);
    }

    [Test]
    public async Task UpdateProjectReferencesAsync_Success()
    {
        var env = new TestEnvironment();
        const string willNotChange = "will_not_change";
        var paratextSettings = new ParatextSettings
        {
            FullName = "new_name",
            IsRightToLeft = true,
            LanguageRegion = "new_region",
            LanguageScript = "new_script",
            LanguageTag = "new_tag",
        };

        // Configure every place a source can be used
        await env
            .RealtimeService.GetRepository<SFProject>()
            .UpdateAsync(
                Project02,
                u =>
                    u.Set(
                        p => p.TranslateConfig.Source,
                        new TranslateSource
                        {
                            ProjectRef = Project01,
                            ParatextId = willNotChange,
                            IsRightToLeft = false,
                            Name = "old_name",
                            WritingSystem =
                            {
                                Region = "old_region",
                                Script = "old_script",
                                Tag = "old_tag",
                            },
                        }
                    )
            );
        await env
            .RealtimeService.GetRepository<SFProject>()
            .UpdateAsync(
                Project03,
                u =>
                    u.Set(
                        p => p.TranslateConfig.DraftConfig.DraftingSources,
                        [
                            new TranslateSource
                            {
                                ProjectRef = Project01,
                                ParatextId = willNotChange,
                                IsRightToLeft = false,
                                Name = "old_name",
                                WritingSystem =
                                {
                                    Region = "old_region",
                                    Script = "old_script",
                                    Tag = "old_tag",
                                },
                            },
                            new TranslateSource
                            {
                                ProjectRef = Project02,
                                ParatextId = willNotChange,
                                IsRightToLeft = false,
                                Name = willNotChange,
                                WritingSystem =
                                {
                                    Region = willNotChange,
                                    Script = willNotChange,
                                    Tag = willNotChange,
                                },
                            },
                        ]
                    )
            );
        await env
            .RealtimeService.GetRepository<SFProject>()
            .UpdateAsync(
                Project04,
                u =>
                    u.Set(
                        p => p.TranslateConfig.DraftConfig.TrainingSources,
                        [
                            new TranslateSource
                            {
                                ProjectRef = Project01,
                                ParatextId = willNotChange,
                                IsRightToLeft = false,
                                Name = "old_name",
                                WritingSystem =
                                {
                                    Region = "old_region",
                                    Script = "old_script",
                                    Tag = "old_tag",
                                },
                            },
                            new TranslateSource
                            {
                                ProjectRef = Project02,
                                ParatextId = willNotChange,
                                IsRightToLeft = false,
                                Name = willNotChange,
                                WritingSystem =
                                {
                                    Region = willNotChange,
                                    Script = willNotChange,
                                    Tag = willNotChange,
                                },
                            },
                        ]
                    )
            );
        env.RealtimeService.GetRepository<SFProject>().EntitiesUpdated = false;

        // SUT
        await env.Service.UpdateProjectReferencesAsync(Project01, paratextSettings);

        Assert.That(env.RealtimeService.GetRepository<SFProject>().EntitiesUpdated, Is.True);
        TranslateSource firstSource = env
            .RealtimeService.GetRepository<SFProject>()
            .Get(Project02)
            .TranslateConfig.Source;
        Assert.That(firstSource.ParatextId, Is.EqualTo(willNotChange));
        Assert.That(firstSource.Name, Is.EqualTo(paratextSettings.FullName));
        Assert.That(firstSource.IsRightToLeft, Is.EqualTo(paratextSettings.IsRightToLeft));
        Assert.That(firstSource.WritingSystem.Region, Is.EqualTo(paratextSettings.LanguageRegion));
        Assert.That(firstSource.WritingSystem.Script, Is.EqualTo(paratextSettings.LanguageScript));
        Assert.That(firstSource.WritingSystem.Tag, Is.EqualTo(paratextSettings.LanguageTag));

        TranslateSource secondSource = env
            .RealtimeService.GetRepository<SFProject>()
            .Get(Project03)
            .TranslateConfig.DraftConfig.DraftingSources.Single(s => s.ProjectRef == Project01);
        Assert.That(secondSource.ParatextId, Is.EqualTo(willNotChange));
        Assert.That(secondSource.Name, Is.EqualTo(paratextSettings.FullName));
        Assert.That(secondSource.IsRightToLeft, Is.EqualTo(paratextSettings.IsRightToLeft));
        Assert.That(secondSource.WritingSystem.Region, Is.EqualTo(paratextSettings.LanguageRegion));
        Assert.That(secondSource.WritingSystem.Script, Is.EqualTo(paratextSettings.LanguageScript));
        Assert.That(secondSource.WritingSystem.Tag, Is.EqualTo(paratextSettings.LanguageTag));

        TranslateSource secondUnchangedSource = env
            .RealtimeService.GetRepository<SFProject>()
            .Get(Project03)
            .TranslateConfig.DraftConfig.DraftingSources.Single(s => s.ProjectRef == Project02);
        Assert.That(secondUnchangedSource.ParatextId, Is.EqualTo(willNotChange));
        Assert.That(secondUnchangedSource.Name, Is.EqualTo(willNotChange));
        Assert.That(secondUnchangedSource.IsRightToLeft, Is.False);
        Assert.That(secondUnchangedSource.WritingSystem.Region, Is.EqualTo(willNotChange));
        Assert.That(secondUnchangedSource.WritingSystem.Script, Is.EqualTo(willNotChange));
        Assert.That(secondUnchangedSource.WritingSystem.Tag, Is.EqualTo(willNotChange));

        TranslateSource thirdSource = env
            .RealtimeService.GetRepository<SFProject>()
            .Get(Project04)
            .TranslateConfig.DraftConfig.TrainingSources.Single(s => s.ProjectRef == Project01);
        Assert.That(thirdSource.ParatextId, Is.EqualTo(willNotChange));
        Assert.That(thirdSource.Name, Is.EqualTo(paratextSettings.FullName));
        Assert.That(thirdSource.IsRightToLeft, Is.EqualTo(paratextSettings.IsRightToLeft));
        Assert.That(thirdSource.WritingSystem.Region, Is.EqualTo(paratextSettings.LanguageRegion));
        Assert.That(thirdSource.WritingSystem.Script, Is.EqualTo(paratextSettings.LanguageScript));
        Assert.That(thirdSource.WritingSystem.Tag, Is.EqualTo(paratextSettings.LanguageTag));

        TranslateSource thirdUnchangedSource = env
            .RealtimeService.GetRepository<SFProject>()
            .Get(Project04)
            .TranslateConfig.DraftConfig.TrainingSources.Single(s => s.ProjectRef == Project02);
        Assert.That(thirdUnchangedSource.ParatextId, Is.EqualTo(willNotChange));
        Assert.That(thirdUnchangedSource.Name, Is.EqualTo(willNotChange));
        Assert.That(thirdUnchangedSource.IsRightToLeft, Is.False);
        Assert.That(thirdUnchangedSource.WritingSystem.Region, Is.EqualTo(willNotChange));
        Assert.That(thirdUnchangedSource.WritingSystem.Script, Is.EqualTo(willNotChange));
        Assert.That(thirdUnchangedSource.WritingSystem.Tag, Is.EqualTo(willNotChange));
    }

    [Test]
    public async Task EnsureUserCanApplyDraftToProjectAsync_Administrator()
    {
        var env = new TestEnvironment();

        // SUT
        await env.Service.EnsureUserCanApplyDraftToProjectAsync(User01, Project01, "MAT");
    }

    [Test]
    public async Task EnsureUserCanApplyDraftToProjectAsync_Consultant()
    {
        var env = new TestEnvironment();

        // SUT
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            env.Service.EnsureUserCanApplyDraftToProjectAsync(User03, Project01, "MAT")
        );
    }

    [Test]
    public async Task EnsureUserCanApplyDraftToProjectAsync_InvalidTargetProject()
    {
        var env = new TestEnvironment();

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.EnsureUserCanApplyDraftToProjectAsync(User01, "invalid_project", "MAT")
        );
    }

    [Test]
    public async Task EnsureUserCanApplyDraftToProjectAsync_InvalidUser()
    {
        var env = new TestEnvironment();

        // SUT
        await Assert.ThrowsAsync<DataNotFoundException>(() =>
            env.Service.EnsureUserCanApplyDraftToProjectAsync("invalid_user", Project01, "MAT")
        );
    }

    [Test]
    public async Task EnsureUserCanApplyDraftToProjectAsync_TranslatorWithEditPermission()
    {
        var env = new TestEnvironment();
        const string paratextId = "paratext_" + Project01;
        const string scriptureRange = "MAT";
        env.ParatextService.UserCanEdit(Arg.Any<UserSecret>(), paratextId, scriptureRange).Returns(true);

        // SUT
        await env.Service.EnsureUserCanApplyDraftToProjectAsync(User05, Project01, "MAT");
    }

    [Test]
    public async Task EnsureUserCanApplyDraftToProjectAsync_TranslatorWithoutEditPermission()
    {
        var env = new TestEnvironment();
        const string paratextId = "paratext_" + Project01;
        const string scriptureRange = "MAT";
        env.ParatextService.UserCanEdit(Arg.Any<UserSecret>(), paratextId, scriptureRange).Returns(false);

        // SUT
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            env.Service.EnsureUserCanApplyDraftToProjectAsync(User05, Project01, scriptureRange)
        );
    }

    [Test]
    public async Task SetAvailableDraftingEnginesAsync_RequiresSystemAdminOrServalAdmin()
    {
        var env = new TestEnvironment();

        // SUT 1
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            env.Service.SetAvailableDraftingEnginesAsync(User01, [SystemRole.User], Project01, [DraftingEngine.Nmt])
        );

        // SUT 2
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            env.Service.SetAvailableDraftingEnginesAsync(User01, [SystemRole.None], Project01, [DraftingEngine.Nmt])
        );

        // SUT 3
        await Assert.DoesNotThrowAsync(() =>
            env.Service.SetAvailableDraftingEnginesAsync(
                User01,
                [SystemRole.SystemAdmin],
                Project01,
                [DraftingEngine.Nmt]
            )
        );

        // SUT 4
        await Assert.DoesNotThrowAsync(() =>
            env.Service.SetAvailableDraftingEnginesAsync(
                User01,
                [SystemRole.ServalAdmin],
                Project01,
                [DraftingEngine.Nmt]
            )
        );
    }

    [Test]
    public async Task SetAvailableDraftingEnginesAsync_Success()
    {
        var env = new TestEnvironment();

        Assert.That(env.GetProject(Project01).TranslateConfig.DraftConfig.AvailableDraftingEngines, Is.Null);

        // SUT
        await env.Service.SetAvailableDraftingEnginesAsync(
            User01,
            [SystemRole.SystemAdmin],
            Project01,
            [DraftingEngine.Nmt]
        );
        Assert.That(
            env.GetProject(Project01).TranslateConfig.DraftConfig.AvailableDraftingEngines,
            Is.EqualTo([nameof(DraftingEngine.Nmt)])
        );
    }

    [Test]
    public async Task SetDraftingEngineAsync_RequiresTranslatorOrProjectAdminOrSystemAdminOrServalAdmin()
    {
        var env = new TestEnvironment();

        // SUT 1
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            env.Service.SetDraftingEngineAsync(User02, [SystemRole.User], Project01, DraftingEngine.Nmt)
        );

        // SUT 2
        await Assert.ThrowsAsync<ForbiddenException>(() =>
            env.Service.SetDraftingEngineAsync(User03, [SystemRole.User], Project01, DraftingEngine.Nmt)
        );

        // SUT 3
        await Assert.DoesNotThrowAsync(() =>
            env.Service.SetDraftingEngineAsync(User01, [SystemRole.User], Project01, DraftingEngine.Nmt)
        );

        // SUT 4
        await Assert.DoesNotThrowAsync(() =>
            env.Service.SetDraftingEngineAsync(User05, [SystemRole.User], Project01, DraftingEngine.Nmt)
        );

        // SUT 5
        await Assert.DoesNotThrowAsync(() =>
            env.Service.SetDraftingEngineAsync(User02, [SystemRole.SystemAdmin], Project01, DraftingEngine.Nmt)
        );

        // SUT 6
        await Assert.DoesNotThrowAsync(() =>
            env.Service.SetDraftingEngineAsync(User02, [SystemRole.ServalAdmin], Project01, DraftingEngine.Nmt)
        );
    }

    [Test]
    public async Task SetDraftingEngineAsync_Success()
    {
        var env = new TestEnvironment();

        Assert.That(env.GetProject(Project01).TranslateConfig.DraftConfig.DraftingEngine, Is.Null);

        // SUT
        await env.Service.SetDraftingEngineAsync(User01, [SystemRole.User], Project01, DraftingEngine.Nmt);
        Assert.That(
            env.GetProject(Project01).TranslateConfig.DraftConfig.DraftingEngine,
            Is.EqualTo(nameof(DraftingEngine.Nmt))
        );
    }

    private class TestEnvironment
    {
        public static readonly Uri WebsiteUrl = new Uri("http://localhost/", UriKind.Absolute);
        public readonly Dictionary<string, string> UserIdsToParatextUsernames = new Dictionary<string, string>
        {
            { User01, "User 01" },
            { User02, "User 02" },
            { User03, "User 03" },
            { User05, "User 05" },
        };

        public TestEnvironment()
        {
            RealtimeService = new SFMemoryRealtimeService();
            RealtimeService.AddRepository(
                "users",
                OTType.Json0,
                new MemoryRepository<User>([
                    new User
                    {
                        Id = User01,
                        Email = "user01@example.com",
                        ParatextId = "pt-user01",
                        Name = "User 01",
                        Roles = [SystemRole.User],
                        Sites = new Dictionary<string, Site>
                        {
                            {
                                SiteId,
                                new Site { Projects = { Project01, Project03, SourceOnly } }
                            },
                        },
                    },
                    new User
                    {
                        Id = User02,
                        Email = "user02@example.com",
                        ParatextId = "pt-user02",
                        Name = "User 02",
                        Roles = [SystemRole.User],
                        Sites = new Dictionary<string, Site>
                        {
                            {
                                SiteId,
                                new Site { Projects = { Project01, Project02, Project03, Project04, Project06 } }
                            },
                        },
                    },
                    new User
                    {
                        Id = User03,
                        Email = "user03@example.com",
                        ParatextId = "pt-user03",
                        Name = "User 03",
                        Roles = [SystemRole.User],
                        Sites = new Dictionary<string, Site>
                        {
                            {
                                SiteId,
                                new Site { Projects = [Project01] }
                            },
                        },
                    },
                    new User
                    {
                        Id = User04,
                        Email = "user04@example.com",
                        Roles = [SystemRole.SystemAdmin],
                        Name = "User 04",
                        Sites = new Dictionary<string, Site> { { SiteId, new Site() } },
                    },
                    new User
                    {
                        Id = LinkExpiredUser,
                        Email = "expired@example.com",
                        Roles = [SystemRole.User],
                        Sites = new Dictionary<string, Site> { { SiteId, new Site() } },
                    },
                    new User
                    {
                        Id = User05,
                        Email = "user05@example.com",
                        ParatextId = "pt-user05",
                        Name = "user05@example.com",
                        Roles = [SystemRole.User],
                        Sites = new Dictionary<string, Site>
                        {
                            {
                                SiteId,
                                new Site { Projects = { Project01, Project02 } }
                            },
                        },
                    },
                    new User
                    {
                        Id = User06,
                        Email = "user06@example.com",
                        Roles = [SystemRole.User],
                        Name = "User 06",
                        Sites = new Dictionary<string, Site>
                        {
                            {
                                SiteId,
                                new Site { Projects = { Project01 } }
                            },
                        },
                    },
                    new User
                    {
                        Id = User07,
                        Email = "user07@example.com",
                        Roles = [SystemRole.SystemAdmin],
                        Name = "User 07",
                        Sites = new Dictionary<string, Site>
                        {
                            {
                                SiteId,
                                new Site { Projects = { Project06 } }
                            },
                        },
                    },
                ])
            );
            RealtimeService.AddRepository(
                "sf_projects",
                OTType.Json0,
                new MemoryRepository<SFProject>([
                    new SFProject
                    {
                        Id = Project01,
                        ParatextId = "paratext_" + Project01,
                        Name = "project01",
                        ShortName = "P01",
                        TranslateConfig = new TranslateConfig
                        {
                            PreTranslate = true,
                            Source = new TranslateSource
                            {
                                ProjectRef = Resource01,
                                ParatextId = Resource01PTId,
                                Name = "resource project",
                                ShortName = "RES",
                                WritingSystem = new WritingSystem { Tag = "qaa" },
                            },
                            DraftConfig = new DraftConfig
                            {
                                UsfmConfig = new DraftUsfmConfig(),
                                ServalConfig = "{ existingConfig: true }",
                            },
                        },
                        CheckingConfig = new CheckingConfig { CheckingEnabled = true },
                        UserRoles = new Dictionary<string, string>
                        {
                            { User01, SFProjectRole.Administrator },
                            { User02, SFProjectRole.CommunityChecker },
                            { User03, SFProjectRole.Consultant },
                            { User05, SFProjectRole.Translator },
                            { User06, SFProjectRole.Viewer },
                        },
                        RolePermissions =
                        {
                            {
                                SFProjectRole.Viewer,
                                [SFProjectRights.JoinRight(SFProjectDomain.UserInvites, Operation.Create)]
                            },
                        },
                        UserPermissions = new Dictionary<string, string[]>
                        {
                            {
                                User03,
                                [
                                    SFProjectRights.JoinRight(SFProjectDomain.TextAudio, Operation.Create),
                                    SFProjectRights.JoinRight(SFProjectDomain.TextAudio, Operation.Delete),
                                ]
                            },
                            { User05, [] },
                        },
                        Texts =
                        {
                            new TextInfo
                            {
                                BookNum = 40,
                                Chapters =
                                {
                                    new Chapter
                                    {
                                        Number = 1,
                                        LastVerse = 3,
                                        IsValid = true,
                                        Permissions = [],
                                    },
                                },
                            },
                            new TextInfo
                            {
                                BookNum = 41,
                                Chapters =
                                {
                                    new Chapter
                                    {
                                        Number = 1,
                                        LastVerse = 3,
                                        IsValid = true,
                                        Permissions = [],
                                        HasAudio = true,
                                    },
                                    new Chapter
                                    {
                                        Number = 2,
                                        LastVerse = 3,
                                        IsValid = true,
                                        Permissions = [],
                                    },
                                },
                                Permissions = { { User01, TextInfoPermission.Write } },
                            },
                        },
                        WritingSystem = new WritingSystem { Tag = "qaa" },
                        ParatextUsers =
                        {
                            new ParatextUserProfile
                            {
                                SFUserId = User01,
                                Username = "User 01",
                                Role = SFProjectRole.Administrator,
                                OpaqueUserId = "syncuser01",
                            },
                            new ParatextUserProfile
                            {
                                SFUserId = User03,
                                Username = "User 03",
                                OpaqueUserId = "syncuser03",
                                Role = SFProjectRole.Consultant,
                            },
                            new ParatextUserProfile
                            {
                                SFUserId = User05,
                                Username = "User 05",
                                OpaqueUserId = "syncuser05",
                                Role = SFProjectRole.Translator,
                            },
                        },
                    },
                    new SFProject
                    {
                        Id = Project02,
                        Name = "project02",
                        ShortName = "P02",
                        ParatextId = "paratext_" + Project02,
                        CheckingConfig = new CheckingConfig { CheckingEnabled = true },
                        RolePermissions =
                        {
                            {
                                SFProjectRole.CommunityChecker,
                                [SFProjectRights.JoinRight(SFProjectDomain.UserInvites, Operation.Create)]
                            },
                        },
                        UserRoles =
                        {
                            { User02, SFProjectRole.Administrator },
                            { User04, SFProjectRole.CommunityChecker },
                        },
                        ParatextUsers =
                        {
                            new ParatextUserProfile
                            {
                                SFUserId = User02,
                                Username = "User 02",
                                Role = SFProjectRole.Administrator,
                                OpaqueUserId = "syncuser02",
                            },
                            new ParatextUserProfile
                            {
                                SFUserId = string.Empty,
                                Username = "User 01",
                                OpaqueUserId = "syncuser01",
                            },
                            new ParatextUserProfile
                            {
                                Username = "User 05",
                                Role = SFProjectRole.Translator,
                                OpaqueUserId = "syncuser05",
                            },
                        },
                    },
                    new SFProject
                    {
                        Id = Project03,
                        Name = "project03",
                        ShortName = "P03",
                        ParatextId = "paratext_" + Project03,
                        CheckingConfig = new CheckingConfig { CheckingEnabled = true },
                        TranslateConfig =
                        {
                            Source = new TranslateSource
                            {
                                ProjectRef = SourceOnly,
                                ParatextId = "pt_source_no_suggestions",
                                Name = "Source Only Project",
                            },
                        },
                        RolePermissions =
                        {
                            {
                                SFProjectRole.CommunityChecker,
                                [SFProjectRights.JoinRight(SFProjectDomain.UserInvites, Operation.Create)]
                            },
                        },
                        UserRoles =
                        {
                            { User01, SFProjectRole.Administrator },
                            { User02, SFProjectRole.CommunityChecker },
                        },
                    },
                    new SFProject
                    {
                        Id = Project04,
                        Name = "project04",
                        ParatextId = "paratext_" + Project04,
                        TranslateConfig = new TranslateConfig
                        {
                            Source = new TranslateSource { ProjectRef = "Invalid_Source", ParatextId = "P04" },
                        },
                        RolePermissions =
                        {
                            {
                                SFProjectRole.Viewer,
                                [SFProjectRights.JoinRight(SFProjectDomain.UserInvites, Operation.Create)]
                            },
                        },
                        UserRoles =
                        {
                            { User01, SFProjectRole.CommunityChecker },
                            { User02, SFProjectRole.Administrator },
                        },
                    },
                    new SFProject
                    {
                        Id = Project05,
                        ParatextId = "paratext_" + Project05,
                        Name = "Project05",
                        ShortName = "P05",
                        TranslateConfig = new TranslateConfig
                        {
                            Source = new TranslateSource
                            {
                                ProjectRef = Resource01,
                                ParatextId = Resource01PTId,
                                Name = "resource project",
                                ShortName = "RES",
                                WritingSystem = new WritingSystem { Tag = "qaa" },
                            },
                        },
                        CheckingConfig = new CheckingConfig { CheckingEnabled = true },
                        UserRoles = new Dictionary<string, string>
                        {
                            { User01, SFProjectRole.Administrator },
                            { User02, SFProjectRole.CommunityChecker },
                        },
                        Texts =
                        {
                            new TextInfo
                            {
                                BookNum = 40,
                                Chapters =
                                {
                                    new Chapter
                                    {
                                        Number = 1,
                                        LastVerse = 3,
                                        IsValid = true,
                                        Permissions = [],
                                    },
                                },
                            },
                            new TextInfo
                            {
                                BookNum = 41,
                                Chapters =
                                {
                                    new Chapter
                                    {
                                        Number = 1,
                                        LastVerse = 3,
                                        IsValid = true,
                                        Permissions = [],
                                    },
                                    new Chapter
                                    {
                                        Number = 2,
                                        LastVerse = 3,
                                        IsValid = true,
                                        Permissions = [],
                                    },
                                },
                            },
                        },
                    },
                    new SFProject
                    {
                        Id = Project06,
                        Name = "project06",
                        ParatextId = "paratext_" + Project06,
                        CheckingConfig = new CheckingConfig { CheckingEnabled = false },
                        RolePermissions =
                        {
                            {
                                SFProjectRole.CommunityChecker,
                                [SFProjectRights.JoinRight(SFProjectDomain.UserInvites, Operation.Create)]
                            },
                        },
                        UserRoles =
                        {
                            { User01, SFProjectRole.CommunityChecker },
                            { User02, SFProjectRole.CommunityChecker },
                            { User07, SFProjectRole.Administrator },
                        },
                    },
                    new SFProject
                    {
                        Id = Resource01,
                        ParatextId = Resource01PTId,
                        Name = "resource project",
                        ShortName = "RES",
                        Texts =
                        {
                            new TextInfo
                            {
                                BookNum = 40,
                                Chapters =
                                {
                                    new Chapter
                                    {
                                        Number = 1,
                                        LastVerse = 3,
                                        IsValid = true,
                                        Permissions = [],
                                    },
                                },
                            },
                            new TextInfo
                            {
                                BookNum = 41,
                                Chapters =
                                {
                                    new Chapter
                                    {
                                        Number = 1,
                                        LastVerse = 3,
                                        IsValid = true,
                                        Permissions = [],
                                    },
                                    new Chapter
                                    {
                                        Number = 2,
                                        LastVerse = 3,
                                        IsValid = true,
                                        Permissions = [],
                                    },
                                },
                            },
                        },
                        UserRoles = { { User01, SFProjectRole.PTObserver } },
                    },
                    new SFProject
                    {
                        Id = SourceOnly,
                        ParatextId = "pt_source_no_suggestions",
                        Name = "Source Only Project",
                        ShortName = "DSP",
                        UserRoles = { { User01, SFProjectRole.Administrator } },
                    },
                    new SFProject
                    {
                        Id = ResourceNeedsSync,
                        ParatextId = ResourceNeedsSyncPTId,
                        Name = "Resource Needs Sync",
                        ShortName = "RNSP",
                        UserRoles = { { User01, SFProjectRole.Administrator } },
                        Sync = new Sync { LastSyncSuccessful = false },
                    },
                ])
            );
            RealtimeService.AddRepository(
                "sf_project_user_configs",
                OTType.Json0,
                new MemoryRepository<SFProjectUserConfig>([
                    new SFProjectUserConfig { Id = SFProjectUserConfig.GetDocId(Project01, User01) },
                    new SFProjectUserConfig { Id = SFProjectUserConfig.GetDocId(Project01, User02) },
                    new SFProjectUserConfig { Id = SFProjectUserConfig.GetDocId(Project01, User03) },
                    new SFProjectUserConfig { Id = SFProjectUserConfig.GetDocId(Project01, User05) },
                    new SFProjectUserConfig { Id = SFProjectUserConfig.GetDocId(Project01, User06) },
                    new SFProjectUserConfig { Id = SFProjectUserConfig.GetDocId(Project02, User02) },
                    new SFProjectUserConfig { Id = SFProjectUserConfig.GetDocId(Project03, User01) },
                    new SFProjectUserConfig { Id = SFProjectUserConfig.GetDocId(Project03, User02) },
                    new SFProjectUserConfig { Id = SFProjectUserConfig.GetDocId(Project04, User01) },
                    new SFProjectUserConfig { Id = SFProjectUserConfig.GetDocId(Project04, User02) },
                    new SFProjectUserConfig { Id = SFProjectUserConfig.GetDocId(Project05, User01) },
                    new SFProjectUserConfig { Id = SFProjectUserConfig.GetDocId(Project05, User02) },
                    new SFProjectUserConfig { Id = SFProjectUserConfig.GetDocId(Project06, User01) },
                    new SFProjectUserConfig { Id = SFProjectUserConfig.GetDocId(Project06, User02) },
                    new SFProjectUserConfig { Id = SFProjectUserConfig.GetDocId(SourceOnly, User01) },
                ])
            );
            RealtimeService.AddRepository(
                "text_audio",
                OTType.Json0,
                new MemoryRepository<TextAudio>([
                    new TextAudio
                    {
                        Id = TextAudio.GetDocId(Project01, 41, 1),
                        OwnerRef = User01,
                        ProjectRef = Project01,
                        DataId = TextAudio.GetDocId(Project01, 41, 1),
                        AudioUrl = "http://example.com/41_1.mp3",
                        MimeType = "audio/mp3",
                        Timings =
                        [
                            new AudioTiming
                            {
                                From = 0.0,
                                TextRef = "MARK 1:1",
                                To = 1.1,
                            },
                        ],
                    },
                ])
            );
            RealtimeService.AddRepository(
                "note_threads",
                OTType.Json0,
                new MemoryRepository<NoteThread>([
                    new NoteThread
                    {
                        Id = "project01:dataId01",
                        DataId = "dataId01",
                        ThreadId = "thread01",
                        Notes =
                        [
                            new Note { DataId = "thread01:PT01", SyncUserRef = "PT01" },
                            new Note { DataId = "thread01:PT01", SyncUserRef = "PT02" },
                        ],
                    },
                    new NoteThread
                    {
                        Id = "project01:dataId02",
                        DataId = "dataId02",
                        ThreadId = "thread02",
                        Notes =
                        [
                            new Note { DataId = "thread02:PT01", SyncUserRef = "PT01" },
                            new Note { DataId = "thread02:PT02", SyncUserRef = "PT02" },
                        ],
                    },
                ])
            );
            var siteOptions = Substitute.For<IOptions<SiteOptions>>();
            siteOptions.Value.Returns(
                new SiteOptions
                {
                    Id = SiteId,
                    Name = "xForge",
                    SiteDir = "xforge",
                }
            );
            TextProgressService = Substitute.For<ITextProgressService>();

            var audioService = Substitute.For<IAudioService>();
            EmailService = Substitute.For<IEmailService>();
            EmailService.ValidateEmail(Arg.Any<string>()).Returns(true);
            var currentTime = DateTime.Now;
            ProjectSecrets = new MemoryRepository<SFProjectSecret>([
                new SFProjectSecret
                {
                    Id = Project01,
                    ShareKeys =
                    [
                        new ShareKey
                        {
                            Key = "abcd",
                            ProjectRole = SFProjectRole.CommunityChecker,
                            ShareLinkType = ShareLinkType.Recipient,
                            CreatedByRole = SFProjectRole.Administrator,
                        },
                        new ShareKey
                        {
                            Key = "onetimekeyalreadyused",
                            ProjectRole = SFProjectRole.Viewer,
                            ShareLinkType = ShareLinkType.Recipient,
                            CreatedByRole = SFProjectRole.Administrator,
                            RecipientUserId = User03,
                        },
                    ],
                },
                new SFProjectSecret
                {
                    Id = Project02,
                    ShareKeys =
                    [
                        new ShareKey
                        {
                            Key = "linksharing02",
                            ProjectRole = SFProjectRole.CommunityChecker,
                            ShareLinkType = ShareLinkType.Anyone,
                            CreatedByRole = SFProjectRole.CommunityChecker,
                        },
                        new ShareKey
                        {
                            Key = "reusableLinkFromAdmin",
                            ProjectRole = SFProjectRole.CommunityChecker,
                            ShareLinkType = ShareLinkType.Anyone,
                            CreatedByRole = SFProjectRole.Administrator,
                        },
                        new ShareKey
                        {
                            Email = "user03@example.com",
                            Key = "existingkeyuser03",
                            ExpirationTime = currentTime.AddDays(1),
                            ProjectRole = SFProjectRole.CommunityChecker,
                            ShareLinkType = ShareLinkType.Recipient,
                            CreatedByRole = SFProjectRole.Administrator,
                        },
                    ],
                },
                new SFProjectSecret
                {
                    Id = Project03,
                    ShareKeys =
                    [
                        new ShareKey
                        {
                            Email = "bob@example.com",
                            Key = "key1111",
                            ExpirationTime = currentTime.AddDays(1),
                            ProjectRole = SFProjectRole.CommunityChecker,
                            ShareLinkType = ShareLinkType.Recipient,
                            CreatedByRole = SFProjectRole.Administrator,
                        },
                        new ShareKey
                        {
                            Email = "expired@example.com",
                            Key = "keyexp",
                            ExpirationTime = currentTime.AddDays(-1),
                            ProjectRole = SFProjectRole.CommunityChecker,
                            ShareLinkType = ShareLinkType.Recipient,
                            CreatedByRole = SFProjectRole.Administrator,
                        },
                        new ShareKey
                        {
                            Email = "user03@example.com",
                            Key = "key1234",
                            ExpirationTime = currentTime.AddDays(1),
                            ProjectRole = SFProjectRole.CommunityChecker,
                            ShareLinkType = ShareLinkType.Recipient,
                            CreatedByRole = SFProjectRole.Administrator,
                        },
                        new ShareKey
                        {
                            Email = "bill@example.com",
                            Key = "key2222",
                            ExpirationTime = currentTime.AddDays(1),
                            ProjectRole = SFProjectRole.CommunityChecker,
                            ShareLinkType = ShareLinkType.Recipient,
                            CreatedByRole = SFProjectRole.Administrator,
                        },
                    ],
                },
                new SFProjectSecret
                {
                    Id = Project04,
                    ShareKeys =
                    [
                        new ShareKey
                        {
                            Key = "linksharing04",
                            ProjectRole = SFProjectRole.Viewer,
                            ShareLinkType = ShareLinkType.Anyone,
                            CreatedByRole = SFProjectRole.Viewer,
                        },
                    ],
                },
                new SFProjectSecret
                {
                    Id = Project05,
                    ShareKeys =
                    [
                        new ShareKey
                        {
                            Email = "user03@example.com",
                            Key = "key12345",
                            ExpirationTime = currentTime.AddDays(1),
                            ProjectRole = SFProjectRole.CommunityChecker,
                            ShareLinkType = ShareLinkType.Recipient,
                            CreatedByRole = SFProjectRole.Administrator,
                        },
                    ],
                },
                new SFProjectSecret
                {
                    Id = Project06,
                    ShareKeys =
                    [
                        new ShareKey
                        {
                            Key = "expiredKey",
                            ExpirationTime = currentTime.AddDays(-1),
                            ProjectRole = SFProjectRole.Viewer,
                            ShareLinkType = ShareLinkType.Recipient,
                            CreatedByRole = SFProjectRole.Administrator,
                        },
                        new ShareKey
                        {
                            Key = "expiredKeyReusable",
                            ExpirationTime = currentTime.AddDays(-2),
                            ProjectRole = SFProjectRole.Viewer,
                            ShareLinkType = ShareLinkType.Anyone,
                            CreatedByRole = SFProjectRole.Administrator,
                        },
                        new ShareKey
                        {
                            Key = "usedKey",
                            ProjectRole = SFProjectRole.Viewer,
                            ShareLinkType = ShareLinkType.Recipient,
                            CreatedByRole = SFProjectRole.Administrator,
                            RecipientUserId = User02,
                        },
                        new ShareKey
                        {
                            Key = "reservedKey",
                            ExpirationTime = currentTime.AddDays(1),
                            ProjectRole = SFProjectRole.Viewer,
                            ShareLinkType = ShareLinkType.Recipient,
                            CreatedByRole = SFProjectRole.Administrator,
                            Reserved = true,
                        },
                        new ShareKey
                        {
                            Key = "toBeReservedKey",
                            ProjectRole = SFProjectRole.Commenter,
                            ShareLinkType = ShareLinkType.Recipient,
                            CreatedByRole = SFProjectRole.Administrator,
                        },
                        new ShareKey
                        {
                            Key = "CheckerMultiUseFromNonAdmin",
                            ExpirationTime = currentTime.AddDays(1),
                            ProjectRole = SFProjectRole.CommunityChecker,
                            ShareLinkType = ShareLinkType.Anyone,
                            CreatedByRole = SFProjectRole.CommunityChecker,
                        },
                        new ShareKey
                        {
                            Key = "CheckerSingleUse",
                            ExpirationTime = currentTime.AddDays(1),
                            ProjectRole = SFProjectRole.CommunityChecker,
                            ShareLinkType = ShareLinkType.Recipient,
                            CreatedByRole = SFProjectRole.Administrator,
                        },
                        new ShareKey
                        {
                            Key = "maxUsersReached",
                            ProjectRole = SFProjectRole.Viewer,
                            ShareLinkType = ShareLinkType.Recipient,
                            CreatedByRole = SFProjectRole.Administrator,
                            UsersGenerated = 250,
                        },
                    ],
                },
                new SFProjectSecret { Id = SourceOnly },
            ]);
            Logger = new MockLogger<SFProjectService>();
            MachineProjectService = Substitute.For<IMachineProjectService>();
            SyncService = Substitute.For<ISyncService>();
            SyncService.SyncAsync(Arg.Any<SyncConfig>()).Returns(Task.FromResult("jobId"));
            ParatextService = Substitute.For<IParatextService>();
            IReadOnlyList<ParatextProject> ptProjects =
            [
                new ParatextProject
                {
                    ParatextId = "changedId",
                    Name = "NewSource",
                    LanguageTag = "qaa",
                },
                new ParatextProject { ParatextId = GetProject(Project01).ParatextId },
                new ParatextProject { ParatextId = GetProject(Project02).ParatextId },
                new ParatextProject { ParatextId = PTProjectIdNotYetInSF },
                new ParatextProject { ParatextId = "ptProject123" },
            ];
            ParatextService.GetProjectsAsync(Arg.Any<UserSecret>()).Returns(Task.FromResult(ptProjects));
            IReadOnlyList<ParatextResource> ptResources =
            [
                new ParatextResource
                {
                    ParatextId = "resource_project",
                    Name = "ResourceProject",
                    LanguageTag = "qaa",
                },
                new ParatextResource { ParatextId = GetProject(Resource01).ParatextId },
                new ParatextResource
                {
                    ParatextId = ResourceNeedsSyncPTId,
                    Name = "Resource Needs Sync",
                    LanguageTag = "en",
                },
            ];
            ParatextService.GetResourcesAsync(Arg.Any<string>()).Returns(ptResources);
            ParatextService.CanUserAuthenticateToPTRegistryAsync(Arg.Any<UserSecret>()).Returns(Task.FromResult(true));
            ParatextService.CanUserAuthenticateToPTArchivesAsync(Arg.Any<string>()).Returns(Task.FromResult(true));
            UserSecrets = new MemoryRepository<UserSecret>(
                UserIdsToParatextUsernames.Keys.Select(id => new UserSecret { Id = id })
            );
            var translateMetrics = new MemoryRepository<TranslateMetrics>();
            SyncMetrics = new MemoryRepository<SyncMetrics>();
            UserFeedback = new MemoryRepository<UserFeedback>();
            FileSystemService = Substitute.For<IFileSystemService>();
            StorageProvider = Substitute.For<IStorageProvider>();
            var options = Options.Create(new LocalizationOptions { ResourcesPath = "Resources" });
            var factory = new ResourceManagerStringLocalizerFactory(options, NullLoggerFactory.Instance);
            Localizer = new StringLocalizer<SharedResource>(factory);
            SecurityService = Substitute.For<ISecurityService>();
            SecurityService.GenerateKey().Returns("1234abc");
            TransceleratorService = Substitute.For<ITransceleratorService>();
            EventMetricService = Substitute.For<IEventMetricService>();
            BackgroundJobClient = Substitute.For<IBackgroundJobClient>();
            GuidService = Substitute.For<IGuidService>();
            GuidService.NewObjectId().Returns($"syncuser");

            // These project rights correspond to the permissions in the projects above
            ProjectRights = Substitute.For<ISFProjectRights>();
            ProjectRights
                .HasPermissions(Arg.Is<SFProject>(p => p.Id == Project05 || p.Id == Project03), User01, Permissions)
                .Returns(true);
            ProjectRights
                .HasPermissions(Arg.Is<SFProject>(p => p.Id == Project05 || p.Id == Project03), User01, permissions: [])
                .Returns(true);
            ProjectRights
                .RoleHasRight(
                    project: Arg.Is<SFProject>(p => p.Id == Project01 || p.Id == Project04),
                    role: SFProjectRole.Viewer,
                    SFProjectDomain.UserInvites,
                    Operation.Create
                )
                .Returns(true);
            ProjectRights
                .RoleHasRight(
                    project: Arg.Is<SFProject>(p => p.Id == Project02 || p.Id == Project03 || p.Id == Project06),
                    role: SFProjectRole.CommunityChecker,
                    SFProjectDomain.UserInvites,
                    Operation.Create
                )
                .Returns(true);
            ProjectRights
                .RoleHasRight(
                    project: Arg.Any<SFProject>(),
                    role: SFProjectRole.Administrator,
                    SFProjectDomain.UserInvites,
                    Operation.Create
                )
                .Returns(true);
            ProjectRights
                .HasRight(
                    project: Arg.Is<SFProject>(p => p.Id == Project02 || p.Id == Project03 || p.Id == Project04),
                    User02,
                    SFProjectDomain.UserInvites,
                    Operation.Create
                )
                .Returns(true);
            ProjectRights
                .HasRight(
                    project: Arg.Is<SFProject>(p => p.Id == Project01 || p.Id == Project03),
                    userId: Arg.Is<string>(u => u == User01 || u == User06),
                    SFProjectDomain.UserInvites,
                    Operation.Create
                )
                .Returns(true);
            ProjectRights
                .HasRight(
                    project: Arg.Is<SFProject>(p => p.Id == Project06),
                    User07,
                    SFProjectDomain.UserInvites,
                    Operation.Create
                )
                .Returns(true);
            ProjectRights
                .HasRight(
                    project: Arg.Is<SFProject>(p => p.Id == Project01),
                    User01,
                    SFProjectDomain.Questions,
                    Operation.Create
                )
                .Returns(true);
            ProjectRights
                .HasRight(
                    project: Arg.Is<SFProject>(p => p.Id == Project01),
                    User03,
                    SFProjectDomain.TextAudio,
                    Operation.Create
                )
                .Returns(true);
            ProjectRights
                .HasRight(
                    project: Arg.Is<SFProject>(p => p.Id == Project01),
                    User01,
                    SFProjectDomain.TextAudio,
                    Operation.Delete
                )
                .Returns(true);
            ProjectRights
                .HasRight(
                    project: Arg.Is<SFProject>(p => p.Id == Project01),
                    User01,
                    SFProjectDomain.TextAudio,
                    Operation.Create
                )
                .Returns(true);
            ProjectRights
                .HasRight(
                    project: Arg.Is<SFProject>(p => p.Id == Project01),
                    User03,
                    SFProjectDomain.TextAudio,
                    Operation.Delete
                )
                .Returns(true);

            ParatextService
                .IsResource(Arg.Any<string?>())
                .Returns(callInfo =>
                    callInfo.ArgAt<string?>(0)?.Length == SFInstallableDblResource.ResourceIdentifierLength
                );

            ParatextService
                .GetResourcePermissionAsync(Arg.Any<string>(), Arg.Any<string>(), CancellationToken.None)
                .Returns(TextInfoPermission.Read);

            ParatextService
                .GetParatextUsername(Arg.Any<UserSecret>())
                .Returns(u => UserIdsToParatextUsernames[((UserSecret)u[0]).Id]);

            Service = new SFProjectService(
                RealtimeService,
                siteOptions,
                audioService,
                EmailService,
                ProjectSecrets,
                SecurityService,
                FileSystemService,
                StorageProvider,
                Logger,
                MachineProjectService,
                SyncService,
                ParatextService,
                UserSecrets,
                translateMetrics,
                SyncMetrics,
                UserFeedback,
                Localizer,
                TransceleratorService,
                BackgroundJobClient,
                EventMetricService,
                ProjectRights,
                GuidService,
                TextProgressService
            );
        }

        public SFProjectService Service { get; }
        public MockLogger<SFProjectService> Logger { get; }
        public IMachineProjectService MachineProjectService { get; }
        public ISyncService SyncService { get; }
        public SFMemoryRealtimeService RealtimeService { get; }
        public IFileSystemService FileSystemService { get; }
        public IStorageProvider StorageProvider { get; }
        public MemoryRepository<SFProjectSecret> ProjectSecrets { get; }
        public IEmailService EmailService { get; }
        public IEventMetricService EventMetricService { get; }
        public ISecurityService SecurityService { get; }
        public IParatextService ParatextService { get; }
        public IStringLocalizer<SharedResource> Localizer { get; }
        public MemoryRepository<UserSecret> UserSecrets { get; }
        public MemoryRepository<SyncMetrics> SyncMetrics { get; }
        public MemoryRepository<UserFeedback> UserFeedback { get; }
        public ITransceleratorService TransceleratorService { get; set; }
        public IBackgroundJobClient BackgroundJobClient { get; }
        public ISFProjectRights ProjectRights { get; }
        public IGuidService GuidService { get; }
        public ITextProgressService TextProgressService { get; }

        public void AddSyncMetrics()
        {
            SyncMetrics.Add(
                new SyncMetrics
                {
                    Id = "syncMetrics01",
                    ProjectRef = Project01,
                    UserRef = User01,
                    DateQueued = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                    DateStarted = new DateTime(2024, 1, 1, 0, 1, 0, DateTimeKind.Utc),
                    DateFinished = new DateTime(2024, 1, 1, 0, 2, 0, DateTimeKind.Utc),
                    Status = SyncStatus.Successful,
                    Log = ["log line"],
                }
            );
            SyncMetrics.Add(
                new SyncMetrics
                {
                    Id = "syncMetrics02",
                    ProjectRef = Project01,
                    UserRef = User01,
                    DateQueued = new DateTime(2024, 2, 1, 0, 0, 0, DateTimeKind.Utc),
                    Status = SyncStatus.Failed,
                    ErrorDetails = "An error occurred",
                }
            );
            SyncMetrics.Add(
                new SyncMetrics
                {
                    Id = "syncMetrics03",
                    ProjectRef = Project02,
                    UserRef = User02,
                    DateQueued = new DateTime(2024, 3, 1, 0, 0, 0, DateTimeKind.Utc),
                    Status = SyncStatus.Successful,
                }
            );
        }

        public SFProject GetProject(string id) => RealtimeService.GetRepository<SFProject>().Get(id);

        public bool ContainsProject(string id) => RealtimeService.GetRepository<SFProject>().Contains(id);

        public User GetUser(string id) => RealtimeService.GetRepository<User>().Get(id);
    }
}
