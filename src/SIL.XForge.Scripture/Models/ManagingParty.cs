using System.Collections.Generic;

namespace SIL.XForge.Scripture.Models;

/// <summary>
/// The organizations that manage a project's registration in the Paratext Registry.
/// </summary>
/// <param name="OrganizationIds">
/// The Registry identifiers of the managing organizations. This is empty for an independent translator's project.
/// </param>
/// <param name="IndependentTranslatorProject">Whether the project is an independent translator's project.</param>
public record ManagingParty(IReadOnlyList<string> OrganizationIds, bool IndependentTranslatorProject);
