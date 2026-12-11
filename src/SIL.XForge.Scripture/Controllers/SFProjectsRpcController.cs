#nullable disable warnings
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using EdjCase.JsonRpc.Router.Abstractions;
using Hangfire;
using SIL.XForge.Controllers;
using SIL.XForge.EventMetrics;
using SIL.XForge.Models;
using SIL.XForge.Scripture.Models;
using SIL.XForge.Scripture.Services;
using SIL.XForge.Services;

namespace SIL.XForge.Scripture.Controllers;

/// <summary>
/// This controller contains project-related JSON-RPC commands.
///
/// Many of the commands in this class could be moved to an abstract base class defined in <see cref="SIL.XForge"/>
/// assembly. Unfortunately, the <see cref="EdjCase.JsonRpc.Router"/> library does not support methods defined in
/// base classes.
/// </summary>
public class SFProjectsRpcController(
    IBackgroundJobClient backgroundJobClient,
    IExceptionHandler exceptionHandler,
    IHttpRequestAccessor httpRequestAccessor,
    IMachineApiService machineApiService,
    ISFProjectService projectService,
    ITrainingDataService trainingDataService,
    IUserAccessor userAccessor
) : RpcControllerBase(userAccessor, exceptionHandler)
{
    internal const string AlreadyProjectMemberResponse = "alreadyProjectMember";

    // Keep a reference in this class to prevent duplicate allocation (Warning CS9107)
    private readonly IExceptionHandler _exceptionHandler = exceptionHandler;

    /// <summary>
    /// Gets the status of a background job that is applying a draft to a project. This allows a client that missed
    /// the final notification to find out how applying the draft ended.
    /// </summary>
    /// <param name="jobId">The job identifier returned by <see cref="ApplyPreTranslationToProject"/>.</param>
    public IRpcMethodResult GetApplyPreTranslationStatus(string jobId)
    {
        try
        {
            return Ok(machineApiService.GetApplyPreTranslationStatus(UserId, jobId));
        }
        catch (ForbiddenException)
        {
            return ForbiddenError();
        }
        catch (DataNotFoundException dnfe)
        {
            return NotFoundError(dnfe.Message);
        }
        catch (Exception)
        {
            _exceptionHandler.RecordEndpointInfoForException(
                new Dictionary<string, string> { { "method", "GetApplyPreTranslationStatus" }, { "jobId", jobId } }
            );
            throw;
        }
    }

    public async Task<IRpcMethodResult> ApplyPreTranslationToProject(
        string projectId,
        string scriptureRange,
        string targetProjectId,
        DateTime timestamp
    )
    {
        try
        {
            // Ensure the user can apply the draft to at least one of the chapters selected
            await projectService.EnsureUserCanApplyDraftToProjectAsync(UserId, targetProjectId, scriptureRange);

            // Run the background job
            string jobId = backgroundJobClient.Enqueue<IMachineApiService>(r =>
                r.ApplyPreTranslationToProjectAsync(
                    UserId,
                    projectId,
                    scriptureRange,
                    targetProjectId,
                    timestamp,
                    CancellationToken.None
                )
            );
            return Ok(jobId);
        }
        catch (ForbiddenException)
        {
            return ForbiddenError();
        }
        catch (DataNotFoundException dnfe)
        {
            return NotFoundError(dnfe.Message);
        }
        catch (Exception)
        {
            _exceptionHandler.RecordEndpointInfoForException(
                new Dictionary<string, string>
                {
                    { "method", "ApplyPreTranslationToProject" },
                    { "projectId", projectId },
                    { "scriptureRange", scriptureRange },
                    { "targetProjectId", targetProjectId },
                    { "timestamp", timestamp.ToString(CultureInfo.InvariantCulture) },
                }
            );
            throw;
        }
    }

    public async Task<IRpcMethodResult> Create(SFProjectCreateSettings settings)
    {
        try
        {
            string projectId = await projectService.CreateProjectAsync(UserId, settings);
            return Ok(projectId);
        }
        catch (ForbiddenException)
        {
            return ForbiddenError();
        }
        catch (DataNotFoundException dnfe)
        {
            return NotFoundError(dnfe.Message);
        }
        catch (InvalidOperationException e)
        {
            return InvalidParamsError(e.Message);
        }
        catch (Exception)
        {
            _exceptionHandler.RecordEndpointInfoForException(
                new Dictionary<string, string>
                {
                    { "method", "Create" },
                    { "ParatextId", settings?.ParatextId },
                    { "SourceParatextId", settings?.SourceParatextId },
                    { "CheckingEnabled", settings?.CheckingEnabled.ToString() },
                }
            );
            throw;
        }
    }

    public async Task<IRpcMethodResult> CreateResourceProject(string paratextId)
    {
        try
        {
            string projectId = await projectService.CreateResourceProjectAsync(UserId, paratextId, addUser: true);
            return Ok(projectId);
        }
        catch (ForbiddenException)
        {
            return ForbiddenError();
        }
        catch (DataNotFoundException dnfe)
        {
            return NotFoundError(dnfe.Message);
        }
        catch (InvalidOperationException e)
        {
            return InvalidParamsError(e.Message);
        }
        catch (Exception)
        {
            _exceptionHandler.RecordEndpointInfoForException(
                new Dictionary<string, string> { { "method", "CreateResourceProject" }, { "ParatextId", paratextId } }
            );
            throw;
        }
    }

    public async Task<IRpcMethodResult> Delete(string projectId)
    {
        try
        {
            await projectService.DeleteProjectAsync(UserId, projectId);
            return Ok();
        }
        catch (ForbiddenException)
        {
            return ForbiddenError();
        }
        catch (DataNotFoundException dnfe)
        {
            return NotFoundError(dnfe.Message);
        }
        catch (InvalidOperationException e)
        {
            return InvalidParamsError(e.Message);
        }
        catch (Exception)
        {
            _exceptionHandler.RecordEndpointInfoForException(
                new Dictionary<string, string> { { "method", "Delete" }, { "projectId", projectId } }
            );
            throw;
        }
    }

    public async Task<IRpcMethodResult> UpdateSettings(string projectId, SFProjectSettings settings)
    {
        try
        {
            await projectService.UpdateSettingsAsync(UserId, projectId, settings);
            return Ok();
        }
        catch (ForbiddenException)
        {
            return ForbiddenError();
        }
        catch (DataNotFoundException dnfe)
        {
            return NotFoundError(dnfe.Message);
        }
        catch (InvalidOperationException e)
        {
            return InvalidParamsError(e.Message);
        }
        catch (Exception)
        {
            _exceptionHandler.RecordEndpointInfoForException(
                new Dictionary<string, string>
                {
                    { "method", "UpdateSettings" },
                    { "projectId", projectId },
                    { "CheckingAnswerExport", settings?.CheckingAnswerExport },
                    { "SourceParatextId", settings?.SourceParatextId },
                    { "BiblicalTermsEnabled", settings?.BiblicalTermsEnabled?.ToString() },
                    { "CheckingEnabled", settings?.CheckingEnabled?.ToString() },
                    { "UsersSeeEachOthersResponses", settings?.UsersSeeEachOthersResponses?.ToString() },
                    { "HideCommunityCheckingText", settings?.HideCommunityCheckingText?.ToString() },
                }
            );
            throw;
        }
    }

    public async Task<IRpcMethodResult> AddUser(string projectId, string projectRole)
    {
        try
        {
            await projectService.AddUserAsync(UserId, projectId, projectRole);
            return Ok();
        }
        catch (ForbiddenException)
        {
            return ForbiddenError();
        }
        catch (DataNotFoundException dnfe)
        {
            return NotFoundError(dnfe.Message);
        }
        catch (Exception)
        {
            _exceptionHandler.RecordEndpointInfoForException(
                new Dictionary<string, string>
                {
                    { "method", "AddUser" },
                    { "projectId", projectId },
                    { "projectRole", projectRole },
                }
            );
            throw;
        }
    }

    public async Task<IRpcMethodResult> AddUser(string projectId) => await this.AddUser(projectId, null);

    public async Task<IRpcMethodResult> RemoveUser(string projectId, string projectUserId)
    {
        try
        {
            await projectService.RemoveUserAsync(UserId, projectId, projectUserId);
            return Ok();
        }
        catch (ForbiddenException)
        {
            return ForbiddenError();
        }
        catch (DataNotFoundException dnfe)
        {
            return NotFoundError(dnfe.Message);
        }
        catch (Exception)
        {
            _exceptionHandler.RecordEndpointInfoForException(
                new Dictionary<string, string>
                {
                    { "method", "RemoveUser" },
                    { "projectId", projectId },
                    { "projectUserId", projectUserId },
                }
            );
            throw;
        }
    }

    public async Task<IRpcMethodResult> GetProjectRole(string projectId)
    {
        try
        {
            string role = await projectService.GetProjectRoleAsync(UserId, projectId);
            return Ok(role);
        }
        catch (DataNotFoundException dnfe)
        {
            return NotFoundError(dnfe.Message);
        }
        catch (Exception)
        {
            _exceptionHandler.RecordEndpointInfoForException(
                new Dictionary<string, string> { { "method", "GetProjectRole" }, { "projectId", projectId } }
            );
            throw;
        }
    }

    public async Task<IRpcMethodResult> UpdateRole(string projectId, string userId, string projectRole)
    {
        try
        {
            await projectService.UpdateRoleAsync(UserId, SystemRoles, projectId, userId, projectRole);
            return Ok();
        }
        catch (ForbiddenException)
        {
            return ForbiddenError();
        }
        catch (DataNotFoundException dnfe)
        {
            return NotFoundError(dnfe.Message);
        }
        catch (Exception)
        {
            _exceptionHandler.RecordEndpointInfoForException(
                new Dictionary<string, string>
                {
                    { "method", "UpdateRole" },
                    { "projectId", projectId },
                    { "userId", userId },
                    { "projectRole", projectRole },
                }
            );
            throw;
        }
    }

    public async Task<IRpcMethodResult> SyncUserRole(string projectId)
    {
        try
        {
            await projectService.SyncUserRoleAsync(UserId, projectId);
            return Ok();
        }
        catch (ForbiddenException)
        {
            return ForbiddenError();
        }
        catch (DataNotFoundException dnfe)
        {
            return NotFoundError(dnfe.Message);
        }
        catch (Exception)
        {
            _exceptionHandler.RecordEndpointInfoForException(
                new Dictionary<string, string> { { "method", "SyncUserRole" }, { "projectId", projectId } }
            );
            throw;
        }
    }

    public async Task<IRpcMethodResult> Invite(string projectId, string email, string locale, string role)
    {
        try
        {
            if (
                await projectService.InviteAsync(
                    UserId,
                    projectId,
                    email,
                    locale,
                    role,
                    httpRequestAccessor.SiteRoot,
                    CancellationToken.None
                )
            )
                return Ok();
            return Ok(AlreadyProjectMemberResponse);
        }
        catch (ForbiddenException)
        {
            return ForbiddenError();
        }
        catch (DataNotFoundException dnfe)
        {
            return NotFoundError(dnfe.Message);
        }
        catch (InvalidOperationException e)
        {
            return InvalidParamsError(e.Message);
        }
        catch (Exception)
        {
            _exceptionHandler.RecordEndpointInfoForException(
                new Dictionary<string, string>
                {
                    { "method", "Invite" },
                    { "projectId", projectId },
                    // Exclude email as it is PII
                    { "locale", locale },
                    { "role", role },
                }
            );
            throw;
        }
    }

    public async Task<IRpcMethodResult> UninviteUser(string projectId, string emailToUninvite)
    {
        try
        {
            await projectService.UninviteUserAsync(UserId, projectId, emailToUninvite);
            return Ok();
        }
        catch (ForbiddenException)
        {
            return ForbiddenError();
        }
        catch (DataNotFoundException dnfe)
        {
            return NotFoundError(dnfe.Message);
        }
        catch (Exception)
        {
            _exceptionHandler.RecordEndpointInfoForException(
                new Dictionary<string, string> { { "method", "UninviteUser" }, { "projectId", projectId } }
            );
            throw;
        }
    }

    public async Task<IRpcMethodResult> IsAlreadyInvited(string projectId, string email)
    {
        try
        {
            return Ok(await projectService.IsAlreadyInvitedAsync(UserId, projectId, email));
        }
        catch (ForbiddenException)
        {
            return ForbiddenError();
        }
        catch (DataNotFoundException dnfe)
        {
            return NotFoundError(dnfe.Message);
        }
        catch (Exception)
        {
            _exceptionHandler.RecordEndpointInfoForException(
                new Dictionary<string, string> { { "method", "IsAlreadyInvited" }, { "projectId", projectId } }
            );
            throw;
        }
    }

    public async Task<IRpcMethodResult> InvitedUsers(string projectId)
    {
        try
        {
            return Ok(await projectService.InvitedUsersAsync(UserId, projectId));
        }
        catch (ForbiddenException)
        {
            return ForbiddenError();
        }
        catch (DataNotFoundException dnfe)
        {
            return NotFoundError(dnfe.Message);
        }
        catch (Exception)
        {
            _exceptionHandler.RecordEndpointInfoForException(
                new Dictionary<string, string> { { "method", "InvitedUsers" }, { "projectId", projectId } }
            );
            throw;
        }
    }

    public async Task<IRpcMethodResult> JoinWithShareKey(string shareKey)
    {
        try
        {
            return Ok(await projectService.JoinWithShareKeyAsync(UserId, shareKey));
        }
        catch (ForbiddenException)
        {
            return ForbiddenError();
        }
        catch (DataNotFoundException dnfe)
        {
            return NotFoundError(dnfe.Message);
        }
        catch (Exception)
        {
            _exceptionHandler.RecordEndpointInfoForException(
                new Dictionary<string, string> { { "method", "JoinWithShareKey" }, { "shareKey", shareKey } }
            );
            throw;
        }
    }

    public IRpcMethodResult IsSourceProject(string projectId) => Ok(projectService.IsSourceProject(projectId));

    public async Task<IRpcMethodResult> LinkSharingKey(
        string projectId,
        string role,
        string shareLinkType,
        int daysBeforeExpiration
    )
    {
        try
        {
            return Ok(
                await projectService.GetLinkSharingKeyAsync(
                    UserId,
                    projectId,
                    role,
                    shareLinkType,
                    daysBeforeExpiration
                )
            );
        }
        catch (ForbiddenException)
        {
            return ForbiddenError();
        }
        catch (DataNotFoundException dnfe)
        {
            return NotFoundError(dnfe.Message);
        }
        catch (Exception)
        {
            _exceptionHandler.RecordEndpointInfoForException(
                new Dictionary<string, string>
                {
                    { "method", "LinkSharingKey" },
                    { "projectId", projectId },
                    { "role", role },
                    { "shareLinkType", shareLinkType },
                    { "daysBeforeExpiration", daysBeforeExpiration.ToString() },
                }
            );
            throw;
        }
    }

    [Obsolete(
        "New endpoints require the share link type. Old clients would only ever request a recipient link for email. Deprecated 2023-04"
    )]
    public async Task<IRpcMethodResult> LinkSharingKey(string projectId, string role) =>
        await LinkSharingKey(projectId, role, ShareLinkType.Recipient, 14);

    public async Task<IRpcMethodResult> ReserveLinkSharingKey(string shareKey, int daysBeforeExpiration)
    {
        try
        {
            await projectService.ReserveLinkSharingKeyAsync(UserId, shareKey, daysBeforeExpiration);
            return Ok();
        }
        catch (DataNotFoundException dnfe)
        {
            return NotFoundError(dnfe.Message);
        }
        catch (Exception)
        {
            _exceptionHandler.RecordEndpointInfoForException(
                new Dictionary<string, string>
                {
                    { "method", "ReserveLinkSharingKey" },
                    { "shareKey", shareKey },
                    { "daysBeforeExpiration", daysBeforeExpiration.ToString() },
                }
            );
            throw;
        }
    }

    public async Task<IRpcMethodResult> AddTranslateMetrics(string projectId, TranslateMetrics metrics)
    {
        try
        {
            await projectService.AddTranslateMetricsAsync(UserId, projectId, metrics);
            return Ok();
        }
        catch (ForbiddenException)
        {
            return ForbiddenError();
        }
        catch (DataNotFoundException dnfe)
        {
            return NotFoundError(dnfe.Message);
        }
        catch (Exception)
        {
            _exceptionHandler.RecordEndpointInfoForException(
                new Dictionary<string, string>
                {
                    { "method", "AddTranslateMetrics" },
                    { "metricsId", metrics.Id },
                    { "projectId", projectId },
                }
            );
            throw;
        }
    }

    public async Task<IRpcMethodResult> AddUserFeedback(string projectId, UserFeedbackParams feedbackParams)
    {
        try
        {
            await projectService.AddUserFeedbackAsync(UserId, projectId, feedbackParams);
            return Ok();
        }
        catch (ForbiddenException)
        {
            return ForbiddenError();
        }
        catch (DataNotFoundException dnfe)
        {
            return NotFoundError(dnfe.Message);
        }
        catch (Exception)
        {
            _exceptionHandler.RecordEndpointInfoForException(
                new Dictionary<string, string>
                {
                    { "method", "AddUserFeedback" },
                    { "projectId", projectId },
                    { "type", feedbackParams.Type },
                    { "source", feedbackParams.Source },
                    { "permission", feedbackParams.Permission },
                }
            );
            throw;
        }
    }

    public async Task<IRpcMethodResult> Sync(string projectId)
    {
        try
        {
            await projectService.SyncAsync(UserId, projectId);
            return Ok();
        }
        catch (Exception ex) when (ex is ForbiddenException or UnauthorizedAccessException)
        {
            return ForbiddenError();
        }
        catch (ParatextTokenExpiredException e)
        {
            return UnauthorizedError(e.Message);
        }
        catch (DataNotFoundException dnfe)
        {
            return NotFoundError(dnfe.Message);
        }
        catch (Exception)
        {
            _exceptionHandler.RecordEndpointInfoForException(
                new Dictionary<string, string> { { "method", "Sync" }, { "projectId", projectId } }
            );
            throw;
        }
    }

    public async Task<IRpcMethodResult> CancelSync(string projectId)
    {
        try
        {
            await projectService.CancelSyncAsync(UserId, projectId);
            return Ok();
        }
        catch (ForbiddenException)
        {
            return ForbiddenError();
        }
        catch (DataNotFoundException dnfe)
        {
            return NotFoundError(dnfe.Message);
        }
        catch (Exception)
        {
            _exceptionHandler.RecordEndpointInfoForException(
                new Dictionary<string, string> { { "method", "CancelSync" }, { "projectId", projectId } }
            );
            throw;
        }
    }

    public async Task<IRpcMethodResult> DeleteAudio(string projectId, string ownerId, string dataId)
    {
        try
        {
            await projectService.DeleteAudioAsync(UserId, projectId, ownerId, dataId);
            return Ok();
        }
        catch (ForbiddenException)
        {
            return ForbiddenError();
        }
        catch (DataNotFoundException dnfe)
        {
            return NotFoundError(dnfe.Message);
        }
        catch (FormatException fe)
        {
            return InvalidParamsError(fe.Message);
        }
        catch (Exception)
        {
            _exceptionHandler.RecordEndpointInfoForException(
                new Dictionary<string, string>
                {
                    { "method", "DeleteAudio" },
                    { "projectId", projectId },
                    { "ownerId", ownerId },
                    { "dataId", dataId },
                }
            );
            throw;
        }
    }

    public async Task<IRpcMethodResult> MarkTrainingDataDeleted(string projectId, string dataId)
    {
        try
        {
            await trainingDataService.MarkFileDeleted(UserId, projectId, dataId);
            return Ok();
        }
        catch (ForbiddenException)
        {
            return ForbiddenError();
        }
        catch (DataNotFoundException dnfe)
        {
            return NotFoundError(dnfe.Message);
        }
        catch (Exception)
        {
            _exceptionHandler.RecordEndpointInfoForException(
                new Dictionary<string, string>
                {
                    { "method", "MarkTrainingDataDeleted" },
                    { "projectId", projectId },
                    { "dataId", dataId },
                }
            );
            throw;
        }
    }

    public async Task<IRpcMethodResult> EventMetrics(
        string? projectId,
        EventScope[]? scopes = null,
        string[]? eventTypes = null,
        DateTime? fromDate = null,
        DateTime? toDate = null,
        int pageIndex = 0,
        int pageSize = int.MaxValue
    )
    {
        try
        {
            return Ok(
                await projectService.GetEventMetricsAsync(
                    UserId,
                    SystemRoles,
                    projectId,
                    scopes,
                    eventTypes,
                    fromDate,
                    toDate,
                    pageIndex,
                    pageSize
                )
            );
        }
        catch (ForbiddenException)
        {
            return ForbiddenError();
        }
        catch (DataNotFoundException dnfe)
        {
            return NotFoundError(dnfe.Message);
        }
        catch (FormatException fe)
        {
            return InvalidParamsError(fe.Message);
        }
        catch (Exception)
        {
            _exceptionHandler.RecordEndpointInfoForException(
                new Dictionary<string, string>
                {
                    { "method", "EventMetrics" },
                    { "projectId", projectId },
                    { "pageIndex", pageIndex.ToString() },
                    { "pageSize", pageSize.ToString() },
                    { "scope", string.Join(',', scopes ?? []) },
                    { "eventTypes", string.Join(',', eventTypes ?? []) },
                    { "fromDate", fromDate?.ToString("o") ?? string.Empty },
                    { "toDate", toDate?.ToString("o") ?? string.Empty },
                }
            );
            throw;
        }
    }

    public async Task<IRpcMethodResult> SyncMetrics(string projectId, int pageIndex, int pageSize)
    {
        try
        {
            return Ok(await projectService.GetSyncMetricsAsync(UserId, SystemRoles, projectId, pageIndex, pageSize));
        }
        catch (ForbiddenException)
        {
            return ForbiddenError();
        }
        catch (DataNotFoundException dnfe)
        {
            return NotFoundError(dnfe.Message);
        }
        catch (FormatException fe)
        {
            return InvalidParamsError(fe.Message);
        }
        catch (Exception)
        {
            _exceptionHandler.RecordEndpointInfoForException(
                new Dictionary<string, string>
                {
                    { "method", "SyncMetrics" },
                    { "projectId", projectId },
                    { "pageIndex", pageIndex.ToString() },
                    { "pageSize", pageSize.ToString() },
                }
            );
            throw;
        }
    }

    public IRpcMethodResult RetrievePreTranslationStatus(string projectId)
    {
        try
        {
            // Run the background job
            backgroundJobClient.Enqueue<IMachineApiService>(r =>
                r.RetrievePreTranslationStatusAsync(projectId, CancellationToken.None)
            );
            return Ok();
        }
        catch (Exception)
        {
            _exceptionHandler.RecordEndpointInfoForException(
                new Dictionary<string, string>
                {
                    { "method", "RetrievePreTranslationStatus" },
                    { "projectId", projectId },
                }
            );
            throw;
        }
    }

    public async Task<IRpcMethodResult> SetPreTranslate(string projectId, bool preTranslate)
    {
        try
        {
            await projectService.SetPreTranslateAsync(UserId, SystemRoles, projectId, preTranslate);
            return Ok();
        }
        catch (ForbiddenException)
        {
            return ForbiddenError();
        }
        catch (DataNotFoundException dnfe)
        {
            return NotFoundError(dnfe.Message);
        }
        catch (Exception)
        {
            _exceptionHandler.RecordEndpointInfoForException(
                new Dictionary<string, string>
                {
                    { "method", "SetPreTranslate" },
                    { "projectId", projectId },
                    { "preTranslate", preTranslate.ToString() },
                }
            );
            throw;
        }
    }

    public async Task<IRpcMethodResult> SetSyncDisabled(string projectId, bool isDisabled)
    {
        try
        {
            await projectService.SetSyncDisabledAsync(UserId, SystemRoles, projectId, isDisabled);
            return Ok();
        }
        catch (ForbiddenException)
        {
            return ForbiddenError();
        }
        catch (DataNotFoundException dnfe)
        {
            return NotFoundError(dnfe.Message);
        }
        catch (Exception)
        {
            _exceptionHandler.RecordEndpointInfoForException(
                new Dictionary<string, string>
                {
                    { "method", "SetSyncDisabled" },
                    { "projectId", projectId },
                    { "isDisabled", isDisabled.ToString() },
                }
            );
            throw;
        }
    }

    [Obsolete(
        "Use OnboardingRequestRpcController.GetProjectMetadata with either paratextId or scriptureForgeId instead for more flexible querying. Deprecated 2026-02"
    )]
    public async Task<IRpcMethodResult> GetProjectIdByParatextId(string paratextId)
    {
        try
        {
            string projectId = await projectService.GetProjectIdFromParatextIdAsync(SystemRoles, paratextId);
            return Ok(projectId);
        }
        catch (ForbiddenException)
        {
            return ForbiddenError();
        }
        catch (DataNotFoundException dnfe)
        {
            return NotFoundError(dnfe.Message);
        }
        catch (InvalidOperationException e)
        {
            return InvalidParamsError(e.Message);
        }
        catch (Exception)
        {
            _exceptionHandler.RecordEndpointInfoForException(
                new Dictionary<string, string>
                {
                    { "method", "GetProjectIdByParatextId" },
                    { "paratextId", paratextId },
                }
            );
            throw;
        }
    }

    public async Task<IRpcMethodResult> SetServalConfig(string projectId, string? servalConfig)
    {
        try
        {
            await projectService.SetServalConfigAsync(UserId, SystemRoles, projectId, servalConfig);
            return Ok();
        }
        catch (ForbiddenException)
        {
            return ForbiddenError();
        }
        catch (DataNotFoundException dnfe)
        {
            return NotFoundError(dnfe.Message);
        }
        catch (Exception)
        {
            _exceptionHandler.RecordEndpointInfoForException(
                new Dictionary<string, string>
                {
                    { "method", "SetServalConfig" },
                    { "projectId", projectId },
                    { "servalConfig", servalConfig },
                }
            );
            throw;
        }
    }

    public async Task<IRpcMethodResult> SetDraftSources(
        string projectId,
        string[] draftingSourcesParatextIds,
        string[] trainingSourcesParatextIds
    )
    {
        try
        {
            await projectService.SetDraftSourcesAsync(
                UserId,
                SystemRoles,
                projectId,
                draftingSourcesParatextIds,
                trainingSourcesParatextIds
            );
            return Ok();
        }
        catch (ForbiddenException)
        {
            return ForbiddenError();
        }
        catch (DataNotFoundException dnfe)
        {
            return NotFoundError(dnfe.Message);
        }
        catch (InvalidOperationException e)
        {
            return InvalidParamsError(e.Message);
        }
        catch (Exception)
        {
            _exceptionHandler.RecordEndpointInfoForException(
                new Dictionary<string, string>
                {
                    { "method", "SetDraftSources" },
                    { "projectId", projectId },
                    { "draftingSourcesParatextIds", string.Join(',', draftingSourcesParatextIds) },
                    { "trainingSourcesParatextIds", string.Join(',', trainingSourcesParatextIds) },
                }
            );
            throw;
        }
    }

    public async Task<IRpcMethodResult> UpdateDraftSources(
        string projectId,
        DraftSourceConfiguration draftSourceConfiguration
    )
    {
        try
        {
            await projectService.UpdateDraftSourcesAsync(UserId, projectId, draftSourceConfiguration);
            return Ok();
        }
        catch (ForbiddenException)
        {
            return ForbiddenError();
        }
        catch (DataNotFoundException dnfe)
        {
            return NotFoundError(dnfe.Message);
        }
        catch (InvalidOperationException e)
        {
            return InvalidParamsError(e.Message);
        }
        catch (Exception)
        {
            _exceptionHandler.RecordEndpointInfoForException(
                new Dictionary<string, string>
                {
                    { "method", nameof(UpdateDraftSources) },
                    { "projectId", projectId },
                    {
                        "DraftingSourcesParatextIds",
                        string.Join(',', draftSourceConfiguration.DraftingSourcesParatextIds)
                    },
                    {
                        "TrainingSourcesParatextIds",
                        string.Join(',', draftSourceConfiguration.TrainingSourcesParatextIds)
                    },
                    {
                        "SelectedTrainingDataFiles",
                        string.Join(',', draftSourceConfiguration.SelectedTrainingDataFiles)
                    },
                }
            );
            throw;
        }
    }

    public async Task<IRpcMethodResult> SetUsfmConfig(string projectId, DraftUsfmConfig config)
    {
        try
        {
            await projectService.SetUsfmConfigAsync(UserId, projectId, config);
            return Ok();
        }
        catch (ForbiddenException)
        {
            return ForbiddenError();
        }
        catch (DataNotFoundException dnfe)
        {
            return NotFoundError(dnfe.Message);
        }
        catch (Exception)
        {
            _exceptionHandler.RecordEndpointInfoForException(
                new Dictionary<string, string> { { "method", "SetUsfmConfig" }, { "projectId", projectId } }
            );
            throw;
        }
    }

    public async Task<IRpcMethodResult> TransceleratorQuestions(string projectId)
    {
        try
        {
            return Ok(await projectService.TransceleratorQuestionsAsync(UserId, projectId));
        }
        catch (ForbiddenException)
        {
            return ForbiddenError();
        }
        catch (DataNotFoundException dnfe)
        {
            return NotFoundError(dnfe.Message);
        }
        catch (Exception)
        {
            _exceptionHandler.RecordEndpointInfoForException(
                new Dictionary<string, string> { { "method", "TransceleratorQuestions" }, { "projectId", projectId } }
            );
            throw;
        }
    }

    public async Task<IRpcMethodResult> SetRoleProjectPermissions(string projectId, string role, string[] permissions)
    {
        try
        {
            await projectService.SetRoleProjectPermissionsAsync(UserId, projectId, role, permissions);
            return Ok();
        }
        catch (ForbiddenException)
        {
            return ForbiddenError();
        }
        catch (DataNotFoundException dnfe)
        {
            return NotFoundError(dnfe.Message);
        }
        catch (Exception)
        {
            _exceptionHandler.RecordEndpointInfoForException(
                new Dictionary<string, string>
                {
                    { "method", "SetRoleProjectPermissions" },
                    { "projectId", projectId },
                    { "role", role },
                    { "permissions", string.Join(',', permissions) },
                }
            );
            throw;
        }
    }

    public async Task<IRpcMethodResult> SetUserProjectPermissions(string projectId, string userId, string[] permissions)
    {
        try
        {
            await projectService.SetUserProjectPermissionsAsync(UserId, projectId, userId, permissions);
            return Ok();
        }
        catch (ForbiddenException)
        {
            return ForbiddenError();
        }
        catch (DataNotFoundException dnfe)
        {
            return NotFoundError(dnfe.Message);
        }
        catch (Exception)
        {
            _exceptionHandler.RecordEndpointInfoForException(
                new Dictionary<string, string>
                {
                    { "method", "SetUserProjectPermissions" },
                    { "projectId", projectId },
                    { "userId", userId },
                    { "permissions", string.Join(',', permissions) },
                }
            );
            throw;
        }
    }

    // TODO (scripture audio) Add ability to update audio timing data and associated file URL
    public async Task<IRpcMethodResult> CreateAudioTimingData(
        string projectId,
        int book,
        int chapter,
        List<AudioTiming> timingData,
        string audioUrl
    )
    {
        try
        {
            await projectService.CreateAudioTimingData(UserId, projectId, book, chapter, timingData, audioUrl);
            return Ok();
        }
        catch (ForbiddenException)
        {
            return ForbiddenError();
        }
        catch (DataNotFoundException dnfe)
        {
            return NotFoundError(dnfe.Message);
        }
        catch (Exception)
        {
            _exceptionHandler.RecordEndpointInfoForException(
                new Dictionary<string, string>
                {
                    { "method", "CreateAudioTimingData" },
                    { "projectId", projectId },
                    { "book", book.ToString() },
                    { "chapter", chapter.ToString() },
                    { "timingData", string.Join("\n", timingData) },
                    { "audioUrl", audioUrl },
                }
            );
            throw;
        }
    }

    public async Task<IRpcMethodResult> DeleteAudioTimingData(string projectId, int book, int chapter)
    {
        try
        {
            await projectService.DeleteAudioTimingData(UserId, projectId, book, chapter);
            return Ok();
        }
        catch (ForbiddenException)
        {
            return ForbiddenError();
        }
        catch (DataNotFoundException)
        {
            return NotFoundError("Audio timing data not found");
        }
        catch (Exception)
        {
            _exceptionHandler.RecordEndpointInfoForException(
                new Dictionary<string, string>
                {
                    { "method", "DeleteAudioTimingData" },
                    { "projectId", projectId },
                    { "book", book.ToString() },
                    { "chapter", chapter.ToString() },
                }
            );
            throw;
        }
    }

    [Obsolete("Use ApplyPreTranslationToProject instead. Deprecated 2026-03")]
    public async Task<IRpcMethodResult> AddChapters(string projectId, int book, int[] chapters)
    {
        try
        {
            await projectService.AddChaptersAsync(UserId, projectId, book, chapters);
            return Ok();
        }
        catch (ForbiddenException)
        {
            return ForbiddenError();
        }
        catch (DataNotFoundException dnfe)
        {
            return NotFoundError(dnfe.Message);
        }
        catch
        {
            _exceptionHandler.RecordEndpointInfoForException(
                new Dictionary<string, string>
                {
                    { "method", "AddChapters" },
                    { "projectId", projectId },
                    { "book", book.ToString() },
                    { "chapters", string.Join(',', chapters) },
                }
            );
            throw;
        }
    }

    [Obsolete("New endpoints require lastVerse. Old clients do not provide lastVerse. Deprecated 2025-03")]
    public async Task<IRpcMethodResult> SetDraftApplied(string projectId, int book, int chapter, bool draftApplied)
    {
        try
        {
            await projectService.SetDraftAppliedAsync(UserId, projectId, book, chapter, draftApplied, 0);
            return Ok();
        }
        catch (ForbiddenException)
        {
            return ForbiddenError();
        }
        catch (DataNotFoundException ex)
        {
            return NotFoundError(ex.Message);
        }
        catch (Exception)
        {
            _exceptionHandler.RecordEndpointInfoForException(
                new Dictionary<string, string>
                {
                    { "method", "SetDraftApplied" },
                    { "projectId", projectId },
                    { "book", book.ToString() },
                    { "chapter", chapter.ToString() },
                    { "draftApplied", draftApplied.ToString() },
                }
            );
            throw;
        }
    }

    [Obsolete("Use ApplyPreTranslationToProject instead. Deprecated 2026-08")]
    public async Task<IRpcMethodResult> SetDraftApplied(
        string projectId,
        int book,
        int chapter,
        bool draftApplied,
        int lastVerse
    )
    {
        try
        {
            await projectService.SetDraftAppliedAsync(UserId, projectId, book, chapter, draftApplied, lastVerse);
            return Ok();
        }
        catch (ForbiddenException)
        {
            return ForbiddenError();
        }
        catch (DataNotFoundException ex)
        {
            return NotFoundError(ex.Message);
        }
        catch (Exception)
        {
            _exceptionHandler.RecordEndpointInfoForException(
                new Dictionary<string, string>
                {
                    { "method", "SetDraftApplied" },
                    { "projectId", projectId },
                    { "book", book.ToString() },
                    { "chapter", chapter.ToString() },
                    { "draftApplied", draftApplied.ToString() },
                    { "lastVerse", lastVerse.ToString() },
                }
            );
            throw;
        }
    }

    public async Task<IRpcMethodResult> SetIsValid(string projectId, int book, int chapter, bool isValid)
    {
        try
        {
            await projectService.SetIsValidAsync(UserId, projectId, book, chapter, isValid);
            return Ok();
        }
        catch (ForbiddenException)
        {
            return ForbiddenError();
        }
        catch (DataNotFoundException ex)
        {
            return NotFoundError(ex.Message);
        }
        catch (Exception)
        {
            _exceptionHandler.RecordEndpointInfoForException(
                new Dictionary<string, string>
                {
                    { "method", "SetIsValid" },
                    { "projectId", projectId },
                    { "book", book.ToString() },
                    { "chapter", chapter.ToString() },
                    { "isValid", isValid.ToString() },
                }
            );
            throw;
        }
    }

    public async Task<IRpcMethodResult> GetProjectProgress(string projectId)
    {
        try
        {
            BookProgress[] progress = await projectService.GetProjectProgressAsync(UserId, projectId);
            return Ok(progress);
        }
        catch (ForbiddenException)
        {
            return ForbiddenError();
        }
        catch (DataNotFoundException dnfe)
        {
            return NotFoundError(dnfe.Message);
        }
        catch (Exception)
        {
            _exceptionHandler.RecordEndpointInfoForException(
                new Dictionary<string, string> { { "method", "GetProjectProgress" }, { "projectId", projectId } }
            );
            throw;
        }
    }

    public async Task<IRpcMethodResult> SetAvailableDraftingEngines(string projectId, DraftingEngine[] draftingEngines)
    {
        try
        {
            await projectService.SetAvailableDraftingEnginesAsync(UserId, SystemRoles, projectId, draftingEngines);
            return Ok();
        }
        catch (ForbiddenException)
        {
            return ForbiddenError();
        }
        catch (DataNotFoundException e)
        {
            return NotFoundError(e.Message);
        }
        catch (Exception)
        {
            _exceptionHandler.RecordEndpointInfoForException(
                new Dictionary<string, string>
                {
                    { "method", nameof(SetAvailableDraftingEngines) },
                    { "projectId", projectId },
                    { "draftingEngines", string.Join(',', draftingEngines) },
                }
            );
            throw;
        }
    }

    public async Task<IRpcMethodResult> SetDraftingEngine(string projectId, DraftingEngine draftingEngine)
    {
        try
        {
            await projectService.SetDraftingEngineAsync(UserId, SystemRoles, projectId, draftingEngine);
            return Ok();
        }
        catch (ForbiddenException)
        {
            return ForbiddenError();
        }
        catch (InvalidOperationException e)
        {
            return InvalidParamsError(e.Message);
        }
        catch (DataNotFoundException e)
        {
            return NotFoundError(e.Message);
        }
        catch (Exception)
        {
            _exceptionHandler.RecordEndpointInfoForException(
                new Dictionary<string, string>
                {
                    { "method", nameof(SetDraftingEngine) },
                    { "projectId", projectId },
                    { "draftingEngine", draftingEngine.ToString() },
                }
            );
            throw;
        }
    }
}
