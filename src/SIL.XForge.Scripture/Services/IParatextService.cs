#nullable disable warnings
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using SIL.Converters.Usj;
using SIL.Scripture;
using SIL.XForge.Models;
using SIL.XForge.Realtime;
using SIL.XForge.Scripture.Models;
using SIL.XForge.Utils;

namespace SIL.XForge.Scripture.Services;

public interface IParatextService
{
    void Init();
    Task<bool> CanUserAuthenticateToPTRegistryAsync(UserSecret userSecret);
    Task<bool> CanUserAuthenticateToPTArchivesAsync(string userSFId);
    Task<IReadOnlyList<ParatextProject>> GetProjectsAsync(UserSecret userSecret);
    string? GetParatextUsername(UserSecret userSecret);
    void ForceParatextUsername(string username, string forcedUsername);
    void ClearForcedUsernames();
    Task<Attempt<string>> TryGetProjectRoleAsync(UserSecret userSecret, string paratextId, CancellationToken token);
    ParatextSettings? GetParatextSettings(UserSecret userSecret, string paratextId);
    ScrVers? GetProjectVersification(string paratextId);

    Task<IReadOnlyList<ParatextResource>> GetResourcesAsync(string userId);
    bool IsResource(string? paratextId);
    Task<string> GetResourcePermissionAsync(string paratextId, string sfUserId, CancellationToken token);
    Task<ManagingParty> GetManagingPartyAsync(UserSecret userSecret, string paratextId, CancellationToken token);
    Task<ProjectAffiliations> GetProjectAffiliationsAsync(
        UserSecret userSecret,
        string paratextId,
        CancellationToken token
    );
    Task<IReadOnlyList<ParatextProjectUser>> GetParatextUsersAsync(
        UserSecret userSecret,
        SFProject project,
        CancellationToken token
    );
    Task<Dictionary<string, string>> GetPermissionsAsync(
        UserSecret userSecret,
        SFProject project,
        IReadOnlyDictionary<string, string> ptUsernameMapping,
        int book = 0,
        int chapter = 0,
        CancellationToken token = default
    );
    bool ResourceDocsNeedUpdating(SFProject project, ParatextResource resource);

    string ConvertUsxToUsfm(UserSecret userSecret, string paratextId, int bookNum, XDocument usx);
    IReadOnlyList<int> GetBookList(UserSecret userSecret, string paratextId);
    string GetBookText(UserSecret userSecret, string paratextId, int bookNum, string? usfm = null);
    Task<int> PutBookText(
        UserSecret userSecret,
        string paratextId,
        int bookNum,
        XDocument usx,
        Dictionary<int, string> chapterAuthors = null
    );
    string GetNotes(UserSecret userSecret, string paratextId, int bookNum);
    Task<IReadOnlyList<ParatextNote>?> GetNoteThreadsAsync(UserSecret userSecret, string paratextId);
    SyncMetricInfo PutNotes(UserSecret userSecret, string paratextId, XElement notesElement);
    Task<SyncMetricInfo> UpdateParatextCommentsAsync(
        UserSecret userSecret,
        string paratextId,
        IEnumerable<IDocument<NoteThread>> noteThreadDocs,
        IReadOnlyDictionary<string, string> userIdsToUsernames,
        Dictionary<string, ParatextUserProfile> ptProjectUsers,
        int sfNoteTagId
    );
    IEnumerable<NoteThreadChange> GetNoteThreadChanges(
        UserSecret userSecret,
        string paratextId,
        int? bookNum,
        IEnumerable<IDocument<NoteThread>> noteThreadDocs,
        Dictionary<int, ChapterDelta> chapterDeltas,
        Dictionary<string, ParatextUserProfile> ptProjectUsers
    );
    int UpdateCommentTag(UserSecret userSecret, string paratextId, NoteTag noteTag);
    Task<BiblicalTermsChanges> GetBiblicalTermsAsync(UserSecret userSecret, string paratextId, IEnumerable<int> books);
    SyncMetricInfo UpdateBiblicalTerms(
        UserSecret userSecret,
        string paratextId,
        IReadOnlyList<BiblicalTerm> biblicalTerms
    );
    Task<SyncMetricInfo> UpdateParatextPermissionsForNewBooksAsync(
        UserSecret userSecret,
        string paratextId,
        IDocument<SFProject> projectDoc,
        int[] booksToUpdate,
        bool currentUserOnly,
        bool writeToParatext,
        IReadOnlyDictionary<int, int[]>? addedChapters = null
    );
    string? GetLatestSharedVersion(UserSecret userSecret, string paratextId);
    string GetRepoRevision(UserSecret userSecret, string paratextId);
    void SetRepoToRevision(UserSecret userSecret, string paratextId, string desiredRevision);
    bool BackupExists(UserSecret userSecret, string paratextId);
    bool BackupRepository(UserSecret userSecret, string paratextId);
    bool RestoreRepository(UserSecret userSecret, string paratextId);
    bool LocalProjectDirExists(string paratextId);
    WritingSystem GetWritingSystem(UserSecret userSecret, string paratextId);
    void ClearParatextDataCaches(UserSecret userSecret, string paratextId);
    void InitializeCommentManager(UserSecret userSecret, string paratextId);
    bool UserCanEdit(UserSecret userSecret, string paratextId, string scriptureRange);

    Task<TextSnapshot> GetSnapshotAsync(
        UserSecret userSecret,
        string sfProjectId,
        string book,
        int chapter,
        DateTime timestamp
    );

    IAsyncEnumerable<DocumentRevision> GetRevisionHistoryAsync(
        UserSecret userSecret,
        string sfProjectId,
        string book,
        int chapter
    );

    /// <summary>
    /// Gets the chapters in the USFM file as individual USJ objects.
    /// </summary>
    /// <param name="userSecret">The user secret.</param>
    /// <param name="paratextId">The project's paratext identifier.</param>
    /// <param name="bookNum">The book number.</param>
    /// <param name="usfm">The book USFM.</param>
    /// <returns>The chapters enumerated in order from chapter 1 until the last chapter.</returns>
    /// <remarks>
    /// If chapters are missing, they will be present in the collection at the correct position,
    /// but will have an empty Content array.
    /// </remarks>
    IEnumerable<Usj> GetChaptersAsUsj(UserSecret userSecret, string paratextId, int bookNum, string usfm);

    Task<ParatextProject> SendReceiveAsync(
        UserSecret userSecret,
        string paratextId,
        IProgress<ProgressState> progress = null,
        CancellationToken token = default,
        SyncMetrics syncMetrics = null
    );
}
