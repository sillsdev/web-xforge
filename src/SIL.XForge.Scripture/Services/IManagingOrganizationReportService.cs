using System.Threading;
using System.Threading.Tasks;
using SIL.XForge.Scripture.Models;
using SIL.XForge.Services;

namespace SIL.XForge.Scripture.Services;

/// <summary>
/// Reports the Paratext Registry managing organizations of each Scripture Forge project, excluding Paratext resources,
/// along with the project's other affiliated organizations (rights holders, rights administrator and contributors).
/// </summary>
/// <remarks>
/// The Registry only tells a member of a project which organizations manage it, so the lookup uses the Paratext login
/// of a member of each project. The answer is the same whichever member asks. It runs inside Scripture Forge so that
/// refreshed Paratext tokens are stored in the same way as for every other Registry call.
/// </remarks>
public interface IManagingOrganizationReportService
{
    /// <summary>
    /// Starts a background job that creates the report.
    /// </summary>
    /// <param name="curUserId">The Scripture Forge user identifier of the user starting the job.</param>
    /// <param name="systemRoles">The system roles of the user starting the job.</param>
    /// <returns>The background job identifier.</returns>
    /// <exception cref="ForbiddenException">The user is not a system administrator or Serval administrator.</exception>
    string StartReport(string curUserId, string[] systemRoles);

    /// <summary>
    /// Creates the report. This is run as a background job by <see cref="StartReport"/>.
    /// </summary>
    /// <param name="curUserId">The Scripture Forge user identifier of the user who started the job.</param>
    /// <param name="token">The cancellation token.</param>
    /// <returns>The report.</returns>
    Task<ManagingOrganizationReport> CreateReportAsync(string curUserId, CancellationToken token);

    /// <summary>
    /// Gets the status of a background job started by <see cref="StartReport"/>.
    /// </summary>
    /// <param name="curUserId">The Scripture Forge user identifier of the user asking.</param>
    /// <param name="systemRoles">The system roles of the user asking.</param>
    /// <param name="jobId">The background job identifier.</param>
    /// <returns>The status of the job, including the report if it has finished successfully.</returns>
    /// <exception cref="ForbiddenException">The user did not start the job, or is not an administrator.</exception>
    /// <exception cref="DataNotFoundException">The job does not exist.</exception>
    ManagingOrganizationReportJobStatus GetReportStatus(string curUserId, string[] systemRoles, string jobId);
}
