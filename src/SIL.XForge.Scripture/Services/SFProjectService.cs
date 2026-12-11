#nullable disable warnings
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Hangfire;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using Newtonsoft.Json.Linq;
using SIL.Extensions;
using SIL.XForge.Configuration;
using SIL.XForge.DataAccess;
using SIL.XForge.EventMetrics;
using SIL.XForge.Models;
using SIL.XForge.Realtime;
using SIL.XForge.Realtime.Json0;
using SIL.XForge.Scripture.Models;
using SIL.XForge.Services;
using SIL.XForge.Utils;

namespace SIL.XForge.Scripture.Services;

/// <summary>
/// This class manages SF projects.
/// </summary>
public class SFProjectService : ProjectService<SFProject, SFProjectSecret>, ISFProjectService
{
    public const string ErrorAlreadyConnectedKey = "error-already-connected";
    internal const string ProjectSettingValueUnset = "unset";
    internal const string InvalidEmailAddress = "invalid-email-address";
    private readonly IBackgroundJobClient _backgroundJobClient;
    private readonly ILogger<SFProjectService> _logger;
    private readonly IMachineProjectService _machineProjectService;
    private readonly ISyncService _syncService;
    private readonly IParatextService _paratextService;
    private readonly IRepository<UserSecret> _userSecrets;
    private readonly IRepository<SFProjectSecret> _projectSecrets;
    private readonly IRepository<TranslateMetrics> _translateMetrics;
    private readonly IRepository<SyncMetrics> _syncMetrics;
    private readonly IRepository<UserFeedback> _userFeedback;
    private readonly IEmailService _emailService;
    private readonly ISecurityService _securityService;
    private readonly IStringLocalizer<SharedResource> _localizer;
    private readonly ITransceleratorService _transceleratorService;
    private readonly IEventMetricService _eventMetricService;
    private readonly ISFProjectRights _projectRights;
    private readonly IGuidService _guidService;
    private readonly IMongoDatabase _database;

    public SFProjectService(
        IRealtimeService realtimeService,
        IOptions<SiteOptions> siteOptions,
        IOptions<DataAccessOptions> dataAccessOptions,
        IAudioService audioService,
        IEmailService emailService,
        IRepository<SFProjectSecret> projectSecrets,
        ISecurityService securityService,
        IFileSystemService fileSystemService,
        IStorageProvider storageProvider,
        ILogger<SFProjectService> logger,
        IMachineProjectService machineProjectService,
        ISyncService syncService,
        IParatextService paratextService,
        IRepository<UserSecret> userSecrets,
        IRepository<TranslateMetrics> translateMetrics,
        IRepository<SyncMetrics> syncMetrics,
        IRepository<UserFeedback> userFeedback,
        IStringLocalizer<SharedResource> localizer,
        ITransceleratorService transceleratorService,
        IBackgroundJobClient backgroundJobClient,
        IEventMetricService eventMetricService,
        ISFProjectRights projectRights,
        IGuidService guidService,
        IMongoClient mongoClient
    )
        : base(realtimeService, siteOptions, audioService, projectSecrets, fileSystemService, storageProvider)
    {
        _logger = logger;
        _machineProjectService = machineProjectService;
        _syncService = syncService;
        _paratextService = paratextService;
        _userSecrets = userSecrets;
        _projectSecrets = projectSecrets;
        _translateMetrics = translateMetrics;
        _syncMetrics = syncMetrics;
        _userFeedback = userFeedback;
        _emailService = emailService;
        _securityService = securityService;
        _localizer = localizer;
        _transceleratorService = transceleratorService;
        _eventMetricService = eventMetricService;
        _backgroundJobClient = backgroundJobClient;
        _projectRights = projectRights;
        _guidService = guidService;
        _database = mongoClient.GetDatabase(dataAccessOptions.Value.MongoDatabaseName);
    }

    protected override string ProjectAdminRole => SFProjectRole.Administrator;

    /// <summary>
    /// Connects to a Paratext project,
    /// </summary>
    /// <param name="curUserId">The current user identifier.</param>
    /// <param name="settings">The create project settings.</param>
    /// <returns>The Scripture Forge identifier of the created project.</returns>
    /// <exception cref="DataNotFoundException">The user or project does not exist.</exception>
    /// <exception cref="InvalidOperationException">The project already exists.</exception>
    /// <exception cref="ForbiddenException">The user does not have permission to connect to the project.</exception>
    public async Task<string> CreateProjectAsync(string curUserId, SFProjectCreateSettings settings)
    {
        Attempt<UserSecret> userSecretAttempt = await _userSecrets.TryGetAsync(curUserId);
        if (!userSecretAttempt.TryResult(out UserSecret userSecret))
            throw new DataNotFoundException("The user does not exist.");

        string projectDir = Path.Join(SiteOptions.Value.SiteDir, "sync", settings.ParatextId);
        if (FileSystemService.DirectoryExists(projectDir))
            throw new InvalidOperationException("A directory for this project already exists.");

        IReadOnlyList<ParatextProject> ptProjects = await _paratextService.GetProjectsAsync(userSecret);

        ParatextProject ptProject =
            ptProjects.SingleOrDefault(p => p.ParatextId == settings.ParatextId)
            ?? throw new DataNotFoundException("The paratext project does not exist.");

        var project = new SFProject
        {
            IsRightToLeft = ptProject.IsRightToLeft,
            ParatextId = settings.ParatextId,
            Name = ptProject.Name,
            ShortName = ptProject.ShortName,
            WritingSystem = new WritingSystem
            {
                Region = ptProject.LanguageRegion,
                Script = ptProject.LanguageScript,
                Tag = ptProject.LanguageTag,
            },
            CheckingConfig = new CheckingConfig
            {
                CheckingEnabled = settings.CheckingEnabled,
                AnswerExportMethod = settings.AnswerExportMethod,
            },
        };
        Attempt<string> attempt = await TryGetProjectRoleAsync(project, curUserId);
        if (!attempt.TryResult(out string projectRole) || projectRole != SFProjectRole.Administrator)
            throw new ForbiddenException();

        string projectId = ObjectId.GenerateNewId().ToString();
        await using (IConnection conn = await RealtimeService.ConnectAsync(curUserId))
        {
            if (
                this
                    .RealtimeService.QuerySnapshots<SFProject>()
                    .Any((SFProject sfProject) => sfProject.ParatextId == project.ParatextId)
            )
            {
                throw new InvalidOperationException(ErrorAlreadyConnectedKey);
            }
            IDocument<SFProject> projectDoc = await conn.CreateAsync<SFProject>(projectId, project, source: null);
            await ProjectSecrets.InsertAsync(new SFProjectSecret { Id = projectDoc.Id });

            IDocument<User> userDoc = await conn.FetchAsync<User>(curUserId);
            await AddUserToProjectAsync(conn, projectDoc, userDoc, SFProjectRole.Administrator);

            // Add the source after the project has been created
            // This will make the source project appear after the target, if it needs to be created
            if (settings.SourceParatextId != null && settings.SourceParatextId != settings.ParatextId)
            {
                // Get the resources if the source is a resource
                IReadOnlyList<ParatextResource> resources = [];
                if (_paratextService.IsResource(settings.SourceParatextId))
                {
                    resources = await _paratextService.GetResourcesAsync(curUserId);
                }

                // The project will be synced later, and permissions updated on that subsequent sync
                TranslateSource source = await GetTranslateSourceAsync(
                    conn,
                    curUserId,
                    settings.SourceParatextId,
                    skipSync: true,
                    updatePermissions: false,
                    ptProjects,
                    resources
                );

                await projectDoc.SubmitJson0OpAsync(op => UpdateSetting(op, p => p.TranslateConfig.Source, source));
            }
        }

        await _syncService.SyncAsync(new SyncConfig { ProjectId = projectId, UserId = curUserId });
        return projectId;
    }

    /// <summary>
    /// Asynchronously creates a project for a Paratext resource.
    /// </summary>
    /// <param name="curUserId">The current user identifier.</param>
    /// <param name="paratextId">The paratext resource identifier.</param>
    /// <param name="addUser">
    /// If <c>true</c>, add the user to the project.
    /// If the project already exists, no error is returned but the user is added to the project.
    /// </param>
    /// <returns>SF project id of created project</returns>
    /// <remarks>
    /// This method will also work for a source project that has been deleted for some reason.
    /// </remarks>
    /// <exception cref="DataNotFoundException">
    /// The user does not exist.
    /// or
    /// The paratext project does not exist.
    /// </exception>
    /// <exception cref="InvalidOperationException"></exception>
    public async Task<string> CreateResourceProjectAsync(string curUserId, string paratextId, bool addUser)
    {
        Attempt<UserSecret> userSecretAttempt = await _userSecrets.TryGetAsync(curUserId);
        if (!userSecretAttempt.TryResult(out UserSecret userSecret))
        {
            throw new DataNotFoundException("The user does not exist.");
        }

        // We check projects first, in case it is a project
        IReadOnlyList<ParatextProject> ptProjects = await _paratextService.GetProjectsAsync(userSecret);
        ParatextProject ptProject = ptProjects.SingleOrDefault(p => p.ParatextId == paratextId);
        if (ptProject == null)
        {
            // If it is not a project, see if there is a matching resource
            IReadOnlyList<ParatextResource> resources = await _paratextService.GetResourcesAsync(curUserId);
            ptProject =
                resources.SingleOrDefault(r => r.ParatextId == paratextId)
                ?? throw new DataNotFoundException("The paratext project or resource does not exist.");
        }

        await using IConnection conn = await RealtimeService.ConnectAsync(curUserId);
        if (addUser)
        {
            // See if the project exists to add the user to it
            SFProject? project = await RealtimeService
                .QuerySnapshots<SFProject>()
                .FirstOrDefaultAsync(sfProject => sfProject.ParatextId == ptProject.ParatextId);
            if (project is not null)
            {
                // Add the user, if they are not already on the project
                if (!project.UserRoles.ContainsKey(curUserId))
                {
                    await AddUserAsync(conn, curUserId, project.Id, projectRole: null);
                }

                return project.Id;
            }
        }

        // Create the project, as it does not already exist, and add the user if we should
        string projectId = await CreateResourceProjectInternalAsync(conn, ptProject);
        if (addUser)
        {
            await AddUserAsync(conn, curUserId, projectId, projectRole: null);
        }

        return projectId;
    }

    public async Task DeleteProjectAsync(string curUserId, string projectId)
    {
        await using (IConnection conn = await RealtimeService.ConnectAsync(curUserId))
        {
            IDocument<SFProject> projectDoc = await conn.FetchAsync<SFProject>(projectId);
            if (!projectDoc.IsLoaded)
                throw new DataNotFoundException("The project does not exist.");
            if (!IsProjectAdmin(projectDoc.Data, curUserId))
                throw new ForbiddenException();

            // Do not delete if any syncs are occurring
            if (projectDoc.Data.Sync.QueuedCount > 0)
                throw new InvalidOperationException("A project cannot be deleted while it is syncing.");

            // Get the user information who is deleting the project
            IDocument<User> userDoc = await conn.FetchAsync<User>(curUserId);
            if (!userDoc.IsLoaded)
                throw new ForbiddenException();

            // Log this event to the event metrics
            // We do this here to record additional information about the user and project
            string ptProjectId = projectDoc.Data.ParatextId;
            var arguments = new Dictionary<string, object>
            {
                { nameof(projectId), projectId },
                { nameof(curUserId), curUserId },
                { "paratextId", ptProjectId },
                { "user", new { name = userDoc.Data.Name, email = userDoc.Data.Email } },
            };
            await _eventMetricService.SaveEventMetricAsync(
                projectId,
                curUserId,
                nameof(DeleteProjectAsync),
                EventScope.Settings,
                arguments
            );

            // Log this to the system log
            _logger.LogInformation(
                "The project {projectId} ({shortName} - {name}) with Paratext id {ptProjectId} is being deleted by "
                    + "user {curUserId}",
                projectId,
                projectDoc.Data.ShortName,
                projectDoc.Data.Name,
                ptProjectId,
                curUserId
            );
            string projectDir = Path.Join(SiteOptions.Value.SiteDir, "sync", ptProjectId);
            if (FileSystemService.DirectoryExists(projectDir))
                FileSystemService.DeleteDirectory(projectDir);

            await StorageProvider.DeleteDirectoryAsync(AudioService.DirectoryName, projectId);
            await StorageProvider.DeleteDirectoryAsync(TrainingDataService.DirectoryName, projectId);

            string[] projectUserIds = [.. projectDoc.Data.UserRoles.Keys];
            await projectDoc.DeleteAsync();
            async Task removeUser(string projectUserId)
            {
                IDocument<User> userDoc = await conn.FetchAsync<User>(projectUserId);
                await RemoveUserFromProjectAsync(conn, projectDoc, userDoc);
            }
            var tasks = new List<Task>();
            foreach (string projectUserId in projectUserIds)
                tasks.Add(removeUser(projectUserId));

            string[] referringProjects = GetProjectWithReferenceToSource(projectId);
            async Task removeSourceReference(string projectId)
            {
                IDocument<SFProject> doc = await conn.FetchAsync<SFProject>(projectId);
                await doc.SubmitJson0OpAsync(op => op.Unset(d => d.TranslateConfig.Source));
            }
            foreach (string projId in referringProjects)
                tasks.Add(removeSourceReference(projId));
            await Task.WhenAll(tasks);
        }

        await RealtimeService.DeleteProjectAsync(projectId);

        // The machine service requires the project secrets, so call it before removing them
        await _machineProjectService.RemoveProjectAsync(projectId, CancellationToken.None);
        await ProjectSecrets.DeleteAsync(projectId);
    }

    public async Task UpdateSettingsAsync(string curUserId, string projectId, SFProjectSettings settings)
    {
        // Throw an exception if obsolete settings are specified
#pragma warning disable CS0618 // Type or member is obsolete
        if (settings.TranslationSuggestionsEnabled is not null)
            throw new InvalidOperationException("Please update your client.");
        if (settings.DraftingSourcesParatextIds?.Any() == true)
            throw new InvalidOperationException("Please update your client.");
        if (settings.TrainingSourcesParatextIds?.Any() == true)
            throw new InvalidOperationException("Please update your client.");
        if (settings.AdditionalTrainingDataFiles?.Any() == true)
            throw new InvalidOperationException("Please update your client.");
#pragma warning restore CS0618 // Type or member is obsolete

        // Connect to the realtime server
        await using IConnection conn = await RealtimeService.ConnectAsync(curUserId);
        IDocument<SFProject> projectDoc = await conn.FetchAsync<SFProject>(projectId);
        if (!projectDoc.IsLoaded)
            throw new DataNotFoundException("The project does not exist.");
        if (!IsProjectAdmin(projectDoc.Data, curUserId))
            throw new ForbiddenException();

        bool unsetSourceProject = settings.SourceParatextId == ProjectSettingValueUnset;

        // Get the list of projects for setting the source
        IReadOnlyList<ParatextProject> ptProjects = [];
        IReadOnlyList<ParatextResource> resources = [];
        if (settings.SourceParatextId != null && !unsetSourceProject)
        {
            Attempt<UserSecret> userSecretAttempt = await _userSecrets.TryGetAsync(curUserId);
            if (!userSecretAttempt.TryResult(out UserSecret userSecret))
                throw new DataNotFoundException("The user does not exist.");

            ptProjects = await _paratextService.GetProjectsAsync(userSecret);

            // Only get the resources if the source is a resource
            if (_paratextService.IsResource(settings.SourceParatextId))
            {
                resources = await _paratextService.GetResourcesAsync(curUserId);
            }
        }

        // Get the source - any creation or permission updates are handled in GetTranslateSourceAsync
        TranslateSource source = null;
        if (settings.SourceParatextId != null && !unsetSourceProject)
        {
            source = await GetTranslateSourceAsync(
                conn,
                curUserId,
                settings.SourceParatextId,
                skipSync: true,
                updatePermissions: true,
                ptProjects,
                resources,
                projectDoc.Data.UserRoles
            );
            if (source.ProjectRef == projectId)
            {
                // A project cannot reference itself
                source = null;
            }
        }

        await projectDoc.SubmitJson0OpAsync(op =>
        {
            UpdateSetting(op, p => p.BiblicalTermsConfig.BiblicalTermsEnabled, settings.BiblicalTermsEnabled);
            UpdateSetting(op, p => p.TranslateConfig.Source, source, unsetSourceProject);

            UpdateSetting(op, p => p.CheckingConfig.CheckingEnabled, settings.CheckingEnabled);
            UpdateSetting(op, p => p.CheckingConfig.UsersSeeEachOthersResponses, settings.UsersSeeEachOthersResponses);
            UpdateSetting(op, p => p.CheckingConfig.AnswerExportMethod, settings.CheckingAnswerExport);
            UpdateSetting(op, p => p.CheckingConfig.HideCommunityCheckingText, settings.HideCommunityCheckingText);

            UpdateSetting(op, p => p.LynxConfig.AutoCorrectionsEnabled, settings.LynxAutoCorrectionsEnabled);
            UpdateSetting(op, p => p.LynxConfig.AssessmentsEnabled, settings.LynxAssessmentsEnabled);
            UpdateSetting(op, p => p.LynxConfig.PunctuationCheckerEnabled, settings.LynxPunctuationCheckerEnabled);
            UpdateSetting(
                op,
                p => p.LynxConfig.AllowedCharacterCheckerEnabled,
                settings.LynxAllowedCharacterCheckerEnabled
            );
        });

        bool sourceParatextIdSet = settings.SourceParatextId != null || unsetSourceProject;
        bool checkingEnabledSet = settings.CheckingEnabled != null;
        bool biblicalTermsEnabledSet = settings.BiblicalTermsEnabled != null;
        // check if a sync needs to be run
        if (sourceParatextIdSet || checkingEnabledSet || biblicalTermsEnabledSet)
        {
            await _syncService.SyncAsync(new SyncConfig { ProjectId = projectId, UserId = curUserId });
        }
    }

    public async Task AddTranslateMetricsAsync(string curUserId, string projectId, TranslateMetrics metrics)
    {
        Attempt<SFProject> attempt = await RealtimeService.TryGetSnapshotAsync<SFProject>(projectId);
        if (!attempt.TryResult(out SFProject project))
            throw new DataNotFoundException("The project does not exist.");

        if (!project.UserRoles.ContainsKey(curUserId))
            throw new ForbiddenException();

        metrics.UserRef = curUserId;
        metrics.ProjectRef = projectId;
        metrics.Timestamp = DateTime.UtcNow;
        await _translateMetrics.ReplaceAsync(metrics, true);
    }

    /// <summary>
    /// Submits feedback from a user about a project.
    /// </summary>
    /// <param name="curUserId">The current user identifier.</param>
    /// <param name="projectId">The project identifier the feedback pertains to. This string can be empty.</param>
    /// <param name="feedbackParams">The feedback parameters including the feedback.</param>
    /// <exception cref="DataNotFoundException">The project does not exist.</exception>
    /// <exception cref="ForbiddenException">The user is not a member of the project.</exception>
    public async Task AddUserFeedbackAsync(string curUserId, string projectId, UserFeedbackParams feedbackParams)
    {
        if (!string.IsNullOrEmpty(projectId))
        {
            Attempt<SFProject> attempt = await RealtimeService.TryGetSnapshotAsync<SFProject>(projectId);
            if (!attempt.TryResult(out SFProject project))
                throw new DataNotFoundException("The project does not exist.");

            if (!project.UserRoles.ContainsKey(curUserId))
                throw new ForbiddenException();
        }

        await _userFeedback.InsertAsync(
            new UserFeedback
            {
                Id = ObjectId.GenerateNewId().ToString(),
                ProjectRef = projectId,
                UserRef = curUserId,
                Type = feedbackParams.Type,
                Source = feedbackParams.Source,
                FeedbackPermission = feedbackParams.Permission,
                Feedback = feedbackParams.Feedback,
                DateSubmitted = DateTime.UtcNow,
            }
        );

        // Record the submission on the user's project config so that the draft feedback notice can be hidden
        if (!string.IsNullOrEmpty(projectId) && feedbackParams.Source == FeedbackSourcePage.GenerateDraftPage)
        {
            await using IConnection conn = await RealtimeService.ConnectAsync(curUserId);
            IDocument<SFProjectUserConfig> userConfigDoc = await conn.FetchAsync<SFProjectUserConfig>(
                SFProjectUserConfig.GetDocId(projectId, curUserId)
            );
            if (userConfigDoc.IsLoaded)
                await userConfigDoc.SubmitJson0OpAsync(op =>
                    op.Set(puc => puc.DraftFeedbackSubmissionDate, DateTime.UtcNow)
                );
        }
    }

    /// <summary>
    /// Starts the sync for the specified project.
    /// </summary>
    /// <param name="curUserId">The current user identifier.</param>
    /// <param name="projectId">The paratext project identifier.</param>
    /// <returns>The job identifier.</returns>
    /// <exception cref="DataNotFoundException">The project or user does not exist.</exception>
    /// <exception cref="ForbiddenException">The user is not an administrator or translator.</exception>
    /// <exception cref="ParatextTokenExpiredException">
    /// The user's tokens to access the Paratext Registry or Archives have expired and cannot be refreshed.
    /// </exception>
    /// <exception cref="UnauthorizedAccessException">
    /// The user cannot access the Paratext Registry or Archives.
    /// </exception>
    public async Task<string> SyncAsync(string curUserId, string projectId)
    {
        // Ensure the project exists
        Attempt<SFProject> attempt = await RealtimeService.TryGetSnapshotAsync<SFProject>(projectId);
        if (!attempt.TryResult(out SFProject project))
            throw new DataNotFoundException("The project does not exist.");

        // Ensure that the user has a Paratext role
        if (!HasParatextRole(project, curUserId))
            throw new ForbiddenException();

        // Project syncs require admin or translator role. Resources can sync with any Paratext role.
        if (
            !_paratextService.IsResource(project.ParatextId)
            && !(IsProjectAdmin(project, curUserId) || IsProjectTranslator(project, curUserId))
        )
        {
            throw new ForbiddenException();
        }

        // Retrieve the user's secrets
        Attempt<UserSecret> userSecretAttempt = await _userSecrets.TryGetAsync(curUserId);
        if (!userSecretAttempt.TryResult(out UserSecret userSecret))
            throw new DataNotFoundException("The user does not exist.");

        // Ensure that the user can access the Paratext registry
        // NOTE: These next two methods will throw ParatextTokenExpiredException on failure to refresh the token
        if (!await _paratextService.CanUserAuthenticateToPTRegistryAsync(userSecret))
            throw new UnauthorizedAccessException("Cannot access the Paratext Registry");

        // Ensure that the user can access the Paratext archives
        if (!await _paratextService.CanUserAuthenticateToPTArchivesAsync(curUserId))
            throw new UnauthorizedAccessException("Cannot access the Paratext Archives");

        // Queue the sync
        return await _syncService.SyncAsync(new SyncConfig { ProjectId = projectId, UserId = curUserId });
    }

    public async Task CancelSyncAsync(string curUserId, string projectId)
    {
        SFProject project = await GetProjectAsync(projectId);
        if (!HasParatextRole(project, curUserId))
            throw new ForbiddenException();

        // Project syncs require admin or translator role.  Resources can sync with any paratext role.
        if (
            !_paratextService.IsResource(project.ParatextId)
            && !(IsProjectAdmin(project, curUserId) || IsProjectTranslator(project, curUserId))
        )
            throw new ForbiddenException();

        await _syncService.CancelSyncAsync(curUserId, projectId);
    }

    public async Task<bool> InviteAsync(
        string curUserId,
        string projectId,
        string email,
        string locale,
        string role,
        Uri websiteUrl,
        CancellationToken cancellationToken
    )
    {
        SFProject project = await GetProjectAsync(projectId);
        if (!CanUserShareRole(curUserId, project, role, out string userRole))
            throw new ForbiddenException();

        if (
            await RealtimeService
                .QuerySnapshots<User>()
                .AnyAsync(u => project.UserRoles.Keys.Contains(u.Id) && u.Email == email, cancellationToken)
        )
        {
            return false;
        }
        SiteOptions siteOptions = SiteOptions.Value;

        string[] availableRoles = GetAvailableRoles(project, userRole);
        if (!availableRoles.Contains(role))
            throw new ForbiddenException();

        // Validate the email address
        if (!_emailService.ValidateEmail(email))
            throw new InvalidOperationException(InvalidEmailAddress);

        // Set the locale for the email
        CultureInfo.CurrentUICulture = new CultureInfo(locale);

        // Remove the user sharekey if expired
        await ProjectSecrets.UpdateAsync(
            p => p.Id == projectId,
            update =>
                update.RemoveAll(p => p.ShareKeys, sk => sk.Email == email && sk.ExpirationTime < DateTime.UtcNow),
            cancellationToken: cancellationToken
        );
        DateTime expTime = DateTime.UtcNow.AddDays(14);

        // Invite a specific person. Reuse prior code, if any.
        SFProjectSecret projectSecret = await ProjectSecrets.UpdateAsync(
            p => p.Id == projectId && p.ShareKeys.All(sk => sk.Email != email),
            update =>
                update.Add(
                    p => p.ShareKeys,
                    new ShareKey
                    {
                        Email = email,
                        Key = _securityService.GenerateKey(),
                        ExpirationTime = expTime,
                        ProjectRole = role,
                        ShareLinkType = ShareLinkType.Recipient,
                        CreatedByRole = userRole,
                    }
                ),
            cancellationToken: cancellationToken
        );
        if (projectSecret == null)
        {
            projectSecret = await ProjectSecrets.GetAsync(projectId, cancellationToken);
            int index = projectSecret.ShareKeys.FindIndex(sk => sk.Email == email);

            // Renew the expiration time of the valid key
            await ProjectSecrets.UpdateAsync(
                p => p.Id == projectId && p.ShareKeys.Any(sk => sk.Email == email),
                update =>
                    update
                        .Set(p => p.ShareKeys[index].ExpirationTime, expTime)
                        .Set(p => p.ShareKeys[index].ProjectRole, role),
                cancellationToken: cancellationToken
            );
        }
        string key = projectSecret.ShareKeys.Single(sk => sk.Email == email).Key;
        Uri url = new Uri(websiteUrl, $"projects/{projectId}?sharing=true&shareKey={key}&locale={locale}");
        string linkExpires = _localizer[SharedResource.Keys.InviteLinkExpires];

        User inviter = await RealtimeService.GetSnapshotAsync<User>(curUserId, cancellationToken);
        string subject = _localizer[SharedResource.Keys.InviteSubject, project.Name, siteOptions.Name];
        var greeting =
            $"<p>{_localizer[SharedResource.Keys.InviteGreeting, "<p>", WebUtility.HtmlEncode(inviter.Name), WebUtility.HtmlEncode(project.Name), siteOptions.Name, $"<a href=\"{url}\">{url}</a><p>"]}";
        var instructions = $"<p>{_localizer[SharedResource.Keys.InviteInstructions, siteOptions.Name, "<b>", "</b>"]}";
        var pt = $"<ul><li>{_localizer[SharedResource.Keys.InvitePTOption, "<b>", "</b>", siteOptions.Name]}</li>";
        var google = $"<li>{_localizer[SharedResource.Keys.InviteGoogleOption, "<b>", "</b>", siteOptions.Name]}</li>";
        var facebook =
            $"<li>{_localizer[SharedResource.Keys.InviteFacebookOption, "<b>", "</b>", siteOptions.Name]}</li>";
        var withemail =
            $"<li>{_localizer[SharedResource.Keys.InviteEmailOption, siteOptions.Name]}</li></ul></p><p></p>";
        var signoff = $"<p>{_localizer[SharedResource.Keys.InviteSignature, "<p>", siteOptions.Name]}</p>";
        var emailBody = $"{greeting}{linkExpires}{instructions}{pt}{google}{facebook}{withemail}{signoff}";
        await _emailService.SendEmailAsync(email, subject, emailBody, cancellationToken);
        return true;
    }

    /// <summary> Get the link sharing key for a project if it exists, otherwise create a new one. </summary>
    public async Task<string> GetLinkSharingKeyAsync(
        string curUserId,
        string projectId,
        string role,
        string shareLinkType,
        int daysBeforeExpiration
    )
    {
        SFProject project = await GetProjectAsync(projectId);
        if (!CanUserShareRole(curUserId, project, role, out string userRole))
            throw new ForbiddenException();

        string[] availableRoles = GetAvailableRoles(project, userRole);
        if (!availableRoles.Contains(role))
            throw new ForbiddenException();

        // Generate a new link sharing key for the given role
        string key = _securityService.GenerateKey();

        await ProjectSecrets.UpdateAsync(
            p => p.Id == projectId,
            update =>
                update.Add(
                    p => p.ShareKeys,
                    new ShareKey
                    {
                        Key = key,
                        ProjectRole = role,
                        ShareLinkType = shareLinkType,
                        ExpirationTime = DateTime.UtcNow.AddDays(daysBeforeExpiration),
                        CreatedByRole = userRole,
                    }
                )
        );
        return key;
    }

    public async Task ReserveLinkSharingKeyAsync(string curUserId, string shareKey, int daysBeforeExpiration)
    {
        ProjectSecret projectSecret =
            ProjectSecrets.Query().FirstOrDefault(ps => ps.ShareKeys.Any(sk => sk.Key == shareKey))
            ?? throw new DataNotFoundException("Unable to locate shareKey");
        string projectId = projectSecret.Id;
        SFProject project = await GetProjectAsync(projectId);
        if (!IsProjectAdmin(project, curUserId))
            throw new ForbiddenException();

        int index = projectSecret.ShareKeys.FindIndex(sk => sk.Key == shareKey);
        await ProjectSecrets.UpdateAsync(
            p => p.Id == project.Id,
            update =>
                update
                    .Set(p => p.ShareKeys[index].Reserved, true)
                    .Set(p => p.ShareKeys[index].ExpirationTime, DateTime.UtcNow.AddDays(daysBeforeExpiration))
        );
    }

    /// <summary>Cancel an outstanding project invitation.</summary>
    public async Task UninviteUserAsync(string curUserId, string projectId, string emailToUninvite)
    {
        SFProject project = await GetProjectAsync(projectId);
        if (!IsProjectAdmin(project, curUserId))
            throw new ForbiddenException();

        if (!await IsAlreadyInvitedAsync(curUserId, projectId, emailToUninvite))
        {
            // There is not an invitation for this email address
            return;
        }

        await ProjectSecrets.UpdateAsync(
            projectId,
            u => u.RemoveAll(secretSet => secretSet.ShareKeys, shareKey => shareKey.Email == (emailToUninvite))
        );
    }

    /// <summary>Increase the amount of times an auth0 user has been generated using the share key</summary>
    public async Task IncreaseShareKeyUsersGenerated(string shareKey)
    {
        ValidShareKey validShareKey = await CheckShareKeyValidity(shareKey);
        int index = validShareKey.ProjectSecret.ShareKeys.FindIndex(sk => sk.Key == shareKey);
        if (index > -1)
        {
            var usersGenerated = (validShareKey.ShareKey.UsersGenerated ?? 0) + 1;
            await ProjectSecrets.UpdateAsync(
                p => p.Id == validShareKey.Project.Id,
                update => update.Set(p => p.ShareKeys[index].UsersGenerated, usersGenerated)
            );
        }
    }

    /// <summary>Is there already a pending invitation to the project for the specified email address?</summary>
    public async Task<bool> IsAlreadyInvitedAsync(string curUserId, string projectId, string? email)
    {
        SFProject project = await GetProjectAsync(projectId);
        if (!project.UserRoles.TryGetValue(curUserId, out string userRole))
        {
            throw new ForbiddenException();
        }

        string[] availableRoles = GetAvailableRoles(project, userRole);
        bool sharingEnabled =
            availableRoles.Contains(SFProjectRole.CommunityChecker)
            || availableRoles.Contains(SFProjectRole.Commenter)
            || availableRoles.Contains(SFProjectRole.Viewer);
        if (!IsProjectAdmin(project, curUserId) && !(IsOnProject(project, curUserId) && sharingEnabled))
            throw new ForbiddenException();

        if (email == null)
            return false;
        return await ProjectSecrets
            .Query()
            .AnyAsync(p => p.Id == projectId && p.ShareKeys.Any(sk => sk.Email == email));
    }

    /// <summary>Return list of email addresses with outstanding invitations</summary>
    public async Task<IReadOnlyList<InviteeStatus>> InvitedUsersAsync(string curUserId, string projectId)
    {
        SFProject project = await GetProjectAsync(projectId);

        if (!IsProjectAdmin(project, curUserId))
            throw new ForbiddenException();

        SFProjectSecret projectSecret = await ProjectSecrets.GetAsync(projectId);

        DateTime now = DateTime.UtcNow;
        return projectSecret
            .ShareKeys.Where(s => s.Email != null)
            .Select(sk => new InviteeStatus
            {
                Email = sk.Email,
                Role = sk.ProjectRole,
                Expired = sk.ExpirationTime < now,
            })
            .ToArray();
    }

    /// <summary> Check that a share link is valid for a project and add the user to the project. </summary>
    /// <returns>Returns the projectId, which is used by the Angular join component to navigate to the project</returns>
    public async Task<string> JoinWithShareKeyAsync(string curUserId, string shareKey)
    {
        await using IConnection conn = await RealtimeService.ConnectAsync(curUserId);
        ProjectSecret projectSecret =
            ProjectSecrets.Query().FirstOrDefault(ps => ps.ShareKeys.Any(sk => sk.Key == shareKey))
            ?? throw new DataNotFoundException("project_link_is_invalid");
        string projectId = projectSecret.Id;
        ShareKey projectSecretShareKey = projectSecret.ShareKeys.FirstOrDefault(sk => sk.Key == shareKey);

        IDocument<SFProject> projectDoc = await GetProjectDocAsync(projectId, conn);
        SFProject project = projectDoc.Data;
        if (project.UserRoles.ContainsKey(curUserId))
            return projectId;

        if (projectSecretShareKey?.RecipientUserId != null)
        {
            if (projectSecretShareKey.RecipientUserId == curUserId)
            {
                return projectId;
            }
            throw new DataNotFoundException("key_already_used");
        }

        IDocument<User> userDoc = await conn.FetchAsync<User>(curUserId);
        if (!userDoc.IsLoaded)
        {
            throw new DataNotFoundException("user_missing");
        }

        // Attempt to get the role for the user from the Paratext registry
        Attempt<string> attempt = await TryGetProjectRoleAsync(project, curUserId);
        if (attempt.TryResult(out string projectRole))
        {
            await AddUserToProjectAsync(conn, projectDoc, userDoc, projectRole, projectSecretShareKey?.Key);
            return projectId;
        }

        // Ensure the share key is valid for everyone else
        await CheckShareKeyValidity(shareKey);

        if (projectSecretShareKey?.ShareLinkType == ShareLinkType.Anyone)
        {
            await AddUserToProjectAsync(
                conn,
                projectDoc,
                userDoc,
                projectSecretShareKey.ProjectRole,
                projectSecretShareKey.Key
            );
            return projectId;
        }
        // Look for a valid specific user share key.
        if (projectSecretShareKey?.ShareLinkType == ShareLinkType.Recipient)
        {
            await AddUserToProjectAsync(
                conn,
                projectDoc,
                userDoc,
                projectSecretShareKey.ProjectRole,
                projectSecretShareKey.Key
            );
            return projectId;
        }
        throw new DataNotFoundException("project_link_is_invalid");
    }

    /// <summary> Check that a share link is valid and return the corresponding secret key. </summary>
    public async Task<ValidShareKey> CheckShareKeyValidity(string shareKey)
    {
        SFProjectSecret projectSecret = GetProjectSecretByShareKey(shareKey);
        ShareKey projectSecretShareKey = projectSecret.ShareKeys.FirstOrDefault(sk => sk.Key == shareKey);
        SFProject project = await GetProjectAsync(projectSecret.Id);

        // If the key isn't complete
        if (string.IsNullOrWhiteSpace(projectSecretShareKey?.ProjectRole))
        {
            throw new DataNotFoundException("role_not_found");
        }

        // If the key is expired
        if (projectSecretShareKey.ExpirationTime < DateTime.UtcNow)
        {
            throw new DataNotFoundException("key_expired");
        }

        // If the desired role is community checker but community checking is disabled
        if (
            projectSecretShareKey.ProjectRole == SFProjectRole.CommunityChecker
            && !project.CheckingConfig.CheckingEnabled
        )
        {
            throw new DataNotFoundException("role_not_found");
        }

        // If the link was sent by a non-admin and an admin has since disabled non-admin sharing
        if (projectSecretShareKey.CreatedByRole != SFProjectRole.Administrator)
        {
            string[] availableRoles = GetAvailableRoles(project, projectSecretShareKey.CreatedByRole);
            if (!availableRoles.Contains(projectSecretShareKey.ProjectRole))
            {
                throw new DataNotFoundException("role_not_found");
            }
        }

        return new ValidShareKey
        {
            Project = project,
            ProjectSecret = projectSecret,
            ShareKey = projectSecretShareKey,
        };
    }

    public async Task<QueryResults<EventMetric>> GetEventMetricsAsync(
        string curUserId,
        string[] systemRoles,
        string? projectId,
        EventScope[]? scopes,
        string[]? eventTypes,
        DateTime? fromDate = null,
        DateTime? toDate = null,
        int pageIndex = 0,
        int pageSize = int.MaxValue
    )
    {
        ValidatePagingParameters(pageIndex, pageSize);

        if (projectId is not null)
        {
            // Project-specific query
            await using IConnection conn = await RealtimeService.ConnectAsync(curUserId);
            IDocument<SFProject> projectDoc = await conn.FetchAsync<SFProject>(projectId);

            // Ensure that the project exists
            if (!projectDoc.IsLoaded)
            {
                throw new DataNotFoundException("The project does not exist.");
            }

            // The user must be an admin on the project, or have system admin or serval admin permissions
            if (
                !(
                    IsProjectAdmin(projectDoc.Data, curUserId)
                    || systemRoles.Contains(SystemRole.SystemAdmin)
                    || systemRoles.Contains(SystemRole.ServalAdmin)
                )
            )
            {
                throw new ForbiddenException();
            }
        }
        else
        {
            // Site-wide query - only allow SystemAdmin or ServalAdmin
            if (!(systemRoles.Contains(SystemRole.SystemAdmin) || systemRoles.Contains(SystemRole.ServalAdmin)))
            {
                throw new ForbiddenException();
            }
        }

        // Return the event metrics
        return await _eventMetricService.GetEventMetricsAsync(
            projectId,
            scopes,
            eventTypes,
            fromDate,
            toDate,
            pageIndex,
            pageSize
        );
    }

    /// <summary>
    /// Gets the sync history for a project, most recently queued first.
    /// </summary>
    /// <param name="curUserId">The current user identifier.</param>
    /// <param name="systemRoles">The current user's system roles.</param>
    /// <param name="projectId">The project identifier.</param>
    /// <param name="pageIndex">The page index.</param>
    /// <param name="pageSize">The page size.</param>
    /// <returns>The sync metrics for display in the sync log.</returns>
    /// <exception cref="DataNotFoundException">The project does not exist.</exception>
    /// <exception cref="ForbiddenException">The user does not have permission to view the sync log.</exception>
    /// <exception cref="FormatException">The page index or page size is invalid.</exception>
    /// <remarks>Error details are only included for serval administrators and system administrators.</remarks>
    public async Task<QueryResults<SyncMetricsDisplay>> GetSyncMetricsAsync(
        string curUserId,
        string[] systemRoles,
        string projectId,
        int pageIndex,
        int pageSize
    )
    {
        ValidatePagingParameters(pageIndex, pageSize);

        SFProject project = await GetProjectAsync(projectId);

        // Anyone who can view the sync page can view the sync log, but only serval administrators
        // and system administrators can see the error details
        bool isSiteAdmin = systemRoles.Contains(SystemRole.SystemAdmin) || systemRoles.Contains(SystemRole.ServalAdmin);
        if (!isSiteAdmin && !_projectRights.HasRight(project, curUserId, SFProjectDomain.Texts, Operation.Edit))
        {
            throw new ForbiddenException();
        }

        bool canSeeErrorDetails = isSiteAdmin;

        IQueryable<SyncMetrics> query = _syncMetrics.Query().Where(m => m.ProjectRef == projectId);
        var countTask = query.CountAsync();

        // Project in the database query so that the log entries are never retrieved
        var resultsTask = query
            .OrderByDescending(m => m.DateQueued)
            .Skip(pageIndex * pageSize)
            .Take(pageSize)
            .Select(m => new SyncMetricsDisplay
            {
                Id = m.Id,
                DateQueued = m.DateQueued,
                DateStarted = m.DateStarted,
                DateFinished = m.DateFinished,
                Status = m.Status,
                UserRef = m.UserRef,
                ErrorDetails = canSeeErrorDetails ? m.ErrorDetails : null,
            })
            .ToListAsync();

        await Task.WhenAll(countTask, resultsTask);

        return new QueryResults<SyncMetricsDisplay> { Results = resultsTask.Result, UnpagedCount = countTask.Result };
    }

    /// <exception cref="FormatException">The page index or page size is invalid.</exception>
    private static void ValidatePagingParameters(int pageIndex, int pageSize)
    {
        if (pageIndex < 0)
        {
            throw new FormatException($"{nameof(pageIndex)} is not a valid page index.");
        }

        if (pageSize <= 0)
        {
            throw new FormatException($"{nameof(pageSize)} is not a valid page size.");
        }
    }

    public SFProjectSecret GetProjectSecretByShareKey(string shareKey)
    {
        SFProjectSecret projectSecret =
            ProjectSecrets.Query().FirstOrDefault(ps => ps.ShareKeys.Any(sk => sk.Key == shareKey))
            ?? throw new DataNotFoundException("project_link_is_invalid");
        return projectSecret;
    }

    /// <summary> Determine if the specified project is an active source project. </summary>
    public bool IsSourceProject(string projectId) =>
        RealtimeService
            .QuerySnapshots<SFProject>()
            .Any(p =>
                (p.TranslateConfig.Source != null && p.TranslateConfig.Source.ProjectRef == projectId)
                || p.TranslateConfig.DraftConfig.DraftingSources.Any(s => s.ProjectRef == projectId)
                || p.TranslateConfig.DraftConfig.TrainingSources.Any(s => s.ProjectRef == projectId)
            );

    public async Task<IEnumerable<TransceleratorQuestion>> TransceleratorQuestionsAsync(
        string curUserId,
        string projectId
    )
    {
        await using IConnection conn = await RealtimeService.ConnectAsync(curUserId);
        IDocument<SFProject> projectDoc = await GetProjectDocAsync(projectId, conn);
        if (!_projectRights.HasRight(projectDoc.Data, curUserId, SFProjectDomain.Questions, Operation.Create))
        {
            throw new ForbiddenException();
        }

        return _transceleratorService.Questions(projectDoc.Data.ParatextId);
    }

    /// <summary>
    /// Ensures that the <see cref="WritingSystem"/> Tag is not null.
    /// </summary>
    /// <param name="curUserId">The current user identifier.</param>
    /// <param name="projectId">The project identifier.</param>
    /// <returns>The asynchronous task.</returns>
    /// <remarks>
    /// This public method exists for the Serval Migration utility.
    /// </remarks>
    public async Task EnsureWritingSystemTagIsSetAsync(string curUserId, string projectId)
    {
        await using IConnection conn = await RealtimeService.ConnectAsync(curUserId);
        IDocument<SFProject> projectDoc = await GetProjectDocAsync(projectId, conn);
        await EnsureWritingSystemTagIsSetAsync(curUserId, projectDoc, null);
    }

    /// <summary>
    /// Creates or updates audio timing data.
    /// </summary>
    /// <param name="userId">The user identifier</param>
    /// <param name="projectId">The project identifier.</param>
    /// <param name="book">The book number.</param>
    /// <param name="chapter">The chapter number.</param>
    /// <param name="timingData">A collection of timing data for the audio file.</param>
    /// <param name="audioUrl">The uploaded audio file URL.</param>
    /// <returns>The asynchronous task.</returns>
    /// <exception cref="DataNotFoundException">The project does not exist.</exception>
    /// <exception cref="ForbiddenException">The user is not an administrator.</exception>
    public async Task CreateAudioTimingData(
        string userId,
        string projectId,
        int book,
        int chapter,
        List<AudioTiming> timingData,
        string audioUrl
    )
    {
        await using IConnection conn = await RealtimeService.ConnectAsync(userId);
        IDocument<SFProject> projectDoc = await GetProjectDocAsync(projectId, conn);
        if (!_projectRights.HasRight(projectDoc.Data, userId, SFProjectDomain.TextAudio, Operation.Create))
        {
            throw new ForbiddenException();
        }

        string textAudioId = TextAudio.GetDocId(projectDoc.Id, book, chapter);
        IDocument<TextAudio> textAudioDoc = await conn.FetchOrCreateAsync(
            textAudioId,
            () =>
                new TextAudio
                {
                    OwnerRef = userId,
                    ProjectRef = projectId,
                    // TODO (scripture audio) Should the ID be set here? How does the DataId differ from the document ID?
                    DataId = textAudioId,
                },
            source: null
        );

        await textAudioDoc.SubmitJson0OpAsync(op =>
        {
            // TODO (scripture audio) get mimetype from client and make sure it is an acceptable value
            op.Set(ta => ta.MimeType, "audio/mp3");
            op.Set(ta => ta.AudioUrl, audioUrl);
            op.Set(ta => ta.Timings, timingData);
        });

        int textIndex = projectDoc.Data.Texts.FindIndex(t => t.BookNum == book);
        int chapterIndex = projectDoc.Data.Texts[textIndex].Chapters.FindIndex(c => c.Number == chapter);
        await projectDoc.SubmitJson0OpAsync(op =>
            op.Set(pd => pd.Texts[textIndex].Chapters[chapterIndex].HasAudio, true)
        );
    }

    /// <summary>
    /// Deletes the audio timing data.
    /// </summary>
    /// <param name="userId">The user identifier</param>
    /// <param name="projectId">The project identifier.</param>
    /// <param name="book">The book number.</param>
    /// <param name="chapter">The chapter number.</param>
    /// <returns>The asynchronous task.</returns>
    /// <exception cref="DataNotFoundException">
    /// The project does not exist or the audio timing data does not exist.
    /// </exception>
    /// <exception cref="ForbiddenException">The user is not an administrator.</exception>
    public async Task DeleteAudioTimingData(string userId, string projectId, int book, int chapter)
    {
        await using IConnection conn = await RealtimeService.ConnectAsync(userId);
        IDocument<SFProject> projectDoc = await GetProjectDocAsync(projectId, conn);
        if (!_projectRights.HasRight(projectDoc.Data, userId, SFProjectDomain.TextAudio, Operation.Delete))
        {
            throw new ForbiddenException();
        }

        string textAudioId = TextAudio.GetDocId(projectDoc.Id, book, chapter);
        IDocument<TextAudio> textAudioDoc = await conn.FetchAsync<TextAudio>(textAudioId);
        if (!textAudioDoc.IsLoaded)
        {
            // TODO (scripture audio) Do we really want to throw when the data we are trying to delete is not found?
            // We can still try to set HasAudio to false on the project
            throw new DataNotFoundException("The audio timing data does not exist.");
        }
        await textAudioDoc.DeleteAsync();

        int textIndex = projectDoc.Data.Texts.FindIndex(t => t.BookNum == book);
        int chapterIndex = projectDoc.Data.Texts[textIndex].Chapters.FindIndex(c => c.Number == chapter);
        await projectDoc.SubmitJson0OpAsync(op =>
            op.Set(pd => pd.Texts[textIndex].Chapters[chapterIndex].HasAudio, false)
        );
    }

    public async Task SetPreTranslateAsync(string curUserId, string[] systemRoles, string projectId, bool preTranslate)
    {
        if (!(systemRoles.Contains(SystemRole.SystemAdmin) || systemRoles.Contains(SystemRole.ServalAdmin)))
            throw new ForbiddenException();

        await using IConnection conn = await RealtimeService.ConnectAsync(curUserId);
        IDocument<SFProject> projectDoc = await GetProjectDocAsync(projectId, conn);
        await projectDoc.SubmitJson0OpAsync(op => op.Set(p => p.TranslateConfig.PreTranslate, preTranslate));
    }

    public async Task SetServalConfigAsync(
        string curUserId,
        string[] systemRoles,
        string projectId,
        string? servalConfig
    )
    {
        if (!systemRoles.Contains(SystemRole.ServalAdmin))
            throw new ForbiddenException();

        // Normalize whitespace and empty values to null
        if (string.IsNullOrWhiteSpace(servalConfig))
            servalConfig = null;

        // Ensure that the config is valid JSON
        if (servalConfig is not null)
            JObject.Parse(servalConfig);

        await using IConnection conn = await RealtimeService.ConnectAsync(curUserId);
        IDocument<SFProject> projectDoc = await GetProjectDocAsync(projectId, conn);
        await projectDoc.SubmitJson0OpAsync(op =>
            op.Set(p => p.TranslateConfig.DraftConfig.ServalConfig, servalConfig)
        );
    }

    public async Task SetDraftSourcesAsync(
        string curUserId,
        string[] systemRoles,
        string projectId,
        string[] draftingSourcesParatextIds,
        string[] trainingSourcesParatextIds
    )
    {
        if (!systemRoles.Contains(SystemRole.ServalAdmin))
            throw new ForbiddenException();

        string[] draftingIds = [.. draftingSourcesParatextIds];
        string[] trainingIds = [.. trainingSourcesParatextIds];
        var allParatextIds = new HashSet<string>(draftingIds.Concat(trainingIds));

        Dictionary<string, SFProject> sourceProjectMap = RealtimeService
            .QuerySnapshots<SFProject>()
            .Where(p => allParatextIds.Contains(p.ParatextId))
            .ToDictionary(p => p.ParatextId);

        TranslateSource BuildSource(string paratextId)
        {
            SFProject p =
                sourceProjectMap.GetValueOrDefault(paratextId)
                ?? throw new DataNotFoundException(
                    $"Specified source Paratext project {paratextId} not found in Scripture Forge."
                );
            return new TranslateSource
            {
                IsRightToLeft = p.IsRightToLeft,
                ParatextId = paratextId,
                ProjectRef = p.Id,
                Name = p.Name,
                ShortName = p.ShortName,
                WritingSystem = new WritingSystem
                {
                    Region = p.WritingSystem.Region,
                    Script = p.WritingSystem.Script,
                    Tag = p.WritingSystem.Tag,
                },
            };
        }

        await using IConnection conn = await RealtimeService.ConnectAsync(curUserId);
        IDocument<SFProject> projectDoc = await GetProjectDocAsync(projectId, conn);

        List<TranslateSource> draftingSources = [.. draftingIds.Select(BuildSource)];
        List<TranslateSource> trainingSources = [.. trainingIds.Select(BuildSource)];
        HashSet<string> allSourceRefs = [.. draftingSources.Concat(trainingSources).Select(s => s.ProjectRef)];

        if (allSourceRefs.Contains(projectId))
            throw new InvalidOperationException("A project cannot be its own source.");

        await projectDoc.SubmitJson0OpAsync(op =>
        {
            op.Set(p => p.TranslateConfig.DraftConfig.DraftingSources, draftingSources);
            op.Set(p => p.TranslateConfig.DraftConfig.TrainingSources, trainingSources);
        });
    }

    public async Task UpdateDraftSourcesAsync(
        string curUserId,
        string projectId,
        DraftSourceConfiguration draftSourceConfiguration
    )
    {
        // Connect to the realtime server
        await using IConnection conn = await RealtimeService.ConnectAsync(curUserId);
        IDocument<SFProject> projectDoc = await conn.FetchAsync<SFProject>(projectId);
        if (!projectDoc.IsLoaded)
            throw new DataNotFoundException("The project does not exist.");
        if (!IsProjectAdmin(projectDoc.Data, curUserId) && !IsProjectTranslator(projectDoc.Data, curUserId))
            throw new ForbiddenException();

        // Require the drafting sources or training sources to be configured
        if (
            draftSourceConfiguration?.DraftingSourcesParatextIds is not { Length: > 0 }
            || draftSourceConfiguration.TrainingSourcesParatextIds is not { Length: > 0 }
        )
            throw new InvalidOperationException("The draft sources and training sources must be specified");

        string targetParatextId = projectDoc.Data.ParatextId;
        if (
            draftSourceConfiguration.DraftingSourcesParatextIds.Contains(targetParatextId)
            || draftSourceConfiguration.TrainingSourcesParatextIds.Contains(targetParatextId)
        )
            throw new InvalidOperationException("A project cannot be its own source.");

        // Get the list of projects for setting the drafting sources or training sources
        Attempt<UserSecret> userSecretAttempt = await _userSecrets.TryGetAsync(curUserId);
        if (!userSecretAttempt.TryResult(out UserSecret userSecret))
            throw new DataNotFoundException("The user does not exist.");
        IReadOnlyList<ParatextProject> ptProjects = await _paratextService.GetProjectsAsync(userSecret);

        // Only get the resources if at least one of the paratext ids is a resource id
        IReadOnlyList<ParatextResource> resources = [];
        if (
            draftSourceConfiguration.DraftingSourcesParatextIds.Any(_paratextService.IsResource)
            || draftSourceConfiguration.TrainingSourcesParatextIds.Any(_paratextService.IsResource)
        )
        {
            resources = await _paratextService.GetResourcesAsync(curUserId);
        }

        // Get the drafting sources
        List<string> sourceParatextIds = [];
        List<TranslateSource> draftingSources = [];
        foreach (string paratextId in draftSourceConfiguration.DraftingSourcesParatextIds)
        {
            TranslateSource translateSource = await GetTranslateSourceAsync(
                conn,
                curUserId,
                paratextId,
                skipSync: false,
                // Only update permissions if this project is different to the preceding projects
                updatePermissions: !sourceParatextIds.Contains(paratextId),
                ptProjects,
                resources,
                projectDoc.Data.UserRoles
            );

            // Add the project to the drafting sources
            draftingSources.Add(translateSource);
            sourceParatextIds.Add(translateSource.ParatextId);
        }

        // Get the training sources
        List<TranslateSource> trainingSources = [];
        foreach (string paratextId in draftSourceConfiguration.TrainingSourcesParatextIds)
        {
            TranslateSource translateSource = await GetTranslateSourceAsync(
                conn,
                curUserId,
                paratextId,
                // Only update permissions or sync if this project is different to the preceding projects
                skipSync: sourceParatextIds.Contains(paratextId),
                updatePermissions: !sourceParatextIds.Contains(paratextId),
                ptProjects,
                resources,
                projectDoc.Data.UserRoles
            );

            // Add the project to the training sources
            trainingSources.Add(translateSource);
            sourceParatextIds.Add(translateSource.ParatextId);
        }

        await projectDoc.SubmitJson0OpAsync(op =>
        {
            UpdateSetting(op, p => p.TranslateConfig.DraftConfig.TrainingSources, trainingSources);
            UpdateSetting(op, p => p.TranslateConfig.DraftConfig.DraftingSources, draftingSources);
            UpdateSetting(
                op,
                p => p.TranslateConfig.DraftConfig.LastSelectedTrainingDataFiles,
                draftSourceConfiguration.SelectedTrainingDataFiles
            );
        });

        // See if the target project needs to be synced
        if (projectDoc.Data.Sync.LastSyncSuccessful == false)
        {
            await _syncService.SyncAsync(new SyncConfig { ProjectId = projectId, UserId = curUserId });
        }
    }

    public Task<string> GetProjectIdFromParatextIdAsync(string[] systemRoles, string paratextId)
    {
        if (!(systemRoles.Contains(SystemRole.ServalAdmin) || systemRoles.Contains(SystemRole.SystemAdmin)))
            throw new ForbiddenException();

        if (string.IsNullOrWhiteSpace(paratextId))
            throw new InvalidOperationException("The Paratext ID must be provided.");

        SFProject project =
            RealtimeService
                .QuerySnapshots<SFProject>()
                .FirstOrDefault(p => string.Equals(p.ParatextId, paratextId, StringComparison.Ordinal))
            ?? throw new DataNotFoundException("The project does not exist.");

        return Task.FromResult(project.Id);
    }

    public async Task SetUsfmConfigAsync(string curUserId, string projectId, DraftUsfmConfig config)
    {
        await using IConnection conn = await RealtimeService.ConnectAsync(curUserId);
        IDocument<SFProject> projectDoc = await GetProjectDocAsync(projectId, conn);
        if (!HasParatextRole(projectDoc.Data, curUserId))
            throw new ForbiddenException();
        await projectDoc.SubmitJson0OpAsync(op => op.Set(p => p.TranslateConfig.DraftConfig.UsfmConfig, config));
    }

    /// <summary>
    /// Updates the source configuration for any projects that reference the specified project.
    /// </summary>
    /// <param name="projectId">The project identifier.</param>
    /// <param name="settings">The Paratext settings for the project.</param>
    /// <returns>An asynchronous task.</returns>
    /// <remarks>This should only be called on sync.</remarks>
    public async Task UpdateProjectReferencesAsync(string projectId, ParatextSettings settings)
    {
        // Get the projects referencing the specified project id
        string[] sourceProjectIds =
        [
            .. RealtimeService
                .QuerySnapshots<SFProject>()
                .Where(p =>
                    (p.TranslateConfig.Source != null && p.TranslateConfig.Source.ProjectRef == projectId)
                    || p.TranslateConfig.DraftConfig.DraftingSources.Any(s => s.ProjectRef == projectId)
                    || p.TranslateConfig.DraftConfig.TrainingSources.Any(s => s.ProjectRef == projectId)
                )
                .Select(p => p.Id),
        ];

        // Connect without a username, as there is no guarantee a user will have access to all projects referencing this one.
        await using IConnection conn = await RealtimeService.ConnectAsync();
        foreach (string sourceProjectId in sourceProjectIds)
        {
            IDocument<SFProject> projectDoc = conn.Get<SFProject>(sourceProjectId);
            await projectDoc.FetchAsync();
            if (!projectDoc.IsLoaded)
            {
                // The project does not exist, so there is nothing to update
                continue;
            }

            await projectDoc.SubmitJson0OpAsync(op =>
            {
                if (projectDoc.Data.TranslateConfig.Source?.ProjectRef == projectId)
                {
                    op.Set(p => p.TranslateConfig.Source.IsRightToLeft, settings.IsRightToLeft);
                    if (settings.LanguageTag is not null)
                    {
                        op.Set(pd => pd.TranslateConfig.Source.WritingSystem.Tag, settings.LanguageTag);
                    }

                    if (settings.LanguageScript is not null)
                    {
                        op.Set(pd => pd.TranslateConfig.Source.WritingSystem.Script, settings.LanguageScript);
                    }

                    if (settings.LanguageRegion is not null)
                    {
                        op.Set(pd => pd.TranslateConfig.Source.WritingSystem.Region, settings.LanguageRegion);
                    }

                    if (settings.FullName is not null)
                    {
                        op.Set(pd => pd.TranslateConfig.Source.Name, settings.FullName);
                    }
                }

                for (int i = 0; i < projectDoc.Data.TranslateConfig.DraftConfig.TrainingSources.Count; i++)
                {
                    // Skip training sources that are not the specified project
                    if (projectDoc.Data.TranslateConfig.DraftConfig.TrainingSources[i].ProjectRef != projectId)
                    {
                        continue;
                    }

                    // Copy to a local variable to capture scope
                    int index = i;
                    op.Set(
                        p => p.TranslateConfig.DraftConfig.TrainingSources[index].IsRightToLeft,
                        settings.IsRightToLeft
                    );
                    if (settings.LanguageTag is not null)
                    {
                        op.Set(
                            pd => pd.TranslateConfig.DraftConfig.TrainingSources[index].WritingSystem.Tag,
                            settings.LanguageTag
                        );
                    }

                    if (settings.LanguageScript is not null)
                    {
                        op.Set(
                            pd => pd.TranslateConfig.DraftConfig.TrainingSources[index].WritingSystem.Script,
                            settings.LanguageScript
                        );
                    }

                    if (settings.LanguageRegion is not null)
                    {
                        op.Set(
                            pd => pd.TranslateConfig.DraftConfig.TrainingSources[index].WritingSystem.Region,
                            settings.LanguageRegion
                        );
                    }

                    if (settings.FullName is not null)
                    {
                        op.Set(pd => pd.TranslateConfig.DraftConfig.TrainingSources[index].Name, settings.FullName);
                    }
                }

                for (int i = 0; i < projectDoc.Data.TranslateConfig.DraftConfig.DraftingSources.Count; i++)
                {
                    // Skip drafting sources that are not the specified project
                    if (projectDoc.Data.TranslateConfig.DraftConfig.DraftingSources[i].ProjectRef != projectId)
                    {
                        continue;
                    }

                    // Copy to a local variable to capture scope
                    int index = i;
                    op.Set(
                        p => p.TranslateConfig.DraftConfig.DraftingSources[index].IsRightToLeft,
                        settings.IsRightToLeft
                    );
                    if (settings.LanguageTag is not null)
                    {
                        op.Set(
                            pd => pd.TranslateConfig.DraftConfig.DraftingSources[index].WritingSystem.Tag,
                            settings.LanguageTag
                        );
                    }

                    if (settings.LanguageScript is not null)
                    {
                        op.Set(
                            pd => pd.TranslateConfig.DraftConfig.DraftingSources[index].WritingSystem.Script,
                            settings.LanguageScript
                        );
                    }

                    if (settings.LanguageRegion is not null)
                    {
                        op.Set(
                            pd => pd.TranslateConfig.DraftConfig.DraftingSources[index].WritingSystem.Region,
                            settings.LanguageRegion
                        );
                    }

                    if (settings.FullName is not null)
                    {
                        op.Set(pd => pd.TranslateConfig.DraftConfig.DraftingSources[index].Name, settings.FullName);
                    }
                }
            });
        }
    }

    protected override async Task AddUserToProjectAsync(
        IConnection conn,
        IDocument<SFProject> projectDoc,
        IDocument<User> userDoc,
        string projectRole,
        string? shareKey = null
    )
    {
        // Check if a project user config already exists
        var projectUserConfig = await conn.FetchAsync<SFProjectUserConfig>(
            SFProjectUserConfig.GetDocId(projectDoc.Id, userDoc.Id)
        );
        if (!projectUserConfig.IsLoaded)
        {
            await conn.CreateAsync(
                SFProjectUserConfig.GetDocId(projectDoc.Id, userDoc.Id),
                new SFProjectUserConfig { ProjectRef = projectDoc.Id, OwnerRef = userDoc.Id },
                source: null
            );
        }
        // Listeners can now assume the ProjectUserConfig is ready when the user is added.
        await base.AddUserToProjectAsync(conn, projectDoc, userDoc, projectRole, shareKey);
        if (SFProjectRole.IsParatextRole(projectRole))
        {
            UserSecret userSecret = _userSecrets.Query().FirstOrDefault(u => u.Id == userDoc.Id);
            if (userSecret == null)
            {
                // No user secret means we cannot get a Paratext username. Skip adding the user to ParatextUsers
                return;
            }

            string username = _paratextService.GetParatextUsername(userSecret);
            int index = projectDoc.Data.ParatextUsers.FindIndex(u => u.Username == username);
            if (index > -1)
                await projectDoc.SubmitJson0OpAsync(op =>
                {
                    op.Set(p => p.ParatextUsers[index].SFUserId, userDoc.Id);
                    op.Set(p => p.ParatextUsers[index].Role, projectRole);
                });
            else
            {
                await projectDoc.SubmitJson0OpAsync(
                    op =>
                        op.Add(
                            p => p.ParatextUsers,
                            new ParatextUserProfile
                            {
                                SFUserId = userDoc.Id,
                                Username = username,
                                Role = projectRole,
                                OpaqueUserId = _guidService.NewObjectId(),
                            }
                        ),
                    new SubmitOptions<SFProject>
                    {
                        DuplicateKeyCheck = p => p.ParatextUsers.Any(u => u.Username == username),
                        ThrowOnDuplicateKey = false,
                    }
                );
            }
        }

        // Update book and chapter permissions on SF project/resource, but only if user
        // has a role on the PT project or permissions to the DBL resource. These permissions are needed
        // in order to query the PT roles and DBL permissions of other SF project/resource users.
        if ((await TryGetProjectRoleAsync(projectDoc.Data, userDoc.Id)).Success)
        {
            await UpdatePermissionsAsync(userDoc.Id, projectDoc);
        }

        // Add to the source projects, if required
        await AddUserToSourceProjectAsync(conn, projectDoc.Data.TranslateConfig.Source, userDoc, shareKey);
        IEnumerable<TranslateSource> translateSources = projectDoc
            .Data.TranslateConfig.DraftConfig.DraftingSources.Concat(
                projectDoc.Data.TranslateConfig.DraftConfig.TrainingSources
            )
            .GroupBy(s => s.ProjectRef)
            .Select(g => g.First());
        foreach (TranslateSource translateSource in translateSources)
        {
            await AddUserToSourceProjectAsync(conn, translateSource, userDoc, shareKey);
        }
    }

    /// <summary>
    /// Checks Paratext if User Role has changed and syncs the role and permissions to the SF project.
    /// </summary>
    public async Task SyncUserRoleAsync(string curUserId, string projectId)
    {
        await using IConnection conn = await RealtimeService.ConnectAsync(curUserId);
        IDocument<SFProject> projectDoc = await GetProjectDocAsync(projectId, conn);

        // Throwing a ForbiddenException so the user is notified to contact the project administrator.
        // We do not want to inadvertently remove the user from the project if there was an issue
        // connecting to the Paratext registry.
        if (!(await TryGetProjectRoleAsync(projectDoc.Data, curUserId)).TryResult(out string ptRole))
            throw new ForbiddenException();

        bool userRoleChangeRequiresSync =
            projectDoc.Data.UserRoles[curUserId] is not (SFProjectRole.Administrator or SFProjectRole.Translator)
            && ptRole is SFProjectRole.Administrator or SFProjectRole.Translator;
        if (projectDoc.Data.UserRoles[curUserId] != ptRole)
        {
            await projectDoc.SubmitJson0OpAsync(op =>
            {
                op.Set(p => p.UserRoles[curUserId], ptRole);
                int index = projectDoc.Data.ParatextUsers.FindIndex(u => u.SFUserId == curUserId);
                if (index > -1)
                    op.Set(p => p.ParatextUsers[index].Role, ptRole);
            });
        }

        // If the user can now write text, we should sync to see if there are new permissions for them.
        if (userRoleChangeRequiresSync)
        {
            await _syncService.SyncAsync(new SyncConfig { ProjectId = projectId, UserId = curUserId });
        }
        else
        {
            await UpdatePermissionsAsync(curUserId, projectDoc);
        }
    }

    /// <summary>
    /// Update all user permissions on books and chapters in an SF project, from PT project permissions. For Paratext
    /// projects, permissions are acquired from ScrText objects, and so presumably only what was received from
    /// Paratext in the last synchronize. For Resources, permissions are fetched from a DBL server, and so permissions
    /// may be ahead of the last sync.
    /// Note that this method is not necessarily applying permissions for user `curUserId`, but rather using that
    /// user to perform PT queries and set values in the SF DB.
    /// </summary>
    public async Task UpdatePermissionsAsync(
        string curUserId,
        IDocument<SFProject> projectDoc,
        IReadOnlyList<ParatextProjectUser>? users = null,
        IReadOnlyList<int>? books = null,
        CancellationToken token = default
    )
    {
        Attempt<UserSecret> userSecretAttempt = await _userSecrets.TryGetAsync(curUserId, token);
        if (!userSecretAttempt.TryResult(out UserSecret userSecret))
        {
            throw new DataNotFoundException("No matching user secrets found.");
        }

        string paratextId = projectDoc.Data.ParatextId;
        HashSet<int> booksInProject = [.. books ?? _paratextService.GetBookList(userSecret, paratextId)];
        users ??= await _paratextService.GetParatextUsersAsync(userSecret, projectDoc.Data, token);
        IReadOnlyDictionary<string, string> ptUsernameMapping = users
            .Where(u => !string.IsNullOrWhiteSpace(u.Id) && !string.IsNullOrWhiteSpace(u.Username))
            .ToDictionary(u => u.Id, u => u.Username);
        bool isResource = _paratextService.IsResource(paratextId);
        // Place to collect all chapter permissions to record in the project.
        var projectChapterPermissions =
            new List<(int bookIndex, int chapterIndex, Dictionary<string, string> chapterPermissions)>();
        // Place to collect all book permissions to record in the project.
        var projectBookPermissions = new List<(int bookIndex, Dictionary<string, string> bookPermissions)>();

        Dictionary<string, string> resourcePermissions = null;
        if (isResource)
        {
            // Note that DBL specifies permission for a resource with granularity of the whole resource. We will
            // write in the SF DB that whole-resource permission but on each book and chapter.
            resourcePermissions = await _paratextService.GetPermissionsAsync(
                userSecret,
                projectDoc.Data,
                ptUsernameMapping,
                0,
                0,
                token
            );
        }

        foreach (int bookNum in booksInProject)
        {
            int textIndex = projectDoc.Data.Texts.FindIndex(t => t.BookNum == bookNum);
            if (textIndex == -1)
            {
                // Project does not contain specified book.
                // This is expected if a user is connecting a project for the first time, as the project may not
                // have been synchronized yet.
                continue;
            }
            Models.TextInfo text = projectDoc.Data.Texts[textIndex];
            List<Chapter> chapters = text.Chapters;
            Dictionary<string, string> bookPermissions;
            IEnumerable<(
                int bookIndex,
                int chapterIndex,
                Dictionary<string, string> chapterPermissions
            )> chapterPermissionsInBook;

            if (isResource)
            {
                // Do not write any read permissions for resources
                bookPermissions = resourcePermissions
                    .Where(kvp => kvp.Value != TextInfoPermission.Read)
                    .ToDictionary(kvp => kvp.Key, kvp => kvp.Value);

                // Chapter permissions will not vary from book permissions for resources
                chapterPermissionsInBook = chapters.Select(
                    (_, chapterIndex) => (textIndex, chapterIndex, new Dictionary<string, string>())
                );
            }
            else
            {
                bookPermissions = await _paratextService.GetPermissionsAsync(
                    userSecret,
                    projectDoc.Data,
                    ptUsernameMapping,
                    bookNum,
                    0,
                    token
                );

                // Get the project permissions for the chapters
                chapterPermissionsInBook = await Task.WhenAll(
                    chapters.Select(
                        async (Chapter chapter, int chapterIndex) =>
                        {
                            Dictionary<string, string> chapterPermissions = await _paratextService.GetPermissionsAsync(
                                userSecret,
                                projectDoc.Data,
                                ptUsernameMapping,
                                bookNum,
                                chapter.Number,
                                token
                            );

                            // Only save chapter permissions where they differ from the book permissions
                            chapterPermissions = chapterPermissions
                                .Where(kvp =>
                                    !bookPermissions.TryGetValue(kvp.Key, out string bookPermission)
                                    || bookPermission != kvp.Value
                                )
                                .ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
                            return (textIndex, chapterIndex, chapterPermissions);
                        }
                    )
                );

                // Only save write permissions - all other users will have read if they are on the project
                bookPermissions = bookPermissions
                    .Where(kvp => kvp.Value != TextInfoPermission.Read)
                    .ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
            }

            projectChapterPermissions.AddRange(chapterPermissionsInBook);
            projectBookPermissions.Add((textIndex, bookPermissions));
        }

        // Build a list of permission changes
        List<(int bookIndex, int? chapterIndex, string userId, string? permission)> changes = [];
        foreach (
            (int bookIndex, Dictionary<string, string> oldBookPermissions) in projectDoc.Data.Texts.Select(
                (t, i) => (i, t.Permissions)
            )
        )
        {
            // Update the permission at a book level
            Dictionary<string, string> newBookPermissions = projectBookPermissions
                .SingleOrDefault(p => p.bookIndex == bookIndex)
                .bookPermissions;

            // If we are only updating a subset of books, skip updating permissions for other books
            if (newBookPermissions is null)
                continue;

            foreach ((string userId, string oldPermission) in oldBookPermissions)
            {
                if (!newBookPermissions.TryGetValue(userId, out string newPermission))
                {
                    // Remove permission
                    changes.Add((bookIndex, null, userId, null));
                }
                else if (newPermission != oldPermission)
                {
                    // Update permission
                    changes.Add((bookIndex, null, userId, newPermission));
                }
            }

            foreach ((string userId, string permission) in newBookPermissions)
            {
                if (!oldBookPermissions.ContainsKey(userId))
                {
                    // Add permission
                    changes.Add((bookIndex, null, userId, permission));
                }
            }

            // Update permissions for each chapter in the book
            foreach (
                (int chapterIndex, Dictionary<string, string> oldChapterPermissions) in projectDoc
                    .Data.Texts[bookIndex]
                    .Chapters.Select((c, i) => (i, c.Permissions))
            )
            {
                // Update the permission at a chapter level
                Dictionary<string, string> newChapterPermissions =
                    projectChapterPermissions
                        .SingleOrDefault(p => p.bookIndex == bookIndex && p.chapterIndex == chapterIndex)
                        .chapterPermissions
                    ?? [];

                foreach ((string userId, string oldPermission) in oldChapterPermissions)
                {
                    if (!newChapterPermissions.TryGetValue(userId, out string newPermission))
                    {
                        // Remove permission
                        changes.Add((bookIndex, chapterIndex, userId, null));
                    }
                    else if (newPermission != oldPermission)
                    {
                        // Update permission
                        changes.Add((bookIndex, chapterIndex, userId, newPermission));
                    }
                }

                foreach ((string userId, string permission) in newChapterPermissions)
                {
                    if (!oldChapterPermissions.ContainsKey(userId))
                    {
                        // Add permission
                        changes.Add((bookIndex, chapterIndex, userId, permission));
                    }
                }
            }
        }

        // Update the project document in batches of 1000
        const int batchSize = 1000;
        foreach (
            (int bookIndex, int? chapterIndex, string userId, string? permission)[] batch in changes.Chunk(batchSize)
        )
        {
            await projectDoc.SubmitJson0OpAsync(op =>
            {
                foreach ((int bookIndex, int? chapterIndex, string userId, string? permission) in batch)
                {
                    if (chapterIndex is null)
                    {
                        // Update book permissions
                        if (permission is null)
                        {
                            op.Unset(pd => pd.Texts[bookIndex].Permissions[userId]);
                        }
                        else
                        {
                            op.Set(pd => pd.Texts[bookIndex].Permissions[userId], permission);
                        }
                    }
                    else
                    {
                        // Update chapter permissions
                        if ((permission ?? TextInfoPermission.None) == TextInfoPermission.None)
                        {
                            op.Unset(pd => pd.Texts[bookIndex].Chapters[chapterIndex!.Value].Permissions[userId]);
                        }
                        else
                        {
                            op.Set(
                                pd => pd.Texts[bookIndex].Chapters[chapterIndex!.Value].Permissions[userId],
                                permission
                            );
                        }
                    }
                }
            });
        }
    }

    [Obsolete("Use MachineApiService.ApplyPreTranslationToProjectAsync instead. Deprecated 2025-12")]
    public async Task AddChaptersAsync(string userId, string projectId, int book, int[] chapters)
    {
        await using IConnection conn = await RealtimeService.ConnectAsync();
        IDocument<SFProject> projectDoc = await conn.FetchAsync<SFProject>(projectId);
        if (!projectDoc.IsLoaded)
        {
            throw new DataNotFoundException("The project does not exist.");
        }

        int textIndex = projectDoc.Data.Texts.FindIndex(t => t.BookNum == book);
        if (textIndex == -1)
        {
            throw new DataNotFoundException("The book does not exist.");
        }

        if (
            !projectDoc.Data.Texts[textIndex].Permissions.TryGetValue(userId, out string permission)
            || permission != TextInfoPermission.Write
        )
        {
            throw new ForbiddenException();
        }

        IEnumerable<int> chaptersToAdd = chapters.Except(
            projectDoc.Data.Texts[textIndex].Chapters.Select(c => c.Number)
        );
        await projectDoc.SubmitJson0OpAsync(op =>
        {
            IList<Chapter> chapters = [.. projectDoc.Data.Texts[textIndex].Chapters];
            foreach (int chapter in chaptersToAdd)
            {
                chapters.Add(
                    new Chapter
                    {
                        Number = chapter,
                        Permissions = new Dictionary<string, string> { { userId, TextInfoPermission.Write } },
                        IsValid = true,
                        LastVerse = 0,
                    }
                );
            }
            chapters.Sort((a, b) => a.Number - b.Number);
            op.Set(pd => pd.Texts[textIndex].Chapters, chapters);
        });
    }

    /// <summary>
    /// Ensures that a user can apply a draft to at least one of the chapters specified.
    /// </summary>
    /// <param name="userId">The user identifier</param>
    /// <param name="projectId">The project to apply the draft to.</param>
    /// <param name="scriptureRange">The scripture range.</param>
    /// <returns>No exception is thrown if the user has permission.</returns>
    /// <exception cref="DataNotFoundException">The user or project could not be found.</exception>
    /// <exception cref="ForbiddenException">The user does not have permission to apply the draft.</exception>
    /// <remarks>
    /// This function first checks if the user is an administrator or a translator with the edit all books permission.
    /// If the user is a translator but can ony edit some books or chapters, SF permissions are checked to see if the
    /// user has permission to write to at least one of the books or chapters in the draft.
    /// If one of those checks fails, an exception is thrown.
    /// </remarks>
    public async Task EnsureUserCanApplyDraftToProjectAsync(string userId, string projectId, string scriptureRange)
    {
        SFProject project = await GetProjectAsync(projectId);
        Attempt<UserSecret> userSecretAttempt = await _userSecrets.TryGetAsync(userId);
        if (!userSecretAttempt.TryResult(out UserSecret userSecret))
        {
            throw new DataNotFoundException("The user does not exist");
        }

        // If the user is an administrator, they can apply the draft
        if (IsProjectAdmin(project, userId))
        {
            return;
        }

        // If the user is a translator, ensure that at least one of the chapters can be edited
        if (
            IsProjectTranslator(project, userId)
            && _paratextService.UserCanEdit(userSecret, project.ParatextId, scriptureRange)
        )
        {
            return;
        }

        // The user does not have permission
        throw new ForbiddenException();
    }

    /// <summary>
    /// Sets the draft applied flag for the specified text.
    /// </summary>
    /// <param name="userId">The user identifier</param>
    /// <param name="projectId">The project identifier.</param>
    /// <param name="book">The book number.</param>
    /// <param name="chapter">The chapter number.</param>
    /// <param name="draftApplied"><c>true</c> if the draft is applied; otherwise, <c>false</c>.</param>
    /// <param name="lastVerse">The last verse number for the chapter.</param>
    /// <returns>The asynchronous task.</returns>
    /// <exception cref="DataNotFoundException">
    /// The project does not exist.
    /// </exception>
    /// <exception cref="ForbiddenException">
    /// The user does not have permission to set this flag for the specified text.
    /// </exception>
    public async Task SetDraftAppliedAsync(
        string userId,
        string projectId,
        int book,
        int chapter,
        bool draftApplied,
        int lastVerse
    )
    {
        await using IConnection conn = await RealtimeService.ConnectAsync(userId);
        IDocument<SFProject> projectDoc = await conn.FetchAsync<SFProject>(projectId);
        if (!projectDoc.IsLoaded)
        {
            throw new DataNotFoundException("The project does not exist.");
        }

        // Ensure that the user has a paratext role, and the project is not a resource
        if (_paratextService.IsResource(projectDoc.Data.ParatextId) || !HasParatextRole(projectDoc.Data, userId))
        {
            throw new ForbiddenException();
        }

        // Get the index to the book
        int textIndex = projectDoc.Data.Texts.FindIndex(t => t.BookNum == book);
        if (textIndex == -1)
        {
            throw new DataNotFoundException("The book does not exist.");
        }

        // Get the index to the chapter
        int chapterIndex = projectDoc.Data.Texts[textIndex].Chapters.FindIndex(c => c.Number == chapter);
        if (chapterIndex == -1)
        {
            throw new DataNotFoundException("The chapter does not exist.");
        }

        // Ensure the user can write to this chapter
        if (!projectDoc.Data.Texts[textIndex].Permissions.TryGetValue(userId, out string bookPermission))
        {
            bookPermission = TextInfoPermission.None;
        }

        if (
            !projectDoc
                .Data.Texts[textIndex]
                .Chapters[chapterIndex]
                .Permissions.TryGetValue(userId, out string chapterPermission)
        )
        {
            chapterPermission = bookPermission;
        }

        // Ensure the user can write to this chapter
        if (chapterPermission != TextInfoPermission.Write)
        {
            throw new ForbiddenException();
        }

        // Update the draft applied flag
        await projectDoc.SubmitJson0OpAsync(op =>
        {
            op.Set(pd => pd.Texts[textIndex].Chapters[chapterIndex].DraftApplied, draftApplied);
            op.Set(pd => pd.Texts[textIndex].Chapters[chapterIndex].LastVerse, lastVerse);
        });
    }

    /// <summary>
    /// Sets the valid flag for the specified text.
    /// </summary>
    /// <param name="userId">The user identifier</param>
    /// <param name="projectId">The project identifier.</param>
    /// <param name="book">The book number.</param>
    /// <param name="chapter">The chapter number.</param>
    /// <param name="isValid"><c>true</c> if the chapter is valid; otherwise, <c>false</c>.</param>
    /// <returns>The asynchronous task.</returns>
    /// <exception cref="DataNotFoundException">
    /// The project does not exist.
    /// </exception>
    /// <exception cref="ForbiddenException">
    /// The user does not have permission to set this flag for the specified text.
    /// </exception>
    public async Task SetIsValidAsync(string userId, string projectId, int book, int chapter, bool isValid)
    {
        await using IConnection conn = await RealtimeService.ConnectAsync(userId);
        IDocument<SFProject> projectDoc = await conn.FetchAsync<SFProject>(projectId);
        if (!projectDoc.IsLoaded)
        {
            throw new DataNotFoundException("The project does not exist.");
        }

        // Ensure that the user has a paratext role, and the project is not a resource
        if (_paratextService.IsResource(projectDoc.Data.ParatextId) || !HasParatextRole(projectDoc.Data, userId))
        {
            throw new ForbiddenException();
        }

        // Get the index to the book
        int textIndex = projectDoc.Data.Texts.FindIndex(t => t.BookNum == book);
        if (textIndex == -1)
        {
            throw new DataNotFoundException("The book does not exist.");
        }

        // Get the index to the chapter
        int chapterIndex = projectDoc.Data.Texts[textIndex].Chapters.FindIndex(c => c.Number == chapter);
        if (chapterIndex == -1)
        {
            throw new DataNotFoundException("The chapter does not exist.");
        }

        // Ensure the user can write to this chapter
        if (!projectDoc.Data.Texts[textIndex].Permissions.TryGetValue(userId, out string bookPermission))
        {
            bookPermission = TextInfoPermission.None;
        }

        if (
            !projectDoc
                .Data.Texts[textIndex]
                .Chapters[chapterIndex]
                .Permissions.TryGetValue(userId, out string chapterPermission)
        )
        {
            chapterPermission = bookPermission;
        }

        // Ensure the user can write to this chapter
        if (chapterPermission != TextInfoPermission.Write)
        {
            throw new ForbiddenException();
        }

        // Update the draft applied flag
        await projectDoc.SubmitJson0OpAsync(op =>
            op.Set(pd => pd.Texts[textIndex].Chapters[chapterIndex].IsValid, isValid)
        );
    }

    /// <summary>
    /// Sets the permissions for the specified role in the project.
    /// </summary>
    /// <param name="curUserId">The current user identifier.</param>
    /// <param name="projectId">The project identifier.</param>
    /// <param name="role">The role.</param>
    /// <param name="permissions">
    /// The array of permissions. The strings are in the format <c>domain.operation</c>.
    /// </param>
    /// <returns>The asynchronous task.</returns>
    /// <exception cref="ForbiddenException">
    /// The user does not have permission to set the permissions for the role.
    /// </exception>
    /// <remarks>
    /// The current user must be an administrator and have permissions they are granting.
    /// </remarks>
    public async Task SetRoleProjectPermissionsAsync(
        string curUserId,
        string projectId,
        string role,
        string[] permissions
    )
    {
        await using IConnection conn = await RealtimeService.ConnectAsync(curUserId);
        IDocument<SFProject> projectDoc = await GetProjectDocAsync(projectId, conn);

        // Only administrators can grant permissions to a role
        if (!IsProjectAdmin(projectDoc.Data, curUserId))
            throw new ForbiddenException();

        // An administrator cannot grant greater permissions than they already have
        if (!_projectRights.HasPermissions(projectDoc.Data, curUserId, permissions))
            throw new ForbiddenException();

        if (permissions.Length == 0)
        {
            await projectDoc.SubmitJson0OpAsync(op => op.Unset(p => p.RolePermissions[role]));
        }
        else
        {
            await projectDoc.SubmitJson0OpAsync(op => op.Set(p => p.RolePermissions[role], permissions));
        }
    }

    /// <summary>
    /// Sets the permissions for the specified user in the project.
    /// </summary>
    /// <param name="curUserId">The current user identifier.</param>
    /// <param name="projectId">The project identifier.</param>
    /// <param name="userId">The user identifier.</param>
    /// <param name="permissions">
    /// The array of permissions. The strings are in the format <c>domain.operation</c>.
    /// </param>
    /// <returns>The asynchronous task.</returns>
    /// <exception cref="ForbiddenException">
    /// The user does not have permission to set the permissions for the role.
    /// </exception>
    /// <remarks>
    /// The current user must be an administrator and have permissions they are granting.
    /// </remarks>
    public async Task SetUserProjectPermissionsAsync(
        string curUserId,
        string projectId,
        string userId,
        string[] permissions
    )
    {
        await using IConnection conn = await RealtimeService.ConnectAsync(curUserId);
        IDocument<SFProject> projectDoc = await GetProjectDocAsync(projectId, conn);

        // Only administrators can grant permissions to a user
        if (!IsProjectAdmin(projectDoc.Data, curUserId))
            throw new ForbiddenException();

        // An administrator cannot grant greater permissions than they already have
        if (!_projectRights.HasPermissions(projectDoc.Data, curUserId, permissions))
            throw new ForbiddenException();

        if (permissions.Length == 0)
        {
            await projectDoc.SubmitJson0OpAsync(op => op.Unset(p => p.UserPermissions[userId]));
        }
        else
        {
            await projectDoc.SubmitJson0OpAsync(op => op.Set(p => p.UserPermissions[userId], permissions));
        }
    }

    /// <summary>
    /// Sets the available drafting engines for a project.
    /// </summary>
    /// <param name="curUserId">The current user identifier.</param>
    /// <param name="systemRoles">The system roles that the current user has.</param>
    /// <param name="projectId">The Scripture Forge project identifier.</param>
    /// <param name="draftingEngines">The drafting engines.</param>
    /// <returns>An asynchronous task.</returns>
    /// <exception cref="ForbiddenException">
    /// The user does not have permission to set the available drafting engines.
    /// </exception>
    public async Task SetAvailableDraftingEnginesAsync(
        string curUserId,
        string[] systemRoles,
        string projectId,
        DraftingEngine[] draftingEngines
    )
    {
        // Require the user to be a Serval Admin or a System Admin
        if (!(systemRoles.Contains(SystemRole.SystemAdmin) || systemRoles.Contains(SystemRole.ServalAdmin)))
            throw new ForbiddenException();

        await using IConnection conn = await RealtimeService.ConnectAsync(curUserId);
        IDocument<SFProject> projectDoc = await GetProjectDocAsync(projectId, conn);
        await projectDoc.SubmitJson0OpAsync(op =>
            op.Set(
                p => p.TranslateConfig.DraftConfig.AvailableDraftingEngines,
                [.. draftingEngines.Select(e => e.ToString())]
            )
        );
    }

    /// <summary>
    /// Sets the drafting engine for a project.
    /// </summary>
    /// <param name="curUserId">The current user identifier.</param>
    /// <param name="systemRoles">The system roles that the current user has.</param>
    /// <param name="projectId">The Scripture Forge project identifier.</param>
    /// <param name="draftingEngine">The drafting engine.</param>
    /// <returns>An asynchronous task.</returns>
    /// <exception cref="ForbiddenException">The user does not have permission to set the drafting engine.</exception>
    /// <exception cref="InvalidOperationException">The drafting engine is not on the available list.</exception>
    public async Task SetDraftingEngineAsync(
        string curUserId,
        string[] systemRoles,
        string projectId,
        DraftingEngine draftingEngine
    )
    {
        await using IConnection conn = await RealtimeService.ConnectAsync(curUserId);
        IDocument<SFProject> projectDoc = await GetProjectDocAsync(projectId, conn);

        // Require the user to be a Translator, a Project Admin, a Serval Admin or a System Admin
        if (
            !(
                IsProjectTranslator(projectDoc.Data, curUserId)
                || IsProjectAdmin(projectDoc.Data, curUserId)
                || systemRoles.Contains(SystemRole.SystemAdmin)
                || systemRoles.Contains(SystemRole.ServalAdmin)
            )
        )
            throw new ForbiddenException();

        // Ensure that the drafting engine is available for the project.
        // If this value is not specified, NMT is available.
        HashSet<string> available =
            projectDoc.Data.TranslateConfig.DraftConfig.AvailableDraftingEngines ?? [nameof(DraftingEngine.Nmt)];
        if (!available.Contains(draftingEngine.ToString()))
            throw new InvalidOperationException("The specified drafting engine is not allowed.");

        await projectDoc.SubmitJson0OpAsync(op =>
            op.Set(p => p.TranslateConfig.DraftConfig.DraftingEngine, draftingEngine.ToString())
        );
    }

    protected override async Task RemoveUserFromProjectAsync(
        IConnection conn,
        IDocument<SFProject> projectDoc,
        IDocument<User> userDoc
    )
    {
        await base.RemoveUserFromProjectAsync(conn, projectDoc, userDoc);
        IDocument<SFProjectUserConfig> projectUserConfigDoc = await conn.FetchAsync<SFProjectUserConfig>(
            SFProjectUserConfig.GetDocId(projectDoc.Id, userDoc.Id)
        );
        if (projectUserConfigDoc.IsLoaded)
        {
            await projectUserConfigDoc.DeleteAsync();
        }

        // Delete any share keys used by this user
        await ProjectSecrets.UpdateAsync(
            projectDoc.Id,
            u => u.RemoveAll(secretSet => secretSet.ShareKeys, shareKey => shareKey.RecipientUserId == userDoc.Id)
        );
    }

    /// <summary>
    /// Returns `userId`'s role on project or resource `project`.
    /// The role may be the PT role from PT Registry, or a SF role.
    /// The returned Attempt will be Success if they have a non-None role, or otherwise Failure.
    /// </summary>
    protected override async Task<Attempt<string>> TryGetProjectRoleAsync(SFProject project, string userId)
    {
        Attempt<UserSecret> userSecretAttempt = await _userSecrets.TryGetAsync(userId);
        if (userSecretAttempt.TryResult(out UserSecret userSecret))
        {
            if (_paratextService.IsResource(project.ParatextId))
            {
                // If the project is a resource, get the permission from the DBL
                string permission;
                try
                {
                    permission = await _paratextService.GetResourcePermissionAsync(
                        project.ParatextId,
                        userId,
                        CancellationToken.None
                    );
                }
                catch (ParatextTokenExpiredException)
                {
                    permission = TextInfoPermission.None;
                }
                return permission switch
                {
                    TextInfoPermission.None => Attempt.Failure(ProjectRole.None),
                    TextInfoPermission.Read => Attempt.Success(SFProjectRole.PTObserver),
                    _ => throw new ArgumentException(
                        $"Unknown resource permission: '{permission}'",
                        nameof(permission)
                    ),
                };
            }
            else
            {
                Attempt<string> roleAttempt = await _paratextService.TryGetProjectRoleAsync(
                    userSecret,
                    project.ParatextId,
                    CancellationToken.None
                );
                if (roleAttempt.TryResult(out string role))
                {
                    return Attempt.Success(role);
                }
            }
        }

        return Attempt.Failure(ProjectRole.None);
    }

    /// <summary>
    /// Calculates project progress by aggregating verse segment data from the MongoDB texts collection.
    /// This method uses a MongoDB aggregation pipeline to efficiently compute progress at the database level.
    /// </summary>
    /// <param name="curUserId">The current user identifier.</param>
    /// <param name="projectId">The project identifier.</param>
    /// <returns>The calculated project progress data.</returns>
    /// <exception cref="DataNotFoundException">The project does not exist.</exception>
    /// <exception cref="ForbiddenException">The user does not have permission to view the project.</exception>
    public async Task<BookProgress[]> GetProjectProgressAsync(string curUserId, string projectId)
    {
        // Check that the project exists and user has permission to view it
        SFProject project = await GetProjectAsync(projectId);
        if (!project.UserRoles.ContainsKey(curUserId))
            throw new ForbiddenException();

        // Checks whether a segment is a verse segment by checking if the attributes.segment field starts with "verse_"
        BsonDocument isVerseSegmentIdExpression = new BsonDocument(
            "$regexMatch",
            new BsonDocument
            {
                { "input", new BsonDocument("$ifNull", new BsonArray { "$$segment.attributes.segment", "" }) },
                { "regex", "^verse_" },
            }
        );

        // Filters for ops that are verse segments (i.e., attributes.segment starts with "verse_")
        BsonDocument verseSegmentOpsFilterExpression = new BsonDocument
        {
            { "input", "$ops" },
            { "as", "segment" },
            { "cond", isVerseSegmentIdExpression },
        };
        // Same as above filter, except that insert.blank must also be true in order to match a segment
        BsonDocument blankVerseSegmentOpsFilterExpression = new BsonDocument
        {
            { "input", "$ops" },
            { "as", "segment" },
            {
                "cond",
                new BsonDocument(
                    "$and",
                    new BsonArray
                    {
                        isVerseSegmentIdExpression,
                        new BsonDocument("$eq", new BsonArray { "$$segment.insert.blank", true }),
                    }
                )
            },
        };

        List<BsonDocument> results = await _database
            .GetCollection<BsonDocument>("texts")
            .Aggregate()
            // Filter for text documents that belong to the specified project, which contains an ops array
            .Match(
                Builders<BsonDocument>.Filter.And(
                    Builders<BsonDocument>.Filter.Regex("_id", new BsonRegularExpression($"^{projectId}:")),
                    Builders<BsonDocument>.Filter.Exists("ops", true),
                    Builders<BsonDocument>.Filter.Ne("ops", BsonNull.Value)
                )
            )
            // Project:
            // - Extract the book ID from the document ID
            // - Count the number of verse segments
            // - Count the number of blank verse segments
            .Project(
                new BsonDocument
                {
                    { "_id", 1 },
                    {
                        "book",
                        new BsonDocument(
                            "$arrayElemAt",
                            new BsonArray { new BsonDocument("$split", new BsonArray { "$_id", ":" }), 1 }
                        )
                    },
                    {
                        "verseSegments",
                        new BsonDocument("$size", new BsonDocument("$filter", verseSegmentOpsFilterExpression))
                    },
                    {
                        "blankVerseSegments",
                        new BsonDocument("$size", new BsonDocument("$filter", blankVerseSegmentOpsFilterExpression))
                    },
                }
            )
            // Group progress by book and count the total verse segments and blank verse segments for each book
            .Group(
                new BsonDocument
                {
                    { "_id", "$book" },
                    { "verseSegments", new BsonDocument("$sum", "$verseSegments") },
                    { "blankVerseSegments", new BsonDocument("$sum", "$blankVerseSegments") },
                    {
                        "chapters",
                        new BsonDocument(
                            "$push",
                            new BsonDocument
                            {
                                {
                                    "chapterNumber",
                                    new BsonDocument(
                                        "$arrayElemAt",
                                        new BsonArray { new BsonDocument("$split", new BsonArray { "$_id", ":" }), 2 }
                                    )
                                },
                                { "verseSegments", "$verseSegments" },
                                { "blankVerseSegments", "$blankVerseSegments" },
                            }
                        )
                    },
                }
            )
            .ToListAsync();

        var books = results
            .Select(doc => new BookProgress
            {
                BookId = doc["_id"].AsString,
                VerseSegments = doc["verseSegments"].AsInt32,
                BlankVerseSegments = doc["blankVerseSegments"].AsInt32,
                Chapters =
                [
                    .. doc["chapters"]
                        .AsBsonArray.Select(chapterDoc => new ChapterProgress
                        {
                            ChapterNumber = int.Parse(chapterDoc["chapterNumber"].AsString),
                            VerseSegments = chapterDoc["verseSegments"].AsInt32,
                            BlankVerseSegments = chapterDoc["blankVerseSegments"].AsInt32,
                        }),
                ],
            })
            .ToArray();

        return books;
    }

    private async Task AddUserToSourceProjectAsync(
        IConnection conn,
        TranslateSource? source,
        IDocument<User> userDoc,
        string? shareKey = null
    )
    {
        // If a source is missing, return silently without performing any action
        if (source is null)
            return;

        if (!string.IsNullOrWhiteSpace(source.ProjectRef) && !string.IsNullOrWhiteSpace(source.ParatextId))
        {
            // Load the source project role from MongoDB
            IDocument<SFProject> sourceProjectDoc = await TryGetProjectDocAsync(source.ProjectRef, conn);
            if (
                sourceProjectDoc is not null
                && sourceProjectDoc.IsLoaded
                && !sourceProjectDoc.Data.UserRoles.ContainsKey(userDoc.Id)
            )
            {
                // Not found in Mongo, so load the project role from Paratext
                Attempt<string> attempt = await TryGetProjectRoleAsync(sourceProjectDoc.Data, userDoc.Id);
                if (attempt.TryResult(out string sourceProjectRole))
                {
                    // If they are in Paratext, add the user to the source project
                    await AddUserToProjectAsync(conn, sourceProjectDoc, userDoc, sourceProjectRole, shareKey);
                }
            }
        }
    }

    private async Task<IDocument<SFProject>?> TryGetProjectDocAsync(string projectId, IConnection conn)
    {
        try
        {
            IDocument<SFProject> projectDoc = await base.GetProjectDocAsync(projectId, conn);
            return projectDoc;
        }
        catch (DataNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    /// Determines whether the user is a project translator for the specified project.
    /// </summary>
    /// <param name="project">The project.</param>
    /// <param name="userId">The user identifier.</param>
    /// <returns>
    ///   <c>true</c> if a project translator; otherwise, <c>false</c>.
    /// </returns>
    /// <remarks>
    /// This only checks the local project, and is based on <c>ProjectService.IsProjectAdmin</c>.
    /// </remarks>
    private static bool IsProjectTranslator(SFProject project, string userId) =>
        project.UserRoles.TryGetValue(userId, out string role) && role == SFProjectRole.Translator;

    private static bool HasParatextRole(SFProject project, string userId) =>
        project.UserRoles.TryGetValue(userId, out string role) && SFProjectRole.IsParatextRole(role);

    private static void UpdateSetting<T>(
        Json0OpBuilder<SFProject> builder,
        Expression<Func<SFProject, T>> field,
        T setting,
        bool forceUpdate = false
    )
    {
        if (setting != null || forceUpdate)
            builder.Set(field, setting);
    }

    /// <summary>
    /// Asynchronously creates a Scripture Forge project from Paratext resource/project.
    /// </summary>
    /// <param name="conn">The connection to the realtime server.</param>
    /// <param name="ptProject">The paratext project.</param>
    /// <returns>SF project id of created project</returns>
    /// <remarks>
    /// This method will also work for a source project that has been deleted for some reason.
    /// </remarks>
    /// <exception cref="InvalidOperationException"></exception>
    private async Task<string> CreateResourceProjectInternalAsync(IConnection conn, ParatextProject ptProject)
    {
        var project = new SFProject
        {
            IsRightToLeft = ptProject.IsRightToLeft,
            ParatextId = ptProject.ParatextId,
            Name = ptProject.Name,
            ShortName = ptProject.ShortName,
            WritingSystem = new WritingSystem
            {
                Region = ptProject.LanguageRegion,
                Script = ptProject.LanguageScript,
                Tag = ptProject.LanguageTag,
            },
        };

        // Create the new project using the realtime service
        string projectId = ObjectId.GenerateNewId().ToString();
        if (RealtimeService.QuerySnapshots<SFProject>().Any(sfProject => sfProject.ParatextId == project.ParatextId))
        {
            throw new InvalidOperationException(ErrorAlreadyConnectedKey);
        }

        IDocument<SFProject> projectDoc = await conn.CreateAsync(projectId, project, source: null);
        await ProjectSecrets.InsertAsync(new SFProjectSecret { Id = projectDoc.Id });

        // Resource projects do not have administrators, so users are added as needed
        return projectId;
    }

    /// <summary>
    /// Gets the translation source asynchronously.
    /// </summary>
    /// <param name="conn">The connection to the realtime server.</param>
    /// <param name="curUserId">The current user identifier.</param>
    /// <param name="paratextId">The paratext identifier.</param>
    /// <param name="skipSync">If <c>true</c> the project will not be synced even if it is not already synced.</param>
    /// <param name="updatePermissions">If <c>true</c> update the project's permissions.</param>
    /// <param name="ptProjects">The paratext projects.</param>
    /// <param name="resources">The paratext resources.</param>
    /// <param name="userRoles">The ids and roles of the users who will need to access the source.</param>
    /// <returns>The <see cref="TranslateSource"/> object for the specified resource.</returns>
    /// <exception cref="DataNotFoundException">The source paratext project does not exist.</exception>
    private async Task<TranslateSource> GetTranslateSourceAsync(
        IConnection conn,
        string curUserId,
        string paratextId,
        bool skipSync,
        bool updatePermissions,
        IEnumerable<ParatextProject> ptProjects,
        IEnumerable<ParatextResource> resources,
        IReadOnlyDictionary<string, string>? userRoles = null
    )
    {
        ParatextProject sourcePTProject = ptProjects.SingleOrDefault(p => p.ParatextId == paratextId);
        string sourceProjectRef;

        // If it is not a project, see if there is a matching resource
        sourcePTProject ??=
            resources.SingleOrDefault(r => r.ParatextId == paratextId)
            ?? throw new DataNotFoundException(
                $"Specified source Paratext project {paratextId} not found in Scripture Forge."
            );

        // Get the users who will access this source resource or project
        IEnumerable<string> userIds = userRoles is not null ? userRoles.Keys : [curUserId];

        // Get the project reference
        SFProject sourceProject = RealtimeService
            .QuerySnapshots<SFProject>()
            .FirstOrDefault(p => p.ParatextId == paratextId);
        bool projectCreated;
        if (sourceProject is not null)
        {
            sourceProjectRef = sourceProject.Id;
            projectCreated = false;
        }
        else
        {
            sourceProjectRef = await CreateResourceProjectInternalAsync(conn, sourcePTProject);
            projectCreated = true;
        }

        // Add each user in the target project to the source project so they can access it
        foreach (string userId in userIds)
        {
            try
            {
                // Add the user to the project, if the user does not have a role in it
                if (sourceProject is null || !sourceProject.UserRoles.ContainsKey(userId))
                {
                    await AddUserAsync(conn, userId, sourceProjectRef, null);
                }
            }
            catch (ForbiddenException)
            {
                // The user does not have Paratext access
            }
            catch (ParatextTokenExpiredException)
            {
                // The user's refresh token is invalid
            }
        }

        // If the project is created or the last sync was not successful, sync it unless explicitly skipped.
        // This is usually because this is a drafting or training source
        bool syncNeeded =
            projectCreated || (sourceProject is not null && sourceProject.Sync.LastSyncSuccessful == false);
        if (syncNeeded && !skipSync)
        {
            // This will also update any references in the target project to the source project
            await _syncService.SyncAsync(new SyncConfig { ProjectId = sourceProjectRef, UserId = curUserId });
        }
        else if (updatePermissions)
        {
            // Update all the permissions for all the users on this project or resource
            _backgroundJobClient.Enqueue<ISFProjectService>(r => r.SyncUserRoleAsync(curUserId, sourceProjectRef));
        }

        return new TranslateSource
        {
            IsRightToLeft = sourcePTProject.IsRightToLeft,
            ParatextId = paratextId,
            ProjectRef = sourceProjectRef,
            Name = sourcePTProject.Name,
            ShortName = sourcePTProject.ShortName,
            WritingSystem = new WritingSystem
            {
                Region = sourcePTProject.LanguageRegion,
                Script = sourcePTProject.LanguageScript,
                Tag = sourcePTProject.LanguageTag,
            },
        };
    }

    private string[] GetProjectWithReferenceToSource(string projectId)
    {
        if (string.IsNullOrEmpty(projectId))
            return [];
        IQueryable<SFProject> projectQuery = RealtimeService.QuerySnapshots<SFProject>();
        return
        [
            .. projectQuery
                .Where(p => p.TranslateConfig.Source != null && p.TranslateConfig.Source.ProjectRef == projectId)
                .Select(p => p.Id),
        ];
    }

    /// <summary>
    /// Determines if a user on a project has the right to share a specific role.
    /// </summary>
    /// <param name="userId">The user identifier.</param>
    /// <param name="project">The project.</param>
    /// <param name="role">The role.</param>
    /// <param name="userRole">The role of the user identifier by <paramref name="userId"/>.</param>
    /// <returns><c>true</c> if the user can share the specified role; otherwise, <c>false</c>.</returns>
    private bool CanUserShareRole(string userId, SFProject project, string role, out string userRole)
    {
        // If the user is not on the project, they cannot share any roles
        if (!project.UserRoles.TryGetValue(userId, out userRole))
        {
            userRole = string.Empty;
            return false;
        }

        // The user must have the right to invite users
        if (!_projectRights.HasRight(project, userId, SFProjectDomain.UserInvites, Operation.Create))
        {
            return false;
        }

        // Determine if the user's role can invite the specified role
        return GetAvailableRoles(project, userRole).Contains(role);
    }

    /// <summary>
    /// Gets the roles that are available for sharing.
    /// </summary>
    /// <param name="project"></param>
    /// <param name="userRole">The role of the user that will be creating or did create the share link.</param>
    /// <returns>An array of the available roles the user can create share invitations for.</returns>
    /// <remarks>
    /// If you update this function, you will need to update ShareBaseComponent.userShareableRoles in TypeScript.
    /// </remarks>
    private string[] GetAvailableRoles(SFProject project, string userRole)
    {
        bool checkUserRole = userRole is SFProjectRole.Administrator or SFProjectRole.Translator;
        return
        [
            .. new Dictionary<string, bool>
            {
                {
                    SFProjectRole.CommunityChecker,
                    project.CheckingConfig.CheckingEnabled
                        && _projectRights.RoleHasRight(
                            project,
                            role: checkUserRole ? userRole : SFProjectRole.CommunityChecker,
                            SFProjectDomain.UserInvites,
                            Operation.Create
                        )
                },
                {
                    SFProjectRole.Viewer,
                    _projectRights.RoleHasRight(
                        project,
                        role: checkUserRole ? userRole : SFProjectRole.Viewer,
                        SFProjectDomain.UserInvites,
                        Operation.Create
                    )
                },
                {
                    SFProjectRole.Commenter,
                    _projectRights.RoleHasRight(
                        project,
                        role: checkUserRole ? userRole : SFProjectRole.Commenter,
                        SFProjectDomain.UserInvites,
                        Operation.Create
                    )
                },
            }
                .Where(entry => entry.Value)
                .Select(entry => entry.Key),
        ];
    }

    /// <summary>
    /// Ensures that the <see cref="WritingSystem"/> Tag is not null.
    /// </summary>
    /// <param name="curUserId">The current user identifier.</param>
    /// <param name="projectDoc">The project document to check</param>
    /// <param name="ptProjects">
    /// The available Paratext projects. If null, the projects will be retrieved from the server.
    /// </param>
    /// <returns>The asynchronous task.</returns>
    /// <exception cref="DataNotFoundException">
    /// A user secret could not be returned for the user identifier.
    /// </exception>
    /// <remarks>
    /// A issue was introduced in an early version of ScriptureForge where the writing system tag was not set when
    /// the project was created. This issue has since been fixed. Serval requires the writing system tag to be
    /// specified, and so this method should be called before a project is created in Serval to ensure
    /// that it can be created without error. If the writing system tag is already set, it is not modified.
    /// If this is a back translation, the writing system tag will not be set here, but will be set on the first
    /// project build in <see cref="MachineProjectService"/>, as if this method does not update the writing system
    /// tags, the Serval Translation Engine creation will be delayed until first build.
    /// </remarks>
    private async Task EnsureWritingSystemTagIsSetAsync(
        string curUserId,
        IDocument<SFProject> projectDoc,
        IReadOnlyList<ParatextProject>? ptProjects
    )
    {
        // If we do not have a writing system tag
        if (
            string.IsNullOrWhiteSpace(projectDoc.Data.WritingSystem.Tag)
            || string.IsNullOrWhiteSpace(projectDoc.Data.TranslateConfig.Source?.WritingSystem.Tag)
        )
        {
            // Get the projects, if they are missing
            if (ptProjects == null)
            {
                Attempt<UserSecret> userSecretAttempt = await _userSecrets.TryGetAsync(curUserId);
                if (!userSecretAttempt.TryResult(out UserSecret userSecret))
                    throw new DataNotFoundException("The user does not exist.");

                ptProjects = await _paratextService.GetProjectsAsync(userSecret);
            }

            // Update the writing system tag, if it is in the Paratext project
            if (string.IsNullOrWhiteSpace(projectDoc.Data.WritingSystem.Tag))
            {
                ParatextProject ptProject = ptProjects.FirstOrDefault(p => p.ProjectId == projectDoc.Id);
                if (!string.IsNullOrEmpty(ptProject?.LanguageTag))
                {
                    await projectDoc.SubmitJson0OpAsync(op =>
                    {
                        UpdateSetting(op, p => p.WritingSystem.Region, ptProject.LanguageRegion);
                        UpdateSetting(op, p => p.WritingSystem.Script, ptProject.LanguageScript);
                        UpdateSetting(op, p => p.WritingSystem.Tag, ptProject.LanguageTag);
                    });
                }
            }

            // Update the source writing system tag, if it is in the Paratext project
            if (string.IsNullOrWhiteSpace(projectDoc.Data.TranslateConfig.Source?.WritingSystem.Tag))
            {
                ParatextProject ptProject = ptProjects.FirstOrDefault(p =>
                    p.ParatextId == projectDoc.Data.TranslateConfig.Source.ParatextId
                );
                if (!string.IsNullOrEmpty(ptProject?.LanguageTag))
                {
                    await projectDoc.SubmitJson0OpAsync(op =>
                        UpdateSetting(op, p => p.TranslateConfig.Source.WritingSystem.Tag, ptProject.LanguageTag)
                    );
                }
            }
        }
    }
}
