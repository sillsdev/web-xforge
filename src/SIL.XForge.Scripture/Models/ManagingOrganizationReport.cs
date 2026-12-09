using System.Collections.Generic;

namespace SIL.XForge.Scripture.Models;

/// <summary>
/// The managing organizations of the Scripture Forge projects, excluding Paratext resources.
/// </summary>
public class ManagingOrganizationReport
{
    public List<ManagingOrganizationReportRow> Rows { get; set; } = [];
}

/// <summary>
/// The managing organizations of one project.
/// </summary>
public class ManagingOrganizationReportRow
{
    public string SFProjectId { get; set; } = string.Empty;
    public string ParatextId { get; set; } = string.Empty;
    public string ShortName { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Whether drafting is currently enabled for the project.
    /// </summary>
    public bool DraftingEnabled { get; set; }

    /// <summary>
    /// The Registry identifiers of the managing organizations, if they could be retrieved.
    /// </summary>
    public List<string> ManagingOrganizationIds { get; set; } = [];

    /// <summary>
    /// Whether the project is an independent translator's project, or <c>null</c> if this could not be retrieved.
    /// </summary>
    public bool? IndependentTranslatorProject { get; set; }

    /// <summary>
    /// Whether the project's other affiliated organizations (rights holders, rights administrator and contributors)
    /// were retrieved. These are only looked up once the managing organizations have been found.
    /// </summary>
    public bool AffiliationsRetrieved { get; set; }

    /// <summary>
    /// The Registry identifiers of the organizations that own the content (copyright).
    /// </summary>
    public List<string> RightsHolderIds { get; set; } = [];

    /// <summary>
    /// The Registry identifier of the rights administrator organization, if there is one.
    /// </summary>
    public string? RightsAdminId { get; set; }

    /// <summary>
    /// The contributing agencies, and what each contributes.
    /// </summary>
    public List<ProjectContributor> Contributors { get; set; } = [];

    /// <summary>
    /// The outcome of the lookup. One of the <see cref="ManagingOrganizationLookupStatus"/> values.
    /// </summary>
    public string Status { get; set; } = string.Empty;
}

public static class ManagingOrganizationLookupStatus
{
    /// <summary>The managing organizations were retrieved.</summary>
    public const string Found = "found";

    /// <summary>No Paratext member of the project has a Paratext login stored in Scripture Forge.</summary>
    public const string NoMemberWithLogin = "no_member_with_login";

    /// <summary>The Registry does not have the project.</summary>
    public const string NotInRegistry = "not_in_registry";

    /// <summary>
    /// The lookup failed for every Paratext member of the project, for example because their logins expired.
    /// </summary>
    public const string Failed = "failed";
}

/// <summary>
/// The status of a background job that creates a <see cref="ManagingOrganizationReport"/>.
/// </summary>
public class ManagingOrganizationReportJobStatus
{
    /// <summary>
    /// Whether the job has finished, whether successfully or not.
    /// </summary>
    public bool Finished { get; set; }

    /// <summary>
    /// Whether the job finished successfully.
    /// </summary>
    public bool Succeeded { get; set; }

    /// <summary>
    /// The report, if the job finished successfully.
    /// </summary>
    public ManagingOrganizationReport? Report { get; set; }
}
