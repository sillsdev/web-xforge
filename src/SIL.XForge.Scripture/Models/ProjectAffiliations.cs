using System.Collections.Generic;

namespace SIL.XForge.Scripture.Models;

/// <summary>
/// The organizations linked to a project in its Paratext Registry metadata, other than its managing organizations.
/// </summary>
/// <param name="RightsHolderIds">The organizations that own the content (copyright).</param>
/// <param name="RightsAdminId">The rights administrator organization, if there is one.</param>
/// <param name="Contributors">The contributing agencies, and what each contributes.</param>
public record ProjectAffiliations(
    IReadOnlyList<string> RightsHolderIds,
    string? RightsAdminId,
    IReadOnlyList<ProjectContributor> Contributors
);

/// <summary>
/// An organization that contributes to a project, as recorded in its Paratext Registry metadata.
/// </summary>
public class ProjectContributor
{
    /// <summary>The Registry identifier of the organization.</summary>
    public string OrganizationId { get; set; } = string.Empty;

    /// <summary>Whether the organization contributes content.</summary>
    public bool Content { get; set; }

    /// <summary>Whether the organization contributes to publication.</summary>
    public bool Publication { get; set; }

    /// <summary>Whether the organization contributes to management.</summary>
    public bool Management { get; set; }

    /// <summary>Whether the organization contributes quality assurance.</summary>
    public bool QualityAssurance { get; set; }

    /// <summary>Whether the organization contributes finance.</summary>
    public bool Finance { get; set; }
}
