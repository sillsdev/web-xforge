using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SIL.XForge.Scripture.Models;
using SIL.XForge.Scripture.Services;
using SIL.XForge.Services;

namespace SIL.XForge.Scripture.Controllers;

/// <summary>
/// Reports the Paratext Registry managing organization of each project, excluding Paratext resources.
/// </summary>
[Route("paratext-api/managing-organization-report")]
[ApiController]
[Authorize]
public class ManagingOrganizationReportController(
    IExceptionHandler exceptionHandler,
    IManagingOrganizationReportService reportService,
    IUserAccessor userAccessor
) : ControllerBase
{
    /// <summary>
    /// Starts creating the report.
    /// </summary>
    /// <returns>The background job identifier.</returns>
    /// <response code="200">The job was started.</response>
    /// <response code="403">The user is not a system administrator or Serval administrator.</response>
    [HttpPost]
    public ActionResult<string> StartReport()
    {
        exceptionHandler.RecordUserIdForException(userAccessor.UserId);
        try
        {
            return Ok(reportService.StartReport(userAccessor.UserId, userAccessor.SystemRoles));
        }
        catch (ForbiddenException)
        {
            return Forbid();
        }
    }

    /// <summary>
    /// Gets the status of the report, including the report itself once it has finished.
    /// </summary>
    /// <param name="jobId">The background job identifier.</param>
    /// <returns>The job status.</returns>
    /// <response code="200">The status was retrieved.</response>
    /// <response code="403">The user did not start the job, or is not an administrator.</response>
    /// <response code="404">The job does not exist.</response>
    [HttpGet("{jobId}")]
    public ActionResult<ManagingOrganizationReportJobStatus> GetReportStatus(string jobId)
    {
        exceptionHandler.RecordUserIdForException(userAccessor.UserId);
        try
        {
            return Ok(reportService.GetReportStatus(userAccessor.UserId, userAccessor.SystemRoles, jobId));
        }
        catch (ForbiddenException)
        {
            return Forbid();
        }
        catch (DataNotFoundException)
        {
            return NotFound();
        }
    }
}
