using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Hangfire;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Serval.Client;
using SIL.Converters.Usj;
using SIL.Machine.Corpora;
using SIL.Machine.QualityEstimation;
using SIL.Machine.Scripture;
using SIL.ObjectModel;
using SIL.Scripture;
using SIL.XForge.Configuration;
using SIL.XForge.DataAccess;
using SIL.XForge.EventMetrics;
using SIL.XForge.Models;
using SIL.XForge.Realtime;
using SIL.XForge.Realtime.Json0;
using SIL.XForge.Realtime.RichText;
using SIL.XForge.Scripture.Models;
using SIL.XForge.Services;
using SIL.XForge.Utils;
using BookConfidence = SIL.XForge.Scripture.Models.BookConfidence;
using Chapter = SIL.XForge.Scripture.Models.Chapter;
using TextInfo = SIL.XForge.Scripture.Models.TextInfo;

// Disable notice "The logging message template should not vary between calls to..."
#pragma warning disable CA2254

// Disable notice "Evaluation of this argument may be expensive and unnecessary if logging is disabled"
#pragma warning disable CA1873

namespace SIL.XForge.Scripture.Services;

/// <summary>
/// The Machine API service for use with <see cref="Controllers.MachineApiController"/>.
/// </summary>
public partial class MachineApiService(
    IBackgroundJobClient backgroundJobClient,
    IDeltaUsxMapper deltaUsxMapper,
    IRepository<DraftMetrics> draftMetrics,
    IEventMetricService eventMetricService,
    IExceptionHandler exceptionHandler,
    IHubContext<NotificationHub, INotifier> hubContext,
    IHubContext<DraftNotificationHub, IDraftNotifier> draftHubContext,
    IHangfireJobService hangfireJobService,
    ILogger<MachineApiService> logger,
    IMachineProjectService machineProjectService,
    IParatextService paratextService,
    IPreTranslationService preTranslationService,
    IRepository<SFProjectSecret> projectSecrets,
    ISFProjectRights projectRights,
    ISFProjectService projectService,
    IRealtimeService realtimeService,
    IRepository<SiteConfig> siteConfigs,
    IOptions<SiteOptions> siteOptions,
    ISyncService syncService,
    ITranslationBuildsClient translationBuildsClient,
    ITranslationEnginesClient translationEnginesClient,
    ITranslationEngineTypesClient translationEngineTypesClient,
    IRepository<UserSecret> userSecrets
) : IMachineApiService
{
    /// <summary>
    /// The Faulted build state.
    /// </summary>
    /// <remarks>
    /// NOTE: Serval returns states in TitleCase, while the frontend requires uppercase.
    /// </remarks>
    internal const string BuildStateFaulted = "FAULTED";

    /// <summary>
    /// The Queued build state.
    /// </summary>
    /// <remarks>
    /// SF returns this state while the files are being uploaded to Serval.
    /// </remarks>
    internal const string BuildStateQueued = "QUEUED";

    /// <summary>
    /// The Finishing build state.
    /// </summary>
    /// <remarks>
    /// SF returns this state while the pre-translation drafts are being downloaded to SF.
    /// </remarks>
    internal const string BuildStateFinishing = "FINISHING";

    /// <summary>
    /// The Completed build state.
    /// </summary>
    /// <remarks>
    /// Serval returns this state when the build is completed.
    /// </remarks>
    internal const string BuildStateCompleted = "COMPLETED";

    /// <summary>
    /// How long a build may remain queued before it is presumed to have failed to reach Serval.
    /// Shared by the queued-state report and the start-build claim so the two cannot disagree on staleness.
    /// </summary>
    internal static readonly TimeSpan QueuedBuildStaleThreshold = TimeSpan.FromHours(6);

    private static readonly IEqualityComparer<IList<string>> _listStringComparer = SequenceEqualityComparer.Create(
        EqualityComparer<string>.Default
    );
    private static readonly IEqualityComparer<IList<ProjectScriptureRange>> _listProjectScriptureRangeComparer =
        SequenceEqualityComparer.Create(EqualityComparer<ProjectScriptureRange>.Default);
    private static readonly IEqualityComparer<IList<string>?> _nullableListStringComparer =
        new NullableSequenceEqualityComparer<string>();

    /// <summary>
    /// Matches the chapter numbers of the \c markers in a USFM string.
    /// </summary>
    [GeneratedRegex(@"\\c\s+(\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex UsfmChapterRegex();

    public async Task<DraftApplyResult> ApplyPreTranslationToProjectAsync(
        string curUserId,
        string sfProjectId,
        string scriptureRange,
        string targetProjectId,
        DateTime timestamp,
        CancellationToken cancellationToken
    )
    {
        // Ensure that the user has permission to access the draft project
        SFProject project = await EnsureProjectPermissionAsync(
            curUserId,
            sfProjectId,
            isServalAdmin: false,
            cancellationToken
        );

        // Retrieve the user secret
        Attempt<UserSecret?> attempt = await userSecrets.TryGetAsync(curUserId, cancellationToken);
        if (!attempt.TryResult(out UserSecret? userSecret))
        {
            throw new DataNotFoundException("The user does not exist.");
        }

        // Connect to the realtime server
        await using IConnection connection = await realtimeService.ConnectAsync(curUserId);

        // Retrieve the chapter deltas
        var result = new DraftApplyResult();
        IDocument<SFProject> targetProjectDoc;
        List<int> createdBooks = [];
        List<int> updatedBooks = [];
        Dictionary<int, List<int>> createdChapters = [];
        List<(int bookNum, int chapterNum)> chaptersToNotify = [];
        List<(ChapterDelta chapterDelta, int bookNum)> chapterDeltas = [];
        try
        {
            // Load the target project
            targetProjectDoc = await connection.FetchAsync<SFProject>(targetProjectId);
            if (!targetProjectDoc.IsLoaded)
            {
                throw new DataNotFoundException("The project does not exist");
            }

            // Get the draft project versification
            ScrVers versification =
                paratextService.GetParatextSettings(userSecret, project.ParatextId)?.Versification
                ?? VerseRef.defaultVersification;

            // Get the target project versification
            ScrVers targetVersification =
                paratextService.GetParatextSettings(userSecret, targetProjectDoc.Data.ParatextId)?.Versification
                ?? VerseRef.defaultVersification;

            // Parse the scripture range
            ScriptureRangeParser scriptureRangeParser = new ScriptureRangeParser(versification);
            Dictionary<string, List<int>> booksAndChapters = scriptureRangeParser.GetChapters(scriptureRange);

            // Get the drafts for the scripture range
            foreach ((string book, List<int> bookChapters) in booksAndChapters)
            {
                // Warn if the last chapter is different (this will affect chapter creation)
                int bookNum = Canon.BookIdToNumber(book);
                int lastChapter = versification.GetLastChapter(bookNum);
                int targetLastChapter = targetVersification.GetLastChapter(bookNum);
                if (lastChapter != targetLastChapter)
                {
                    string message =
                        $"The draft project ({project.ShortName.Sanitize()}) versification for {book} has {lastChapter} chapters,"
                        + $" while the target project ({targetProjectDoc.Data.ShortName.Sanitize()}) has {targetLastChapter} chapters.";
                    logger.LogWarning(message);
                    result.Log += $"{message}\n";
                    await draftHubContext.NotifyDraftApplyProgress(
                        sfProjectId,
                        new DraftApplyState
                        {
                            BookNum = bookNum,
                            ChapterNum = 0,
                            Status = DraftApplyStatus.Warning,
                            Message = message,
                        }
                    );
                }

                // Ensure that if chapters is blank, it contains every chapter in the book.
                // ScriptureRangeParser will return no chapters, meaning all chapters,
                // if the scripture range just specifies a book without chapter numbers.
                List<int> chapters = bookChapters;
                if (chapters.Count == 0)
                {
                    chapters = [.. Enumerable.Range(1, lastChapter)];
                }
                await draftHubContext.NotifyDraftApplyProgress(
                    sfProjectId,
                    new DraftApplyState
                    {
                        BookNum = bookNum,
                        ChapterNum = 0,
                        Status = DraftApplyStatus.InProgress,
                        Message = $"Retrieving draft for {book}.",
                    }
                );

                // Store the USJ for each chapter, so if we download from Serval we only do it once per book
                List<Usj> chapterUsj = [];
                foreach (int chapterNum in chapters.Where(c => c > 0))
                {
                    // See if we have a draft locally
                    string id = TextDocument.GetDocId(sfProjectId, bookNum, chapterNum, TextDocument.Draft);
                    IDocument<TextDocument> textDocument = await connection.FetchAsync<TextDocument>(id);
                    IUsj usj;
                    if (textDocument.IsLoaded)
                    {
                        DateTime latestTimestampForRevision = await LatestTimestampForRevisionAsync(
                            curUserId,
                            project,
                            bookNum,
                            chapterNum,
                            isServalAdmin: false,
                            timestamp,
                            cancellationToken
                        );
                        // Retrieve the snapshot if it exists, or use the latest available if none
                        Snapshot<TextDocument> snapshot = await connection.FetchSnapshotAsync<TextDocument>(
                            id,
                            latestTimestampForRevision
                        );
                        usj = snapshot.Data ?? textDocument.Data;
                    }
                    else
                    {
                        // We do not have a draft locally, so we should retrieve it from Serval, and save it locally
                        if (chapterUsj.Count < chapterNum)
                        {
                            DraftUsfmConfig config =
                                project.TranslateConfig.DraftConfig.UsfmConfig ?? new DraftUsfmConfig();
                            string usfm = await preTranslationService.GetPreTranslationUsfmAsync(
                                sfProjectId,
                                bookNum,
                                chapterNum: 0,
                                config,
                                cancellationToken
                            );

                            // If the usfm is invalid, skip this book
                            if (string.IsNullOrWhiteSpace(usfm))
                            {
                                result.Failures.Add(book);
                                await draftHubContext.NotifyDraftApplyProgress(
                                    sfProjectId,
                                    new DraftApplyState
                                    {
                                        BookNum = bookNum,
                                        ChapterNum = 0,
                                        Status = DraftApplyStatus.Failed,
                                        Message = $"No draft available for {Canon.BookNumberToId(bookNum)}.",
                                    }
                                );
                                break;
                            }

                            // If the book id is invalid, skip this book
                            if (DeltaUsxMapper.ExtractBookId(usfm) != book)
                            {
                                result.Failures.Add(book);
                                await draftHubContext.NotifyDraftApplyProgress(
                                    sfProjectId,
                                    new DraftApplyState
                                    {
                                        BookNum = bookNum,
                                        ChapterNum = 0,
                                        Status = DraftApplyStatus.Failed,
                                        Message =
                                            $"Could not retrieve a valid draft for {Canon.BookNumberToId(bookNum)}.",
                                    }
                                );

                                break;
                            }

                            // Get the USFM as a list of USJ chapters
                            chapterUsj =
                            [
                                .. paratextService.GetChaptersAsUsj(userSecret, project.ParatextId, bookNum, usfm),
                            ];

                            // If the chapter is still not present, go to the next book
                            if (chapterUsj.Count < chapterNum)
                            {
                                // Don't report an error here, as sometimes the versification will report more chapters than the USFM has
                                break;
                            }
                        }

                        // Get the chapter USJ
                        usj = chapterUsj[chapterNum - 1];

                        // If the chapter is invalid, skip it
                        if (usj.Content.Count == 0)
                        {
                            // A blank chapter from Serval
                            result.Failures.Add($"{Canon.BookNumberToId(bookNum)} {chapterNum}");
                            await draftHubContext.NotifyDraftApplyProgress(
                                sfProjectId,
                                new DraftApplyState
                                {
                                    BookNum = bookNum,
                                    ChapterNum = chapterNum,
                                    Status = DraftApplyStatus.Failed,
                                    Message =
                                        $"Could not retrieve draft for {Canon.BookNumberToId(bookNum)} {chapterNum}.",
                                }
                            );
                            continue;
                        }

                        // Save the chapter to the realtime server
                        await SaveTextDocumentAsync(textDocument, usj);
                    }

                    // If the chapter is invalid, skip it
                    if (usj.Content.Count == 0)
                    {
                        // Likely a blank draft in the database
                        result.Failures.Add($"{Canon.BookNumberToId(bookNum)} {chapterNum}");
                        await draftHubContext.NotifyDraftApplyProgress(
                            sfProjectId,
                            new DraftApplyState
                            {
                                BookNum = bookNum,
                                ChapterNum = chapterNum,
                                Status = DraftApplyStatus.Failed,
                                Message = $"Could not retrieve draft for {Canon.BookNumberToId(bookNum)} {chapterNum}.",
                            }
                        );
                        continue;
                    }

                    // Then convert it to USX
                    XDocument usxDoc = UsjToUsx.UsjToUsxXDocument(usj);

                    // Then convert it to a Delta
                    IEnumerable<ChapterDelta> deltas = deltaUsxMapper.ToChapterDeltas(usxDoc);

                    // Ensure that the chapter was present in the USFM
                    ChapterDelta? chapterDelta = deltas.FirstOrDefault();
                    if (chapterDelta is not null)
                    {
                        chapterDeltas.Add((chapterDelta, bookNum));
                    }
                }

                await draftHubContext.NotifyDraftApplyProgress(
                    sfProjectId,
                    new DraftApplyState
                    {
                        BookNum = bookNum,
                        ChapterNum = 0,
                        TotalChapters = chapterDeltas.Count(cd => cd.bookNum == bookNum),
                        Status = DraftApplyStatus.InProgress,
                        Message = $"Calculated last chapter for {book}.",
                    }
                );
            }
        }
        catch (Exception e)
        {
            // Log the error, report to bugsnag, and report to the user via SignalR
            string message =
                $"Apply pre-translation draft exception occurred for project {sfProjectId.Sanitize()} running in background job.";
            logger.LogError(e, message);
            exceptionHandler.ReportException(e);
            result.Log += $"{message}\n";
            result.Log += $"{e}\n";
            await draftHubContext.NotifyDraftApplyProgress(
                sfProjectId,
                new DraftApplyState
                {
                    BookNum = 0,
                    ChapterNum = 0,
                    Status = DraftApplyStatus.Failed,
                    Message =
                        $"An error occurred applying your draft. Please email {siteOptions.Value.IssuesEmail} for help.",
                }
            );

            // Do not proceed to save the draft to the project
            return result;
        }

        bool successful = false;
        try
        {
            // Begin the transaction
            connection.BeginTransaction();

            // Begin a transaction, and update the project
            foreach ((ChapterDelta chapterDelta, int bookNum) in chapterDeltas)
            {
                // Create the new chapter record
                Chapter chapter = new Chapter
                {
                    DraftApplied = true,
                    IsValid = chapterDelta.IsValid,
                    Number = chapterDelta.Number,
                    LastVerse = chapterDelta.LastVerse,
                };

                // Create or update the relevant book and chapter records in the project
                int textIndex = targetProjectDoc.Data.Texts.FindIndex(t => t.BookNum == bookNum);
                if (textIndex == -1)
                {
                    // Create the new book record with the chapter
                    TextInfo text = new TextInfo { BookNum = bookNum, Chapters = [chapter] };
                    await targetProjectDoc.SubmitJson0OpAsync(op => op.Add(pd => pd.Texts, text));

                    // Record that the book and chapter were created
                    createdBooks.Add(bookNum);
                    createdChapters.Add(bookNum, [chapterDelta.Number]);
                }
                else
                {
                    int chapterIndex = targetProjectDoc
                        .Data.Texts[textIndex]
                        .Chapters.FindIndex(c => c.Number == chapterDelta.Number);
                    if (chapterIndex == -1)
                    {
                        // Get the index before and after
                        bool hasPrecedingChapter = targetProjectDoc
                            .Data.Texts[textIndex]
                            .Chapters.Any(c => c.Number < chapterDelta.Number);
                        int nextChapterIndex = targetProjectDoc
                            .Data.Texts[textIndex]
                            .Chapters.FindIndex(c => c.Number > chapterDelta.Number);

                        // Insert the chapter at the correct position
                        if (nextChapterIndex == -1)
                        {
                            // Add a new chapter record to the end of the array
                            await targetProjectDoc.SubmitJson0OpAsync(op =>
                                op.Add(pd => pd.Texts[textIndex].Chapters, chapter)
                            );
                        }
                        else if (!hasPrecedingChapter)
                        {
                            // Insert before other chapters
                            await targetProjectDoc.SubmitJson0OpAsync(op =>
                                op.Insert(pd => pd.Texts[textIndex].Chapters, 0, chapter)
                            );
                        }
                        else
                        {
                            // Insert before the next chapter
                            await targetProjectDoc.SubmitJson0OpAsync(op =>
                                op.Insert(pd => pd.Texts[textIndex].Chapters, nextChapterIndex, chapter)
                            );
                        }

                        // Record that the chapter was created
                        if (createdChapters.TryGetValue(bookNum, out List<int>? chapters))
                        {
                            chapters.Add(chapterDelta.Number);
                        }
                        else
                        {
                            createdChapters.Add(bookNum, [chapterDelta.Number]);
                        }
                    }
                    else
                    {
                        // Update the existing chapter record
                        await targetProjectDoc.SubmitJson0OpAsync(op =>
                        {
                            op.Set(pd => pd.Texts[textIndex].Chapters[chapterIndex].DraftApplied, chapter.DraftApplied);
                            op.Set(pd => pd.Texts[textIndex].Chapters[chapterIndex].IsValid, chapter.IsValid);
                            op.Set(pd => pd.Texts[textIndex].Chapters[chapterIndex].LastVerse, chapter.LastVerse);
                        });
                    }

                    // Record that an existing book was updated
                    if (!createdBooks.Contains(bookNum) && !updatedBooks.Contains(bookNum))
                    {
                        updatedBooks.Add(bookNum);
                    }
                }
            }

            // Update the permissions
            if (chapterDeltas.Count > 0)
            {
                await draftHubContext.NotifyDraftApplyProgress(
                    sfProjectId,
                    new DraftApplyState
                    {
                        BookNum = 0,
                        ChapterNum = 0,
                        Status = DraftApplyStatus.InProgress,
                        Message = "Loading permissions from Paratext.",
                    }
                );
                if (updatedBooks.Count > 0)
                {
                    // Update books for which chapters were added
                    await projectService.UpdatePermissionsAsync(
                        curUserId,
                        targetProjectDoc,
                        users: null,
                        books: chapterDeltas
                            .Where(c => updatedBooks.Contains(c.bookNum))
                            .Select(c => c.bookNum)
                            .Distinct()
                            .ToList(),
                        cancellationToken
                    );

                    // When the user is a project administrator, and do not have permission to
                    // update the specified books, add the permissions for them to update them.
                    await paratextService.UpdateParatextPermissionsForNewBooksAsync(
                        userSecret,
                        targetProjectDoc.Data.ParatextId,
                        targetProjectDoc,
                        booksToUpdate: [.. updatedBooks],
                        currentUserOnly: true,
                        writeToParatext: false,
                        addedChapters: updatedBooks.ToDictionary(
                            bookNum => bookNum,
                            bookNum => createdChapters.TryGetValue(bookNum, out List<int>? added) ? added.ToArray() : []
                        )
                    );
                }

                if (createdBooks.Count > 0)
                {
                    // Update permissions for new books, adding all users that should have access to them
                    await paratextService.UpdateParatextPermissionsForNewBooksAsync(
                        userSecret,
                        targetProjectDoc.Data.ParatextId,
                        targetProjectDoc,
                        booksToUpdate: [],
                        currentUserOnly: false,
                        writeToParatext: false
                    );
                }
            }

            // Determine the books that the user can write to at least one chapter of
            HashSet<int> writableBooks = GetWritableBooks(targetProjectDoc.Data, curUserId, chapterDeltas);

            // Create the text data documents, using the permissions matrix calculated above for permissions
            foreach ((ChapterDelta chapterDelta, int bookNum) in chapterDeltas)
            {
                // Ensure that the user has permission to write the book
                int textIndex = targetProjectDoc.Data.Texts.FindIndex(t => t.BookNum == bookNum);
                if (textIndex == -1)
                {
                    string bookId = Canon.BookNumberToId(bookNum);
                    if (result.Failures.Add(bookId))
                    {
                        // Only notify the book failure once per book
                        await draftHubContext.NotifyDraftApplyProgress(
                            sfProjectId,
                            new DraftApplyState
                            {
                                BookNum = bookNum,
                                ChapterNum = 0,
                                Status = DraftApplyStatus.Failed,
                                Message = $"You do not have permission to write to this book.",
                            }
                        );
                    }

                    continue;
                }

                bool canWriteBook =
                    targetProjectDoc
                        .Data.Texts[textIndex]
                        .Permissions.TryGetValue(curUserId, out string? bookPermission)
                    && bookPermission == TextInfoPermission.Write;
                // Only fail the whole book if the user cannot write to any of its chapters. An administrator may only
                // have write permission on some chapters, and not on the first chapter or the book as a whole.
                if (!writableBooks.Contains(bookNum))
                {
                    // Remove the book from the project if we created it, and proceed to the next chapter
                    if (createdBooks.Contains(bookNum))
                    {
                        await targetProjectDoc.SubmitJson0OpAsync(op => op.Remove(pd => pd.Texts, textIndex));
                    }

                    string bookId = Canon.BookNumberToId(bookNum);
                    if (result.Failures.Add(bookId))
                    {
                        // Only notify the book failure once per book
                        await draftHubContext.NotifyDraftApplyProgress(
                            sfProjectId,
                            new DraftApplyState
                            {
                                BookNum = bookNum,
                                ChapterNum = 0,
                                Status = DraftApplyStatus.Failed,
                                Message = $"You do not have permission to write to this book.",
                            }
                        );
                    }

                    continue;
                }

                // Ensure that the user has permission to write the chapter
                int chapterIndex = targetProjectDoc
                    .Data.Texts[textIndex]
                    .Chapters.FindIndex(c => c.Number == chapterDelta.Number);
                if (chapterIndex == -1)
                {
                    result.Failures.Add($"{Canon.BookNumberToId(bookNum)} {chapterDelta.Number}");
                    await draftHubContext.NotifyDraftApplyProgress(
                        sfProjectId,
                        new DraftApplyState
                        {
                            BookNum = bookNum,
                            ChapterNum = chapterDelta.Number,
                            Status = DraftApplyStatus.Failed,
                            Message = "You do not have permission to write to this chapter.",
                        }
                    );
                    continue;
                }

                // If a user does not have permission set at chapter level, use the book level permission
                bool canWriteChapter = targetProjectDoc
                    .Data.Texts[textIndex]
                    .Chapters[chapterIndex]
                    .Permissions.TryGetValue(curUserId, out string? chapterPermission)
                    ? chapterPermission == TextInfoPermission.Write
                    : canWriteBook;
                if (!canWriteChapter)
                {
                    // Remove the chapter from the project if we created it, and proceed to add the next chapter
                    if (
                        createdChapters.TryGetValue(bookNum, out List<int>? chapters)
                        && chapters.Contains(chapterDelta.Number)
                    )
                    {
                        await targetProjectDoc.SubmitJson0OpAsync(op =>
                            op.Remove(pd => pd.Texts[textIndex].Chapters, chapterIndex)
                        );
                    }

                    result.Failures.Add($"{Canon.BookNumberToId(bookNum)} {chapterDelta.Number}");
                    await draftHubContext.NotifyDraftApplyProgress(
                        sfProjectId,
                        new DraftApplyState
                        {
                            BookNum = bookNum,
                            ChapterNum = chapterDelta.Number,
                            Status = DraftApplyStatus.Failed,
                            Message = "You do not have permission to write to this chapter.",
                        }
                    );
                    continue;
                }

                // Create or update the chapter's text document
                string id = TextData.GetTextDocId(targetProjectDoc.Id, bookNum, chapterDelta.Number);
                TextData newTextData = new TextData(chapterDelta.Delta);
                IDocument<TextData> textDataDoc = connection.Get<TextData>(id);
                await textDataDoc.FetchAsync();
                if (textDataDoc.IsLoaded)
                {
                    // Update the existing text data document
                    Delta diffDelta = textDataDoc.Data.Diff(newTextData);
                    if (diffDelta.Ops.Count > 0)
                    {
                        await textDataDoc.SubmitOpAsync(diffDelta, new SubmitOptions { Source = OpSource.Draft });
                    }
                    await draftHubContext.NotifyDraftApplyProgress(
                        sfProjectId,
                        new DraftApplyState
                        {
                            BookNum = bookNum,
                            ChapterNum = chapterDelta.Number,
                            Status = DraftApplyStatus.Successful,
                            Message = $"Updated {Canon.BookNumberToId(bookNum)} {chapterDelta.Number}.",
                        }
                    );
                }
                else
                {
                    // Create a new text data document
                    await textDataDoc.CreateAsync(newTextData, OpSource.Draft);
                    await draftHubContext.NotifyDraftApplyProgress(
                        sfProjectId,
                        new DraftApplyState
                        {
                            BookNum = bookNum,
                            ChapterNum = chapterDelta.Number,
                            Status = DraftApplyStatus.Successful,
                            Message = $"Created {Canon.BookNumberToId(bookNum)} {chapterDelta.Number}.",
                        }
                    );
                }

                // A draft has been applied
                chaptersToNotify.Add((bookNum, chapterDelta.Number));
                result.Applied.Add($"{Canon.BookNumberToId(bookNum)} {chapterDelta.Number}");
                successful = true;
            }
        }
        catch (Exception e)
        {
            // Log the error and report to bugsnag
            string message =
                $"Apply pre-translation draft exception occurred for project {sfProjectId.Sanitize()} running in background job.";
            logger.LogError(e, message);
            exceptionHandler.ReportException(e);
            result.Log += $"{message}\n";
            result.Log += $"{e}\n";

            // Do not commit the transaction
            successful = false;
        }
        finally
        {
            if (successful)
            {
                await connection.CommitTransactionAsync();
            }
            else
            {
                connection.RollbackTransaction();
            }

            await draftHubContext.NotifyDraftApplyProgress(
                sfProjectId,
                GetFinalDraftApplyState(successful, result.Log)
            );

            // Notify any listening users for each chapter that was updated in the target project
            if (successful)
            {
                foreach ((int bookNum, int chapterNum) in chaptersToNotify)
                {
                    // Use the non-blocking hub context which does not have stateful reconnect enabled
                    await hubContext.NotifyDraftApplyProgress(
                        targetProjectId,
                        new DraftApplyState
                        {
                            BookNum = bookNum,
                            ChapterNum = chapterNum,
                            Status = DraftApplyStatus.Successful,
                        }
                    );
                }
            }

            result.ChangesSaved = successful;
        }

        return result;
    }

    public DraftApplyJobStatus GetApplyPreTranslationStatus(string curUserId, string jobId)
    {
        HangfireJobInfo<DraftApplyResult>? jobInfo = hangfireJobService.GetJobInfo<DraftApplyResult>(jobId);
        if (jobInfo?.MethodName != nameof(ApplyPreTranslationToProjectAsync) || jobInfo.Arguments.Count == 0)
        {
            throw new DataNotFoundException("The job does not exist.");
        }

        // Only allow the user who started the job to see its status
        if (jobInfo.Arguments[0] as string != curUserId)
        {
            throw new ForbiddenException();
        }

        if (jobInfo.State == BackgroundJobState.Succeeded)
        {
            // The job returns a result, even if it did not save any changes
            DraftApplyResult? result = jobInfo.Result;

            return new DraftApplyJobStatus
            {
                Finished = true,
                State = GetFinalDraftApplyState(result?.ChangesSaved ?? false, result?.Log),
                Applied = [.. result?.Applied ?? []],
                Failures = [.. result?.Failures ?? []],
            };
        }

        if (jobInfo.State is BackgroundJobState.Failed or BackgroundJobState.Deleted)
        {
            return new DraftApplyJobStatus { Finished = true, State = GetFinalDraftApplyState(false, null) };
        }

        // The job is enqueued, scheduled for retry, or running
        return new DraftApplyJobStatus { Finished = false };
    }

    /// <summary>
    /// Gets the final state notification sent to clients when a draft has finished being applied.
    /// </summary>
    private DraftApplyState GetFinalDraftApplyState(bool successful, string? log) =>
        new DraftApplyState
        {
            BookNum = 0,
            ChapterNum = 0,
            Status = successful ? DraftApplyStatus.Successful : DraftApplyStatus.Failed,
            Message = successful
                ? log
                : $"An error occurred applying your draft. Please email {siteOptions.Value.IssuesEmail} for help.",
        };

    public async Task BuildCompletedAsync(
        string sfProjectId,
        string buildId,
        JobState buildState,
        Uri websiteUrl,
        CancellationToken cancellationToken
    )
    {
        // Let the administrators and translators know that a draft result is available.
        // This is done first, so that any failure in sending the email does not prevent the users being notified.
        await machineProjectService.SetDraftResultForProjectUsersAsync(sfProjectId, buildState);

        try
        {
            string? draftGenerationRequestId = await GetDraftGenerationRequestIdForBuildAsync(sfProjectId, buildId);
            if (!string.IsNullOrEmpty(draftGenerationRequestId))
            {
                Activity.Current?.AddTag(MachineProjectService.DraftGenerationRequestIdKey, draftGenerationRequestId);
            }

            // Load the project from the realtime service
            await using IConnection conn = await realtimeService.ConnectAsync();
            IDocument<SFProject> projectDoc = await conn.FetchAsync<SFProject>(sfProjectId);
            if (projectDoc.IsLoaded)
            {
                // Notify the UI that a draft is in progress
                await projectDoc.SubmitJson0OpAsync(op =>
                {
                    op.Set(pd => pd.TranslateConfig.DraftConfig.DraftInProgress, false);
                    op.Set(pd => pd.TranslateConfig.DraftConfig.LastDraftSuccessful, buildState != JobState.Faulted);
                });
            }

            // Retrieve the build started from the event metric. We do this as there may be multiple builds started,
            // and this ensures that only builds that want to send an email will have one sent.
            var eventMetrics = await eventMetricService.GetEventMetricsAsync(
                sfProjectId,
                scopes: [EventScope.Drafting],
                eventTypes: [nameof(MachineProjectService.BuildProjectAsync)]
            );
            EventMetric? eventMetric = eventMetrics.Results.LastOrDefault(e => e.Result == buildId);
            if (eventMetric is not null && !string.IsNullOrWhiteSpace(eventMetric.UserId))
            {
                // Get the build config from the event metric, by converting BSON to JSON, and then to the object type
                BuildConfig? buildConfig = JsonConvert.DeserializeObject<BuildConfig>(
                    eventMetric.Payload["buildConfig"].ToJson()
                );

                // Send the email if requested
                if (buildConfig?.SendEmailOnBuildFinished == true)
                {
                    await machineProjectService.SendBuildCompletedEmailAsync(
                        eventMetric.UserId,
                        sfProjectId,
                        buildId,
                        buildState,
                        websiteUrl,
                        cancellationToken
                    );
                }
            }
            else
            {
                logger.LogInformation(
                    "The build event metric could not be retrieve for project {projectId} running in background job.",
                    sfProjectId.Sanitize()
                );
            }
        }
        catch (Exception e)
        {
            // Log the error and report to bugsnag
            logger.LogError(
                e,
                "Build exception occurred for project {projectId} running in background job.",
                sfProjectId.Sanitize()
            );
            exceptionHandler.ReportException(e);
        }
    }

    public async Task<string?> CancelPreTranslationBuildAsync(
        string curUserId,
        string sfProjectId,
        CancellationToken cancellationToken
    )
    {
        // Ensure that the user has permission
        await EnsureProjectPermissionAsync(curUserId, sfProjectId, isServalAdmin: false, cancellationToken);

        // If we have pre-translation job information
        if (
            (await projectSecrets.TryGetAsync(sfProjectId, cancellationToken)).TryResult(
                out SFProjectSecret? projectSecret
            )
            && (
                projectSecret.ServalData?.PreTranslationJobId is not null
                || projectSecret.ServalData?.PreTranslationQueuedAt is not null
            )
        )
        {
            // Cancel the Hangfire job
            if (projectSecret.ServalData?.PreTranslationJobId is not null)
            {
                backgroundJobClient.Delete(projectSecret.ServalData?.PreTranslationJobId);
            }

            // Clear the pre-translation queued status and job id
            await projectSecrets.UpdateAsync(
                sfProjectId,
                u =>
                {
                    u.Unset(p => p.ServalData!.PreTranslationJobId);
                    u.Unset(p => p.ServalData!.PreTranslationQueuedAt);
                },
                cancellationToken: cancellationToken
            );
        }

        // Load the project from the realtime service
        await using IConnection conn = await realtimeService.ConnectAsync(curUserId);
        IDocument<SFProject> projectDoc = await conn.FetchAsync<SFProject>(sfProjectId);
        if (projectDoc.IsLoaded)
        {
            // Notify the UI that the draft is no longer in progress
            await projectDoc.SubmitJson0OpAsync(op =>
                op.Set(pd => pd.TranslateConfig.DraftConfig.DraftInProgress, false)
            );
        }

        // Get the translation engine id
        string translationEngineId = GetTranslationEngineId(projectSecret);

        try
        {
            // Cancel the build on Serval
            TranslationBuild translationBuild = await translationEnginesClient.CancelBuildAsync(
                translationEngineId,
                cancellationToken
            );

            string buildId = translationBuild.Id;
            string? draftGenerationRequestId = await GetDraftGenerationRequestIdForBuildAsync(sfProjectId, buildId);
            if (!string.IsNullOrEmpty(draftGenerationRequestId))
            {
                Activity.Current?.AddTag(MachineProjectService.DraftGenerationRequestIdKey, draftGenerationRequestId);
            }

            // Return the build id so it can be logged
            return buildId;
        }
        catch (ServalApiException e) when (e.StatusCode == StatusCodes.Status404NotFound)
        {
            // We do not mind if a 404 exception comes from Serval - we can assume the job is now cancelled
        }
        catch (ServalApiException e)
        {
            ProcessServalApiException(e);
        }

        // No build was cancelled
        return null;
    }

    public async Task<ServalBuildDto?> GetBuildAsync(
        string curUserId,
        string sfProjectId,
        string buildId,
        long? minRevision,
        bool isServalAdmin,
        CancellationToken cancellationToken
    )
    {
        // Ensure that the user has permission
        await EnsureProjectPermissionAsync(curUserId, sfProjectId, isServalAdmin, cancellationToken);

        // Execute on Serval, if it is enabled
        string translationEngineId = await GetTranslationIdAsync(sfProjectId);
        try
        {
            TranslationBuild translationBuild = await translationEnginesClient.GetBuildAsync(
                translationEngineId,
                buildId,
                minRevision,
                cancellationToken
            );
            return await MapDtoAsync(sfProjectId, translationBuild);
        }
        catch (ServalApiException e)
        {
            ProcessServalApiException(e);
            return null;
        }
    }

    public async Task<TranslationBuild?> GetRawBuildAsync(
        string curUserId,
        string sfProjectId,
        string buildId,
        long? minRevision,
        bool isServalAdmin,
        CancellationToken cancellationToken
    )
    {
        // Ensure that the user has permission
        await EnsureProjectPermissionAsync(curUserId, sfProjectId, isServalAdmin, cancellationToken);

        TranslationBuild? translationBuild = null;

        // Execute on Serval, if it is enabled
        string translationEngineId = await GetTranslationIdAsync(sfProjectId);

        try
        {
            translationBuild = await translationEnginesClient.GetBuildAsync(
                translationEngineId,
                buildId,
                minRevision,
                cancellationToken
            );
        }
        catch (ServalApiException e)
        {
            ProcessServalApiException(e);
        }

        return translationBuild;
    }

    /// <summary>
    /// Gets the builds for the specified project.
    /// </summary>
    /// <param name="curUserId">The current user identifier.</param>
    /// <param name="sfProjectId">The Scripture Forge project identifier.</param>
    /// <param name="isServalAdmin">If <c>true</c>, the current user is a Serval Administrator.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The builds.</returns>
    /// <remarks>This function is virtual to allow mocking in unit tests.</remarks>
    public virtual async Task<IReadOnlyList<ServalBuildDto>> GetBuildsAsync(
        string curUserId,
        string sfProjectId,
        bool isServalAdmin,
        CancellationToken cancellationToken
    )
    {
        // Ensure that the user has permission
        await EnsureProjectPermissionAsync(curUserId, sfProjectId, isServalAdmin, cancellationToken);

        // Execute on Serval, if it is enabled
        string translationEngineId = await GetTranslationIdAsync(sfProjectId);

        // Get the builds from Serval
        IList<TranslationBuild> translationBuilds = [];
        try
        {
            translationBuilds = await translationEnginesClient.GetAllBuildsAsync(
                translationEngineId,
                cancellationToken
            );
        }
        catch (OperationCanceledException)
        {
            return [];
        }
        catch (ServalApiException e)
        {
            ProcessServalApiException(e);
        }

        // Get the event metrics for build configurations
        QueryResults<EventMetric> eventMetrics = await eventMetricService.GetEventMetricsAsync(
            sfProjectId,
            scopes: [EventScope.Drafting],
            eventTypes:
            [
                nameof(MachineProjectService.BuildProjectAsync),
                nameof(RetrievePreTranslationStatusAsync),
                nameof(StartPreTranslationBuildAsync),
            ]
        );

        // Map the builds to DTOs
        List<ServalBuildDto> builds =
        [
            .. translationBuilds.Select(translationBuild => MapDto(sfProjectId, translationBuild, eventMetrics)),
        ];

        // See if any builds are queued at our end
        ServalBuildDto? queuedState = await GetQueuedStateAsync(
            curUserId,
            sfProjectId,
            isServalAdmin,
            cancellationToken
        );
        if (queuedState is not null && queuedState.State != BuildStateFinishing)
        {
            // Find the most recent build request that was successfully requested
            EventMetric? eventMetric = eventMetrics.Results.FirstOrDefault(e =>
                e.EventType == nameof(StartPreTranslationBuildAsync) && e.Exception is null
            );
            if (eventMetric is not null)
            {
                queuedState = UpdateDto(queuedState, eventMetric);
            }

            builds.Add(queuedState);
        }

        return builds;
    }

    /// <summary>
    /// Retrieves build reports for Serval builds created after the specified time, including
    /// events-only records for SF draft generation events that don't match any known Serval build.
    /// </summary>
    /// <param name="curUserId">The current user identifier.</param>
    /// <param name="isServalAdmin">If <c>true</c>, the current user is a Serval Administrator.</param>
    /// <param name="beginning">(Optional) If specified, only builds created at or after this time are reported.</param>
    /// <param name="sfProjectId">(Optional) If specified, only builds and events for this project are reported.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async Task<IReadOnlyList<ServalBuildReportDto>> GetBuildsSinceAsync(
        string curUserId,
        bool isServalAdmin,
        DateTimeOffset? beginning,
        string? sfProjectId,
        CancellationToken cancellationToken
    )
    {
        if (!isServalAdmin)
        {
            throw new ForbiddenException();
        }

        IList<TranslationBuild> translationBuilds = [];
        try
        {
            if (sfProjectId is null)
            {
                translationBuilds = await translationBuildsClient.GetAllBuildsCreatedAfterAsync(
                    beginning,
                    cancellationToken
                );
            }
            else
            {
                translationBuilds = await GetProjectBuildsCreatedAfterAsync(sfProjectId, beginning, cancellationToken);
            }
        }
        catch (ServalApiException e)
        {
            ProcessServalApiException(e);
        }

        // Fetch projects and project secrets.
        Dictionary<string, (string sfProjectId, SFProject? sfProject)> engineToProject =
            await BuildEngineToProjectMapAsync(translationBuilds, cancellationToken);

        // Note that we do not trim the list of translation builds by removing builds that do not map to a pre-translation
        // engine that we have a record of. The reason for this is to surface something we may have missed.

        // Fetch draft generation events for the time range
        Dictionary<string, List<EventMetric>> eventsByProject = await FetchDraftEventsAsync(beginning, sfProjectId);

        // Build a map from SF project IDs to SFProject snapshots, for resolving project display names.
        // This is seeded from the engine-to-project map and extended as needed by BuildReport.
        Dictionary<string, SFProject?> projectSnapshots = engineToProject
            .Values.GroupBy(entry => entry.sfProjectId)
            .ToDictionary(group => group.Key, group => group.First().sfProject);

        // Build a list of project ids and build ids for the draft metric ids
        // for all projects with quality estimation configured.
        List<string> draftMetricIds = [];
        foreach (TranslationBuild translationBuild in translationBuilds)
        {
            if (
                engineToProject.TryGetValue(
                    translationBuild.Engine.Id,
                    out (string sfProjectId, SFProject? sfProject) project
                )
            )
            {
                draftMetricIds.Add($"{project.sfProjectId}:{translationBuild.Id}");
            }
        }

        // Get the draft metrics for the specified projects/builds
        List<DraftMetrics> draftMetricsForBuilds = [];
        if (draftMetricIds.Count > 0)
        {
            draftMetricsForBuilds = await draftMetrics
                .Query()
                .Where(dm => draftMetricIds.Contains(dm.Id))
                .ToListAsync(cancellationToken);
        }

        // Build reports from Serval builds
        HashSet<string> matchedRequestIds = [];
        List<ServalBuildReportDto> reports = [];
        foreach (TranslationBuild translationBuild in translationBuilds)
        {
            ServalBuildReportDto report = await BuildReportAsync(
                translationBuild,
                engineToProject,
                eventsByProject,
                projectSnapshots,
                draftMetricsForBuilds,
                cancellationToken
            );
            if (report.DraftGenerationRequestId != null)
            {
                matchedRequestIds.Add(report.DraftGenerationRequestId);
            }
            reports.Add(report);
        }

        // Build events-only reports for unmatched draft generation events. Note that it should be rare to have build
        // reports where we only have events and no Serval build. Importantly, they will be present in the set of
        // returned data, but they will not have as many details as build reports derived from Serval build information.
        Dictionary<string, List<EventMetric>> unmatchedEventsByProject = eventsByProject
            .ToDictionary(
                kvp => kvp.Key,
                kvp =>
                    kvp.Value.Where(e =>
                        {
                            string? requestId = GetRequestIdFromEvent(e);
                            return requestId == null || !matchedRequestIds.Contains(requestId);
                        })
                        .ToList()
            )
            .Where(kvp => kvp.Value.Count > 0)
            .ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
        List<ServalBuildReportDto> eventsOnlyReports = await BuildEventsOnlyReportsAsync(
            unmatchedEventsByProject,
            cancellationToken
        );
        reports.AddRange(eventsOnlyReports);

        return reports;
    }

    /// <summary>
    /// Gets the confidence values for the specified project and build.
    /// </summary>
    /// <param name="curUserId">The current user identifier.</param>
    /// <param name="sfProjectId">The Scripture Forge project identifier.</param>
    /// <param name="buildId">The build identifier.</param>
    /// <param name="isServalAdmin">If <c>true</c>, the current user is a Serval Administrator.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// The confidence values for the books and chapters, and the quality estimation configuration used,
    /// or <c>null</c> if the confidence data does not exist for the build.
    /// </returns>
    /// <exception cref="DataNotFoundException">The project does not exist.</exception>
    public async Task<BuildConfidences?> GetBuildConfidencesAsync(
        string curUserId,
        string sfProjectId,
        string buildId,
        bool isServalAdmin,
        CancellationToken cancellationToken
    )
    {
        // Ensure that the user has permission
        await EnsureProjectPermissionAsync(curUserId, sfProjectId, isServalAdmin, cancellationToken);

        // Retrieve the draft metrics, if they exist, or throw an error if they do not
        Attempt<DraftMetrics?> attempt = await draftMetrics.TryGetAsync(
            DraftMetrics.GetDocId(sfProjectId, buildId),
            cancellationToken
        );
        if (attempt.Success)
        {
            return MapBuildConfidences(attempt.Result);
        }

        return null;
    }

    /// <summary>
    /// Gets books that a user has write permission on at least one chapter of the book.
    /// </summary>
    /// <param name="project">The target project.</param>
    /// <param name="userId">The user applying the draft.</param>
    /// <param name="chapterDeltas">The draft chapters being applied, with their book numbers.</param>
    /// <returns>The book numbers the user can write to at least one chapter of.</returns>
    private static HashSet<int> GetWritableBooks(
        SFProject project,
        string userId,
        List<(ChapterDelta chapterDelta, int bookNum)> chapterDeltas
    ) =>
        [
            .. chapterDeltas
                .Select(cd => cd.bookNum)
                .Distinct()
                .Where(bookNum =>
                {
                    TextInfo? text = project.Texts.FirstOrDefault(t => t.BookNum == bookNum);
                    if (text is null)
                    {
                        return false;
                    }

                    if (
                        text.Permissions.TryGetValue(userId, out string? bookPermission)
                        && bookPermission == TextInfoPermission.Write
                    )
                    {
                        return true;
                    }

                    return chapterDeltas
                        .Where(cd => cd.bookNum == bookNum)
                        .Any(cd =>
                            text.Chapters.FirstOrDefault(c => c.Number == cd.chapterDelta.Number) is { } chapter
                            && chapter.Permissions.TryGetValue(userId, out string? chapterPermission)
                            && chapterPermission == TextInfoPermission.Write
                        );
                }),
        ];

    private static BuildConfidences? MapBuildConfidences(DraftMetrics? draftMetrics)
    {
        if (draftMetrics is null)
        {
            return null;
        }

        string[] id = draftMetrics.Id.Split(':');
        return new BuildConfidences
        {
            ProjectId = id[0],
            BuildId = id[1],
            BookConfidences = [.. draftMetrics.BookConfidences.OrderBy(c => c.BookNum)],
            ChapterConfidences = [.. draftMetrics.ChapterConfidences.OrderBy(c => c.BookNum).ThenBy(c => c.ChapterNum)],
            VerseConfidences =
            [
                .. draftMetrics
                    .VerseConfidences.OrderBy(c => c.BookNum)
                    .ThenBy(c => c.ChapterNum)
                    .ThenBy(v => v.VerseNum),
            ],
            LowestConfidence = draftMetrics.BookConfidences.OrderBy(b => b.Confidence).FirstOrDefault(),
        };
    }

    /// <summary>
    /// Builds a map from Serval pre-translation engine IDs to SF project info, for all engines referenced in the
    /// builds.
    /// </summary>
    private async Task<Dictionary<string, (string sfProjectId, SFProject? sfProject)>> BuildEngineToProjectMapAsync(
        IList<TranslationBuild> builds,
        CancellationToken cancellationToken
    )
    {
        HashSet<string> engineIds = [.. builds.Select(b => b.Engine.Id)];

        List<SFProjectSecret> secrets = await projectSecrets
            .Query()
            .Where(s => s.ServalData != null && engineIds.Contains(s.ServalData.PreTranslationEngineId ?? ""))
            .ToListAsync(cancellationToken);

        // Group by engine ID
        Dictionary<string, (string sfProjectId, SFProject? sfProject)> result = [];
        foreach (string engineId in engineIds)
        {
            List<SFProjectSecret> matchingSecrets =
            [
                .. secrets.Where(s => s.ServalData?.PreTranslationEngineId == engineId),
            ];

            if (matchingSecrets.Count > 1)
            {
                string sfProjectIds = string.Join(", ", matchingSecrets.Select(s => s.Id));
                logger.LogError(
                    $"{nameof(BuildEngineToProjectMapAsync)}: Multiple SF projects ({sfProjectIds}) unexpectedly share the same Serval translation engine identifier. Picking one of them."
                );
            }

            if (matchingSecrets.Count == 0)
            {
                continue;
            }

            string sfProjectId = matchingSecrets[0].Id;
            Attempt<SFProject> attempt = await realtimeService.TryGetSnapshotAsync<SFProject>(
                sfProjectId,
                cancellationToken
            );
            if (attempt.TryResult(out SFProject? project))
            {
                result[engineId] = (sfProjectId, project);
            }
            else
            {
                logger.LogError(
                    $"{nameof(BuildEngineToProjectMapAsync)}: An SF project secret for SF project id {sfProjectId} did not have a corresponding project snapshot. Ignoring."
                );
            }
        }

        return result;
    }

    /// <summary>
    /// Gets the Serval builds for a project's pre-translation engine that were created after the specified time.
    /// Returns an empty list if the project has no pre-translation engine, or Serval does not have the engine.
    /// </summary>
    private async Task<IList<TranslationBuild>> GetProjectBuildsCreatedAfterAsync(
        string sfProjectId,
        DateTimeOffset? beginning,
        CancellationToken cancellationToken
    )
    {
        string translationEngineId;
        try
        {
            translationEngineId = await GetTranslationIdAsync(sfProjectId);
        }
        catch (DataNotFoundException)
        {
            return [];
        }

        IList<TranslationBuild> builds;
        try
        {
            builds = await translationEnginesClient.GetAllBuildsAsync(translationEngineId, cancellationToken);
        }
        catch (ServalApiException e) when (e.StatusCode == StatusCodes.Status404NotFound)
        {
            // Serval does not have the engine, so there are no builds
            return [];
        }

        return [.. builds.Where(b => beginning is null || (b.DateCreated is not null && b.DateCreated >= beginning))];
    }

    /// <summary>
    /// Fetches draft generation events in the specified time range, for all projects
    /// or for a single project (<paramref name="projectId" />).
    /// Returns a dictionary keyed by SF project ID.
    /// </summary>
    private async Task<Dictionary<string, List<EventMetric>>> FetchDraftEventsAsync(
        DateTimeOffset? since,
        string? projectId = null
    )
    {
        QueryResults<EventMetric> events = await eventMetricService.GetEventMetricsAsync(
            projectId: projectId,
            scopes: [EventScope.Drafting],
            eventTypes:
            [
                nameof(MachineProjectService.BuildProjectAsync),
                nameof(StartPreTranslationBuildAsync),
                nameof(CancelPreTranslationBuildAsync),
                nameof(BuildCompletedAsync),
            ],
            fromDate: since?.UtcDateTime
        );

        // Group by SF project ID
        Dictionary<string, List<EventMetric>> result = [];
        if (events?.Results == null)
        {
            return result;
        }
        foreach (EventMetric eventMetric in events.Results)
        {
            string? sfProjectId = eventMetric.ProjectId;
            if (sfProjectId == null)
            {
                // Skip events with no project ID, as they cannot be meaningfully reported on
                logger.LogWarning(
                    $"{nameof(FetchDraftEventsAsync)}: Skipping event metric with null ProjectId (EventType: {eventMetric.EventType})."
                );
                continue;
            }
            if (!result.TryGetValue(sfProjectId, out List<EventMetric>? projectEvents))
            {
                projectEvents = [];
                result[sfProjectId] = projectEvents;
            }
            projectEvents.Add(eventMetric);
        }

        return result;
    }

    /// <summary>
    /// Builds a single ServalBuildReportDto from a Serval build and correlated SF data.
    /// </summary>
    private async Task<ServalBuildReportDto> BuildReportAsync(
        TranslationBuild translationBuild,
        Dictionary<string, (string sfProjectId, SFProject? sfProject)> engineToProject,
        Dictionary<string, List<EventMetric>> eventsByProject,
        Dictionary<string, SFProject?> projectSnapshots,
        List<DraftMetrics> draftMetricsForBuilds,
        CancellationToken cancellationToken
    )
    {
        ServalBuildDto buildDto = CreateDto(translationBuild);

        BuildReportProject? projectInfo = null;
        string? sfProjectId = null;
        if (engineToProject.TryGetValue(translationBuild.Engine.Id, out var projectEntry))
        {
            sfProjectId = projectEntry.sfProjectId;
            SFProject? sfProject = projectEntry.sfProject;
            projectInfo = new BuildReportProject
            {
                SFProjectId = sfProjectId,
                PTProjectId = sfProject?.ParatextId,
                ShortName = sfProject?.ShortName,
                Name = sfProject?.Name,
            };
        }

        // Find correlated events for this build
        List<EventMetric> projectEvents =
            sfProjectId != null && eventsByProject.TryGetValue(sfProjectId, out List<EventMetric>? events)
                ? events
                : [];

        string? draftGenerationRequestId = FindDraftGenerationRequestIdForBuild(projectEvents, translationBuild.Id);
        string? requesterUserId = FindRequesterUserId(projectEvents, translationBuild.Id);

        // Build the config from event metrics
        BuildReportConfig config = await BuildConfigFromEventsAsync(
            projectEvents,
            translationBuild.Id,
            projectSnapshots,
            cancellationToken
        );

        // Build the timeline
        BuildReportTimeline timeline = BuildTimeline(translationBuild, projectEvents, draftGenerationRequestId);

        // Identify problems
        List<BuildReportProblem> problems = ExtractProblems(translationBuild, projectEvents);

        // Get the draft metrics for the build
        DraftMetrics? buildDraftMetrics =
            sfProjectId != null
                ? draftMetricsForBuilds.SingleOrDefault(dm => dm.Id == $"{sfProjectId}:{buildDto.Id}")
                : null;

        return new ServalBuildReportDto
        {
            Build = buildDto,
            Project = projectInfo,
            Timeline = timeline,
            Config = config,
            Problems = problems,
            DraftGenerationRequestId = draftGenerationRequestId,
            RequesterSFUserId = requesterUserId,
            Status = ToDraftGenerationBuildStatus(translationBuild.State),
            BuildConfidences = MapBuildConfidences(buildDraftMetrics),
        };
    }

    /// <summary>
    /// Finds the BuildProjectAsync event metric that produced a specific Serval build.
    /// </summary>
    private static EventMetric? FindBuildProjectEvent(List<EventMetric> projectEvents, string servalBuildId)
    {
        return projectEvents.FirstOrDefault(e =>
            e.EventType == nameof(MachineProjectService.BuildProjectAsync) && e.Result?.ToString() == servalBuildId
        );
    }

    /// <summary>
    /// Finds the draft generation request ID for a specific Serval build by looking at BuildProjectAsync events.
    /// </summary>
    private static string? FindDraftGenerationRequestIdForBuild(List<EventMetric> projectEvents, string servalBuildId)
    {
        EventMetric? buildEvent = FindBuildProjectEvent(projectEvents, servalBuildId);
        return buildEvent != null ? GetRequestIdFromEvent(buildEvent) : null;
    }

    /// <summary>
    /// Finds the SF user ID that requested a specific Serval build.
    /// </summary>
    private static string? FindRequesterUserId(List<EventMetric> projectEvents, string servalBuildId)
    {
        EventMetric? buildEvent = FindBuildProjectEvent(projectEvents, servalBuildId);
        return buildEvent?.UserId;
    }

    /// <summary>
    /// Gathers problems for a build report from the Serval build state, message, warnings,
    /// and any SF event exceptions.
    /// </summary>
    private static List<BuildReportProblem> ExtractProblems(
        TranslationBuild translationBuild,
        List<EventMetric> projectEvents
    )
    {
        List<BuildReportProblem> problems = [];

        // SF (local) problems: exceptions from BuildProjectAsync events
        EventMetric? buildEvent = FindBuildProjectEvent(projectEvents, translationBuild.Id);
        if (!string.IsNullOrEmpty(buildEvent?.Exception))
        {
            problems.Add(
                new BuildReportProblem
                {
                    Source = BuildReportProblemSource.Local,
                    Severity = BuildReportProblemSeverity.Error,
                    Message = buildEvent.Exception,
                }
            );
        }

        // Serval problems: faulted build
        if (translationBuild.State == JobState.Faulted)
        {
            string faultedMessage = !string.IsNullOrEmpty(translationBuild.Message)
                ? $"Faulted: {translationBuild.Message}"
                : "Serval faulted the build for an unknown reason.";
            problems.Add(
                new BuildReportProblem
                {
                    Source = BuildReportProblemSource.Serval,
                    Severity = BuildReportProblemSeverity.Error,
                    Message = faultedMessage,
                }
            );
        }

        // Serval: Diagnostic messages for builds from Serval 1.20 and later
        if (translationBuild.ExecutionData?.Diagnostics is { Count: > 0 } diagnostics)
        {
            problems.AddRange(
                diagnostics.Select(d => new BuildReportProblem
                {
                    Source = BuildReportProblemSource.Serval,
                    Severity = (BuildReportProblemSeverity)d.Severity,
                    Message = d.Message,
                })
            );
        }
#pragma warning disable CS0612 // Type or member is obsolete
        else if (translationBuild.ExecutionData?.Warnings is { Count: > 0 } warnings)
#pragma warning restore CS0612 // Type or member is obsolete
        {
            // Serval problems: execution data warnings for builds earlier than Serval 1.20.
            // These are only to be added if no diagnostic messages are present.
            problems.AddRange(
                warnings.Select(w => new BuildReportProblem
                {
                    Source = BuildReportProblemSource.Serval,
                    Severity = BuildReportProblemSeverity.Warning,
                    Message = w,
                })
            );
        }

        return problems;
    }

    /// <summary>
    /// Builds the configuration section of a build report from the event metrics for a specific build.
    /// </summary>
    private async Task<BuildReportConfig> BuildConfigFromEventsAsync(
        List<EventMetric> projectEvents,
        string servalBuildId,
        Dictionary<string, SFProject?> projectSnapshots,
        CancellationToken cancellationToken
    )
    {
        EventMetric? buildProjectEvent = FindBuildProjectEvent(projectEvents, servalBuildId);

        if (
            buildProjectEvent?.Payload?.TryGetValue("buildConfig", out BsonValue? buildConfigBson) == true
            && buildConfigBson != null
            && JsonConvert.DeserializeObject<BuildConfig>(buildConfigBson.ToJson()) is { } buildConfig
        )
        {
            // Look up project snapshots for any referenced project IDs not already cached
            HashSet<string> referencedProjectIds =
            [
                .. buildConfig.TrainingScriptureRanges.Select(r => r.ProjectId),
                .. buildConfig.TranslationScriptureRanges.Select(r => r.ProjectId),
            ];
            foreach (string projectId in referencedProjectIds)
            {
                if (string.IsNullOrEmpty(projectId) || projectSnapshots.ContainsKey(projectId))
                {
                    continue;
                }
                Attempt<SFProject> attempt = await realtimeService.TryGetSnapshotAsync<SFProject>(
                    projectId,
                    cancellationToken
                );
                projectSnapshots[projectId] = attempt.TryResult(out SFProject? project) ? project : null;
            }

            return new BuildReportConfig
            {
                TrainingScriptureRanges =
                [
                    .. buildConfig.TrainingScriptureRanges.Select(range =>
                        EnrichScriptureRange(range, projectSnapshots)
                    ),
                ],
                TranslationScriptureRanges =
                [
                    .. buildConfig.TranslationScriptureRanges.Select(range =>
                        EnrichScriptureRange(range, projectSnapshots)
                    ),
                ],
                TrainingDataFileIds = [.. buildConfig.TrainingDataFiles],
            };
        }

        // Fall back to empty config when the event metric doesn't contain buildConfig
        return new BuildReportConfig();
    }

    /// <summary>
    /// Converts a <see cref="ProjectScriptureRange"/> to a <see cref="BuildReportProjectScriptureRange"/> by looking
    /// up the project's short name and display name from the provided snapshots.
    /// </summary>
    private static BuildReportProjectScriptureRange EnrichScriptureRange(
        ProjectScriptureRange range,
        Dictionary<string, SFProject?> projectSnapshots
    )
    {
        projectSnapshots.TryGetValue(range.ProjectId, out SFProject? project);
        return new BuildReportProjectScriptureRange
        {
            SFProjectId = range.ProjectId,
            ScriptureRange = range.ScriptureRange,
            ShortName = project?.ShortName,
            Name = project?.Name,
        };
    }

    /// <summary>
    /// Builds the timeline section of a build report from Serval timestamps and SF event metric timestamps.
    /// </summary>
    private static BuildReportTimeline BuildTimeline(
        TranslationBuild translationBuild,
        List<EventMetric> projectEvents,
        string? draftGenerationRequestId
    )
    {
        // Find SF event timestamps by correlating on draftGenerationRequestId or serval build ID
        DateTimeOffset? sfUserRequested = FindEventTime(
            projectEvents,
            nameof(StartPreTranslationBuildAsync),
            translationBuild.Id,
            draftGenerationRequestId
        );
        DateTimeOffset? sfBuildProjectSubmitted = FindEventTime(
            projectEvents,
            nameof(MachineProjectService.BuildProjectAsync),
            translationBuild.Id,
            draftGenerationRequestId
        );
        DateTimeOffset? sfUserCancelled = FindEventTime(
            projectEvents,
            "CancelPreTranslationBuildAsync",
            translationBuild.Id,
            draftGenerationRequestId
        );
        DateTimeOffset? sfAcknowledgedCompletion = FindEventTime(
            projectEvents,
            "BuildCompletedAsync",
            translationBuild.Id,
            draftGenerationRequestId
        );

        DateTimeOffset? servalCreated = translationBuild.DateCreated?.ToUniversalTime();
        DateTimeOffset? requestTime = sfUserRequested ?? servalCreated;

        return new BuildReportTimeline
        {
            ServalCreated = servalCreated,
            ServalStarted = translationBuild.DateStarted?.ToUniversalTime(),
            ServalCompleted = translationBuild.DateCompleted?.ToUniversalTime(),
            ServalFinished = translationBuild.DateFinished?.ToUniversalTime(),
            SFUserRequested = sfUserRequested,
            SFBuildProjectSubmitted = sfBuildProjectSubmitted,
            SFUserCancelled = sfUserCancelled,
            SFAcknowledgedCompletion = sfAcknowledgedCompletion,
            RequestTime = requestTime,
            Phases = NormalizePhaseTimestamps(translationBuild.Phases),
        };
    }

    /// <summary>
    /// Finds the earliest timestamp of a particular event type that correlates with a given build.
    /// </summary>
    private static DateTimeOffset? FindEventTime(
        List<EventMetric> events,
        string eventType,
        string servalBuildId,
        string? draftGenerationRequestId
    )
    {
        List<EventMetric> matching =
        [
            .. events.Where(e =>
            {
                if (e.EventType != eventType)
                    return false;

                bool matchesBuildId = e.Result?.ToString() == servalBuildId;
                if (matchesBuildId)
                {
                    return true;
                }
                bool matchesRequestId =
                    draftGenerationRequestId != null && GetRequestIdFromEvent(e) == draftGenerationRequestId;
                if (matchesRequestId)
                {
                    return true;
                }
                return false;
            }),
        ];

        if (matching.Count == 0)
        {
            return null;
        }

        DateTime earliest = matching.Min(e => e.TimeStamp);
        return new DateTimeOffset(earliest, TimeSpan.Zero).ToUniversalTime();
    }

    /// <summary>
    /// Ensure phase timestamps are in UTC.
    /// </summary>
    private static IList<Phase>? NormalizePhaseTimestamps(IList<Phase>? phases)
    {
        if (phases == null)
        {
            return null;
        }

        foreach (Phase phase in phases)
        {
            DateTimeOffset? started = phase.Started;
            if (started.HasValue)
            {
                phase.Started = started.Value.ToUniversalTime();
            }
        }

        return phases;
    }

    /// <summary>
    /// Builds events-only report entries for draft generation events that did not match any known Serval build.
    /// </summary>
    private async Task<List<ServalBuildReportDto>> BuildEventsOnlyReportsAsync(
        Dictionary<string, List<EventMetric>> eventsByProject,
        CancellationToken cancellationToken
    )
    {
        // Suppose that when gathering information about Serval builds, we have event metrics that refer to a draft
        // generation request, but that do not correspond to Serval build information reported by Serval. Use the
        // information in the SF events to create a draft generation build report.

        List<ServalBuildReportDto> reports = [];
        foreach ((string sfProjectId, List<EventMetric> events) in eventsByProject)
        {
            // Get the project so we can display the project name and short name in the report
            Attempt<SFProject> attempt = await realtimeService.TryGetSnapshotAsync<SFProject>(
                sfProjectId,
                cancellationToken
            );
            attempt.TryResult(out SFProject? sfProject);

            // Group events by their draft generation request ID
            var groupedByRequestId = events.GroupBy(e => GetRequestIdFromEvent(e)).ToList();

            foreach (var group in groupedByRequestId)
            {
                string? requestId = group.Key;
                List<EventMetric> groupEvents = [.. group];

                if (requestId != null)
                {
                    // The group of event metrics we are processing has a draft generation request ID.

                    bool hasBuildProject = groupEvents.Any(e =>
                        e.EventType == nameof(MachineProjectService.BuildProjectAsync)
                    );
                    DraftGenerationBuildStatus status = hasBuildProject
                        ? DraftGenerationBuildStatus.SubmittedToServal
                        : DraftGenerationBuildStatus.UserRequested;

                    EventMetric? startEvent = groupEvents.FirstOrDefault(e =>
                        e.EventType == nameof(StartPreTranslationBuildAsync)
                    );

                    DateTimeOffset? sfUserRequested =
                        startEvent != null
                            ? new DateTimeOffset(startEvent.TimeStamp, TimeSpan.Zero).ToUniversalTime()
                            : null;

                    // We could add more details to the report if we are finding that it is often occurring to have build requests that
                    // Serval is not reporting on, and it's useful to have those details.
                    reports.Add(
                        new ServalBuildReportDto
                        {
                            Build = null,
                            Project = new BuildReportProject
                            {
                                SFProjectId = sfProjectId,
                                PTProjectId = sfProject?.ParatextId,
                                ShortName = sfProject?.ShortName,
                                Name = sfProject?.Name,
                            },
                            Timeline = new BuildReportTimeline
                            {
                                SFUserRequested = sfUserRequested,
                                RequestTime = sfUserRequested,
                            },
                            Config = new BuildReportConfig(),
                            Problems =
                            [
                                new BuildReportProblem
                                {
                                    Source = BuildReportProblemSource.Local,
                                    Severity = BuildReportProblemSeverity.Error,
                                    Message = "No Serval build was reported for this draft generation request.",
                                },
                            ],
                            DraftGenerationRequestId = requestId,
                            RequesterSFUserId = startEvent?.UserId,
                            Status = status,
                        }
                    );
                }
                else
                {
                    // The group of event metrics we are processing has no draft generation request ID, which was the
                    // norm before 2026. For such older events that have no request ID at all, we will just create
                    // individual reports for StartPreTranslationBuildAsync events. We can look into adding more details
                    // here in the future if that would be helpful.

                    foreach (
                        EventMetric startEvent in groupEvents.Where(e =>
                            e.EventType == nameof(StartPreTranslationBuildAsync)
                        )
                    )
                    {
                        DateTimeOffset sfUserRequested = new DateTimeOffset(
                            startEvent.TimeStamp,
                            TimeSpan.Zero
                        ).ToUniversalTime();
                        reports.Add(
                            new ServalBuildReportDto
                            {
                                Build = null,
                                Project = new BuildReportProject
                                {
                                    SFProjectId = sfProjectId,
                                    PTProjectId = sfProject?.ParatextId,
                                    ShortName = sfProject?.ShortName,
                                    Name = sfProject?.Name,
                                },
                                Timeline = new BuildReportTimeline
                                {
                                    SFUserRequested = sfUserRequested,
                                    RequestTime = sfUserRequested,
                                },
                                Config = new BuildReportConfig(),
                                Problems =
                                [
                                    new BuildReportProblem
                                    {
                                        Source = BuildReportProblemSource.Local,
                                        Severity = BuildReportProblemSeverity.Error,
                                        Message = "No Serval build was reported for this draft generation request.",
                                    },
                                ],
                                RequesterSFUserId = startEvent.UserId,
                                Status = DraftGenerationBuildStatus.UserRequested,
                            }
                        );
                    }
                }
            }
        }

        return reports;
    }

    /// <summary>
    /// Gets the draft generation request ID from an event's tags, if present.
    /// </summary>
    private static string? GetRequestIdFromEvent(EventMetric eventMetric)
    {
        if (
            eventMetric.Tags?.TryGetValue(MachineProjectService.DraftGenerationRequestIdKey, out BsonValue? requestId)
            == true
        )
        {
            return requestId?.AsString;
        }
        return null;
    }

    /// <summary>
    /// Converts a Serval <see cref="JobState"/> to the corresponding <see cref="DraftGenerationBuildStatus"/>.
    /// </summary>
    private static DraftGenerationBuildStatus ToDraftGenerationBuildStatus(JobState jobState) =>
        jobState switch
        {
            JobState.Pending => DraftGenerationBuildStatus.Pending,
            JobState.Active => DraftGenerationBuildStatus.Active,
            JobState.Completed => DraftGenerationBuildStatus.Completed,
            JobState.Faulted => DraftGenerationBuildStatus.Faulted,
            JobState.Canceled => DraftGenerationBuildStatus.Canceled,
            _ => throw new ArgumentOutOfRangeException(nameof(jobState), jobState, "Unknown Serval job state."),
        };

    public async Task<ServalBuildDto?> GetLastCompletedPreTranslationBuildAsync(
        string curUserId,
        string sfProjectId,
        bool isServalAdmin,
        CancellationToken cancellationToken
    )
    {
        // Ensure that the user has permission
        await EnsureProjectPermissionAsync(curUserId, sfProjectId, isServalAdmin, cancellationToken);

        // Get the translation engine
        string translationEngineId = await GetTranslationIdAsync(sfProjectId);

        try
        {
            // Get the last completed build
            IList<TranslationBuild> translationBuilds = await translationEnginesClient.GetAllBuildsAsync(
                translationEngineId,
                cancellationToken
            );
            TranslationBuild? lastCompletedTranslationBuild = translationBuilds
                .Where(b => b.State == JobState.Completed)
                .MaxBy(b => b.DateFinished);
            if (lastCompletedTranslationBuild is not null)
            {
                return await MapDtoAsync(sfProjectId, lastCompletedTranslationBuild);
            }
        }
        catch (ServalApiException e)
        {
            ProcessServalApiException(e);
        }

        // No completed build found
        return null;
    }

    /// <summary>
    /// Gets the last pre-translation build (NMT) for the specified project regardless of its final state.
    /// </summary>
    /// <param name="curUserId">The current user identifier.</param>
    /// <param name="sfProjectId">The Scripture Forge project identifier.</param>
    /// <param name="isServalAdmin">If <c>true</c>, the current user is a Serval Administrator.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The last pre-translation <see cref="ServalBuildDto"/>, or <c>null</c> if none exist.</returns>
    /// <remarks>
    /// This differs from <see cref="GetLastCompletedPreTranslationBuildAsync"/> in that it does not restrict
    /// the result to only completed builds; queued, running, faulted, or canceled builds may be returned if
    /// they are the most recent. This method intentionally performs no chapter HasDraft verification or
    /// background job enqueueing – it is a simple convenience accessor.
    /// </remarks>
    public async Task<ServalBuildDto?> GetLastPreTranslationBuildAsync(
        string curUserId,
        string sfProjectId,
        bool isServalAdmin,
        CancellationToken cancellationToken
    )
    {
        // Ensure that the user has permission
        await EnsureProjectPermissionAsync(curUserId, sfProjectId, isServalAdmin, cancellationToken);

        // Get the translation engine id for pre-translation builds
        string translationEngineId = await GetTranslationIdAsync(sfProjectId);

        try
        {
            // Retrieve all builds and select the most recent by DateFinished if present, otherwise by ObjectId creation time
            IList<TranslationBuild> builds = await translationEnginesClient.GetAllBuildsAsync(
                translationEngineId,
                cancellationToken
            );

            static DateTimeOffset GetSortTimestamp(TranslationBuild b)
            {
                if (b.DateFinished.HasValue)
                {
                    return b.DateFinished.Value;
                }
                // Fallback to the MongoDB ObjectId creation time (assumed UTC)
                if (ObjectId.TryParse(b.Id, out ObjectId oid))
                {
                    return new DateTimeOffset(oid.CreationTime, TimeSpan.Zero);
                }
                return DateTimeOffset.MinValue;
            }

            TranslationBuild? lastBuild = builds.OrderByDescending(GetSortTimestamp).FirstOrDefault();

            if (lastBuild is not null)
            {
                return await MapDtoAsync(sfProjectId, lastBuild);
            }
        }
        catch (ServalApiException e)
        {
            ProcessServalApiException(e);
        }

        return null;
    }

    public async Task<ServalBuildDto?> GetCurrentBuildAsync(
        string curUserId,
        string sfProjectId,
        long? minRevision,
        bool isServalAdmin,
        CancellationToken cancellationToken
    )
    {
        ServalBuildDto? buildDto = null;

        // Ensure that the user has permission
        SFProject project = await EnsureProjectPermissionAsync(
            curUserId,
            sfProjectId,
            isServalAdmin,
            cancellationToken
        );

        // Otherwise execute on Serval, if it is enabled
        string translationEngineId = await GetTranslationIdAsync(sfProjectId);

        try
        {
            TranslationBuild translationBuild;
            try
            {
                translationBuild = await translationEnginesClient.GetCurrentBuildAsync(
                    translationEngineId,
                    minRevision,
                    cancellationToken
                );
            }
            catch (TaskCanceledException)
            {
                return null;
            }
            catch (ServalApiException e) when (e.StatusCode == StatusCodes.Status204NoContent)
            {
                // This is the expected result if there is no current build.
                // If there is no pre-translation build, just get the latest one.
                translationBuild =
                    (await translationEnginesClient.GetAllBuildsAsync(translationEngineId, cancellationToken)).MaxBy(
                        b => b.DateFinished
                    ) ?? throw new DataNotFoundException("Entity Deleted");
            }

            // Notify any SignalR clients subscribed to the project of the current build's state
            string buildId = translationBuild.Id;
            string buildState = translationBuild.State.ToString();
            await hubContext.NotifyBuildProgress(
                sfProjectId,
                new ServalBuildState { BuildId = buildId, State = buildState }
            );

            buildDto = CreateDto(translationBuild);
            buildDto = UpdateDto(buildDto, project.TranslateConfig.DraftConfig);
            buildDto = UpdateDto(buildDto, sfProjectId);
        }
        catch (ServalApiException e)
        {
            ProcessServalApiException(e);
        }

        return buildDto;
    }

    public async Task<TranslationEngine?> GetRawEngineAsync(
        string curUserId,
        string sfProjectId,
        bool isServalAdmin,
        CancellationToken cancellationToken
    )
    {
        // Ensure that the user has permission
        await EnsureProjectPermissionAsync(curUserId, sfProjectId, isServalAdmin, cancellationToken);

        TranslationEngine? translationEngine = null;

        // Execute on Serval, if it is enabled
        string translationEngineId = await GetTranslationIdAsync(sfProjectId);

        try
        {
            translationEngine = await translationEnginesClient.GetAsync(translationEngineId, cancellationToken);
        }
        catch (ServalApiException e)
        {
            ProcessServalApiException(e);
        }

        return translationEngine;
    }

    public async Task<Dictionary<string, Snapshot<TextData>>> GetPreTranslationDeltaAsync(
        string curUserId,
        string sfProjectId,
        int bookNum,
        int chapterNum,
        bool isServalAdmin,
        DateTime timestamp,
        DraftUsfmConfig? draftUsfmConfig,
        CancellationToken cancellationToken
    )
    {
        // Get the USJ document
        IUsj usj = await GetPreTranslationUsjAsync(
            curUserId,
            sfProjectId,
            bookNum,
            chapterNum,
            isServalAdmin,
            timestamp,
            draftUsfmConfig,
            cancellationToken
        );

        // Then convert it to USX
        XDocument usxDoc = UsjToUsx.UsjToUsxXDocument(usj);
        var chapterDeltas = deltaUsxMapper.ToChapterDeltas(usxDoc).ToArray();
        Dictionary<string, Snapshot<TextData>> snapshots = chapterDeltas.ToDictionary(
            chapter => chapter.Number.ToString(),
            chapter => new Snapshot<TextData>
            {
                Id = TextData.GetTextDocId(sfProjectId, bookNum, chapter.Number),
                Version = 0,
                Data = new TextData(chapter.Delta),
            }
        );

        return snapshots;
    }

    /// <summary>
    /// Retrieves the state of a build before the build is started on Serval.
    /// </summary>
    /// <param name="curUserId">The current user identifier.</param>
    /// <param name="sfProjectId">The Scripture Forge project identifier.</param>
    /// <param name="isServalAdmin">If <c>true</c>, the user is a Serval administrator.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// A <see cref="ServalBuildDto"/> if the build is being uploaded to Serval; otherwise, <c>null</c>.
    /// </returns>
    public async Task<ServalBuildDto?> GetQueuedStateAsync(
        string curUserId,
        string sfProjectId,
        bool isServalAdmin,
        CancellationToken cancellationToken
    )
    {
        ServalBuildDto? buildDto = null;

        // Ensure that the user has permission
        SFProject project = await EnsureProjectPermissionAsync(
            curUserId,
            sfProjectId,
            isServalAdmin,
            cancellationToken
        );

        // If there is a job queued, return a build dto with a status showing it is queued
        if (
            (await projectSecrets.TryGetAsync(sfProjectId, cancellationToken)).TryResult(
                out SFProjectSecret? projectSecret
            ) && projectSecret.ServalData is not null
        )
        {
            // Get the values to use depending on whether this is a pre-translation job or not
            string engineId = projectSecret.ServalData.PreTranslationEngineId ?? string.Empty;
            string? errorMessage = projectSecret.ServalData.PreTranslationErrorMessage;
            DateTime? queuedAt = projectSecret.ServalData.PreTranslationQueuedAt;

            // If we have an error message, report that to the user
            if (!string.IsNullOrWhiteSpace(errorMessage))
            {
                buildDto = new ServalBuildDto
                {
                    State = BuildStateFaulted,
                    Message = errorMessage,
                    AdditionalInfo = new ServalBuildAdditionalInfo { TranslationEngineId = engineId },
                };
            }
            else
            {
                // If the pre-translations are being retrieved, and no build is queued,
                // display that as a build state to the user. We don't show this if a build is queued,
                // as we will want that build's state to be displayed.
                if (queuedAt is null && projectSecret.ServalData.PreTranslationsRetrieved == false)
                {
                    buildDto = new ServalBuildDto
                    {
                        State = BuildStateFinishing,
                        Message = "The draft books are being retrieved.",
                        AdditionalInfo = new ServalBuildAdditionalInfo { TranslationEngineId = engineId },
                    };
                }
                else if (queuedAt is null)
                {
                    // If we do not have build queued, do not return a build dto
                    return null;
                }
                else if (queuedAt <= DateTime.UtcNow - QueuedBuildStaleThreshold)
                {
                    // If the build was queued longer ago than the stale threshold, it will have failed to upload
                    buildDto = new ServalBuildDto
                    {
                        State = BuildStateFaulted,
                        Message = "The build failed to upload to the server.",
                        AdditionalInfo = new ServalBuildAdditionalInfo { TranslationEngineId = engineId },
                    };
                }
                else
                {
                    // The build is queued and uploading is occurring in the background
                    buildDto = new ServalBuildDto
                    {
                        State = BuildStateQueued,
                        Message = "The build is being uploaded to the server.",
                        AdditionalInfo = new ServalBuildAdditionalInfo { TranslationEngineId = engineId },
                    };
                }
            }

            // Make sure the DTO conforms to the machine-api V2 URLs
            buildDto = UpdateDto(buildDto, project.TranslateConfig.DraftConfig);
            buildDto = UpdateDto(buildDto, sfProjectId);
        }

        return buildDto;
    }

    /// <summary>
    /// Gets the pre-translation draft revisions present for the specified book and chapter.
    /// </summary>
    /// <param name="curUserId">The current user identifier.</param>
    /// <param name="sfProjectId">The Scripture Forge project identifier.</param>
    /// <param name="bookNum">The book number.</param>
    /// <param name="chapterNum">The chapter number.</param>
    /// <param name="isServalAdmin">If <c>true</c>, the user is a serval administrator.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The document revisions.</returns>
    /// <exception cref="DataNotFoundException">The project does not exist.</exception>
    /// <exception cref="ForbiddenException">
    /// The user does not have permission to access the Serval/Machine API.
    /// </exception>
    public async Task<IReadOnlyList<DocumentRevision>> GetPreTranslationRevisionsAsync(
        string curUserId,
        string sfProjectId,
        int bookNum,
        int chapterNum,
        bool isServalAdmin,
        CancellationToken cancellationToken
    )
    {
        // Ensure that the user has permission
        SFProject project = await EnsureProjectPermissionAsync(
            curUserId,
            sfProjectId,
            isServalAdmin,
            cancellationToken
        );

        IReadOnlyList<ServalBuildDto> builds = await GetBuildsAsync(
            curUserId,
            sfProjectId,
            isServalAdmin,
            cancellationToken
        );
        builds = await FilterBuildsByBookAndChapterAsync(project, builds, bookNum, chapterNum, cancellationToken);

        // Set up the list of revisions to be returned
        List<DocumentRevision> revisions =
        [
            .. builds
                .Where(b => b.AdditionalInfo?.DateFinished is not null)
                .Select(build => new DocumentRevision
                {
                    Source = OpSource.Draft,
                    Timestamp = build.AdditionalInfo?.DateFinished?.UtcDateTime ?? DateTime.UtcNow,
                }),
        ];

        // Display the revisions in descending order to match the history API endpoint
        revisions.Reverse();
        return revisions;
    }

    /// <summary>
    /// Gets the draft USFM for every book drafted by the specified build.
    /// </summary>
    /// <param name="curUserId">The current user identifier.</param>
    /// <param name="sfProjectId">The Scripture Forge project identifier.</param>
    /// <param name="buildId">The Serval build identifier.</param>
    /// <param name="draftUsfmConfig">(Optional) A custom draft USFM configuration.</param>
    /// <param name="isServalAdmin">If <c>true</c>, the current user is a Serval Administrator.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The USFM for each book the build drafted.</returns>
    /// <exception cref="DataNotFoundException">
    /// The project or build does not exist, the build is not complete, or the build has no drafted content.
    /// </exception>
    /// <exception cref="ForbiddenException">
    /// The user does not have permission to access the Serval/Machine API.
    /// </exception>
    public async Task<DraftUsfmDto> GetBuildDraftUsfmAsync(
        string curUserId,
        string sfProjectId,
        string buildId,
        DraftUsfmConfig? draftUsfmConfig,
        bool isServalAdmin,
        CancellationToken cancellationToken
    )
    {
        // Ensure that the user has permission
        SFProject project = await EnsureProjectPermissionAsync(
            curUserId,
            sfProjectId,
            isServalAdmin,
            cancellationToken
        );

        // If the user is a serval admin, get the highest ranked user on the project
        string userId = isServalAdmin ? GetHighestRankedUserId(project) : curUserId;

        // Retrieve the user secret
        Attempt<UserSecret?> attempt = await userSecrets.TryGetAsync(userId, cancellationToken);
        if (!attempt.TryResult(out UserSecret? userSecret))
        {
            throw new DataNotFoundException("The user does not exist.");
        }

        // Locate the build
        IReadOnlyList<ServalBuildDto> builds = await GetBuildsAsync(
            curUserId,
            sfProjectId,
            isServalAdmin,
            cancellationToken
        );
        ServalBuildDto? build =
            builds.FirstOrDefault(b => b.AdditionalInfo?.BuildId == buildId)
            ?? throw new DataNotFoundException("The build does not exist.");
        if (build.State != BuildStateCompleted)
        {
            throw new DataNotFoundException("The build is not complete.");
        }

        // The build's drafts are the latest chapter snapshots before the next build for the engine was requested
        DateTime snapshotCutoff = GetSnapshotCutoff(builds, build);

        // Serval only retains the pre-translations for the latest completed build
        bool isLatestCompletedBuild = IsLatestCompletedBuild(builds, buildId);

        // A custom format is applied by Serval, so is only available for the latest completed build
        if (draftUsfmConfig is not null && !isLatestCompletedBuild)
        {
            throw new DataNotFoundException("A custom USFM format is only available for the latest completed build.");
        }

        // Get the draft project versification
        ScrVers versification =
            paratextService.GetParatextSettings(userSecret, project.ParatextId)?.Versification
            ?? VerseRef.defaultVersification;

        // Determine which chapters of which books the build drafted.
        // An empty chapter set means every chapter of the book.
        Dictionary<string, SortedSet<int>> draftedBooks = GetDraftedChaptersForBuild(build, versification);

        // Get the chapters of each book with a saved draft document. The saved drafts resolve book terms without
        // chapter detail, and are the authority rather than the project texts, as books can be removed from the
        // project or drafted without being added to it.
        Dictionary<string, SortedSet<int>> savedDraftChapters = GetSavedDraftChapters(sfProjectId);

        // Legacy builds with no resolvable ranges: serve every saved draft document at this build's snapshot cutoff
        if (draftedBooks.Count == 0)
        {
            draftedBooks = savedDraftChapters;
        }

        DraftUsfmConfig config =
            draftUsfmConfig ?? project.TranslateConfig.DraftConfig.UsfmConfig ?? new DraftUsfmConfig();

        // Connect to the realtime server
        await using IConnection connection = await realtimeService.ConnectAsync(userId);

        List<DraftUsfmBookDto> books = [];
        foreach (
            (string bookId, SortedSet<int> draftedChapters) in draftedBooks.OrderBy(kvp =>
                Array.IndexOf(Canon.AllBookIds, kvp.Key)
            )
        )
        {
            int bookNum = Canon.BookIdToNumber(bookId);
            savedDraftChapters.TryGetValue(bookId, out SortedSet<int>? savedChapters);

            // A book term without chapter detail means every drafted chapter of the book, which the saved draft
            // documents record. If no drafts were saved, the chapters cannot be known until the USFM is retrieved
            // from Serval below, which a null chapter list records.
            IEnumerable<int>? chapters = draftedChapters.Count > 0 ? draftedChapters : savedChapters;
            List<int>? chaptersToInclude = chapters is null ? null : [.. chapters];

            // Only chapters with a saved draft document can have a snapshot, so do not fetch the others
            List<int> chaptersToAssemble =
                chaptersToInclude is null || savedChapters is null
                    ? []
                    : [.. chaptersToInclude.Where(savedChapters.Contains)];

            // Assemble the book from the draft chapter snapshots at this build's cutoff,
            // unless a custom format was requested, which only Serval can apply
            string usfm = string.Empty;
            List<int> includedChapters = [];
            if (draftUsfmConfig is null && chaptersToAssemble.Count > 0)
            {
                (includedChapters, usfm) = await AssembleDraftBookUsfmAsync(
                    connection,
                    userSecret,
                    project,
                    bookNum,
                    chaptersToAssemble,
                    snapshotCutoff
                );
            }

            if (includedChapters.Count == 0)
            {
                // The draft was never written to Scripture Forge, or a custom format was requested,
                // so retrieve it from Serval. Serval only retains the latest completed build's pre-translations,
                // so for older builds the book is omitted.
                if (!isLatestCompletedBuild)
                {
                    continue;
                }

                try
                {
                    usfm = await preTranslationService.GetPreTranslationUsfmAsync(
                        sfProjectId,
                        bookNum,
                        chapterNum: 0,
                        config,
                        cancellationToken
                    );
                }
                catch (ServalApiException e)
                    when (e.StatusCode is StatusCodes.Status204NoContent or StatusCodes.Status404NotFound)
                {
                    // The pre-translations for this book are no longer on Serval, so omit the book
                    continue;
                }
                catch (ServalApiException e)
                {
                    ProcessServalApiException(e);
                    throw;
                }

                if (chaptersToInclude is null)
                {
                    // Report the chapters actually present in the USFM Serval returned
                    includedChapters =
                    [
                        .. UsfmChapterRegex()
                            .Matches(usfm)
                            .Select(m => int.Parse(m.Groups[1].Value))
                            .Distinct()
                            .Order(),
                    ];
                    if (includedChapters.Count == 0)
                    {
                        continue;
                    }
                }
                else
                {
                    includedChapters = chaptersToInclude;
                }
            }

            if (string.IsNullOrWhiteSpace(usfm))
            {
                continue;
            }

            // USFM files must start with an \id marker; it is missing when the draft excludes chapter 1
            if (!usfm.TrimStart().StartsWith(@"\id ", StringComparison.Ordinal))
            {
                usfm = $"\\id {bookId} - {project.Name}\n{usfm}";
            }

            books.Add(
                new DraftUsfmBookDto
                {
                    BookId = bookId,
                    Chapters = includedChapters,
                    Usfm = usfm,
                }
            );
        }

        if (books.Count == 0)
        {
            throw new DataNotFoundException("No draft content is available for the build.");
        }

        return new DraftUsfmDto { BuildId = buildId, Books = books };
    }

    /// <summary>
    /// Gets the timestamp that separates the specified build's drafts from the next build's drafts.
    /// </summary>
    /// <param name="builds">Every build for the project's translation engine.</param>
    /// <param name="build">The build to get the cutoff for.</param>
    /// <returns>
    /// The date the following build was requested, or the current date and time if none followed it.
    /// </returns>
    /// <remarks>
    /// A build's drafts are the latest chapter snapshots written before the next build was requested.
    /// </remarks>
    private static DateTime GetSnapshotCutoff(IEnumerable<ServalBuildDto> builds, ServalBuildDto build) =>
        builds
            .Where(b =>
                build.AdditionalInfo?.DateRequested is not null
                && b.AdditionalInfo?.DateRequested > build.AdditionalInfo.DateRequested
            )
            .Min(b => b.AdditionalInfo?.DateRequested)
            ?.UtcDateTime
        ?? DateTime.UtcNow;

    /// <summary>
    /// Determines whether the specified build is the most recently requested completed build.
    /// </summary>
    /// <param name="builds">Every build for the project's translation engine.</param>
    /// <param name="buildId">The Serval build identifier.</param>
    /// <returns><c>true</c> if this is the latest completed build; otherwise, <c>false</c>.</returns>
    /// <remarks>Serval only retains the pre-translations for the latest completed build.</remarks>
    private static bool IsLatestCompletedBuild(IEnumerable<ServalBuildDto> builds, string buildId) =>
        builds
            .Where(b => b.State == BuildStateCompleted)
            .OrderBy(b => b.AdditionalInfo?.DateRequested)
            .LastOrDefault()
            ?.AdditionalInfo?.BuildId == buildId;

    /// <summary>
    /// Gets the chapters of each book that the specified build drafted.
    /// </summary>
    /// <param name="build">The build.</param>
    /// <param name="versification">The draft project versification.</param>
    /// <returns>
    /// A dictionary of book identifier to the drafted chapters. An empty chapter set means every chapter of the
    /// book, and an empty dictionary means the build recorded no scripture range that could be parsed.
    /// </returns>
    private static Dictionary<string, SortedSet<int>> GetDraftedChaptersForBuild(
        ServalBuildDto build,
        ScrVers versification
    )
    {
        ScriptureRangeParser scriptureRangeParser = new ScriptureRangeParser(versification);
        Dictionary<string, SortedSet<int>> draftedBooks = [];
        foreach (ProjectScriptureRange range in build.AdditionalInfo?.TranslationScriptureRanges ?? [])
        {
            try
            {
                ParseScriptureRange(range.ScriptureRange, scriptureRangeParser, ref draftedBooks);
            }
            catch (ArgumentException)
            {
                // Ignore a stored scripture range that cannot be parsed - the caller's fallback handles the build
            }
        }

        return draftedBooks;
    }

    /// <summary>
    /// Gets the chapters of each book in the project that have a saved draft text document.
    /// </summary>
    /// <param name="sfProjectId">The Scripture Forge project identifier.</param>
    /// <returns>A dictionary of book identifier to the chapters with a saved draft.</returns>
    private Dictionary<string, SortedSet<int>> GetSavedDraftChapters(string sfProjectId)
    {
        string docIdPrefix = $"{sfProjectId}:";
        string docIdSuffix = $":{TextDocument.Draft}";
        List<string> draftDocIds =
        [
            .. realtimeService
                .QuerySnapshots<TextDocument>()
                .Where(t => t.Id.StartsWith(docIdPrefix) && t.Id.EndsWith(docIdSuffix))
                .Select(t => t.Id),
        ];

        Dictionary<string, SortedSet<int>> savedDraftChapters = [];
        foreach (string docId in draftDocIds)
        {
            if (TextDocument.TryParseDocId(docId, out _, out string? bookId, out int chapter, out _))
            {
                if (!savedDraftChapters.TryGetValue(bookId, out SortedSet<int>? chapters))
                {
                    chapters = [];
                    savedDraftChapters[bookId] = chapters;
                }

                chapters.Add(chapter);
            }
        }

        return savedDraftChapters;
    }

    /// <summary>
    /// Assembles a book of draft USFM from the saved draft chapter snapshots at the specified cutoff.
    /// </summary>
    /// <param name="connection">The realtime server connection.</param>
    /// <param name="userSecret">The user secret of the user to convert the USFM as.</param>
    /// <param name="project">The Scripture Forge project.</param>
    /// <param name="bookNum">The book number.</param>
    /// <param name="chapters">
    /// The chapters with saved draft documents to assemble, in the order they will appear in the USFM.
    /// </param>
    /// <param name="snapshotCutoff">The timestamp to retrieve each chapter snapshot at.</param>
    /// <returns>
    /// The chapters that had a snapshot at the cutoff, and the assembled USFM.
    /// Both are empty if no chapter had a snapshot.
    /// </returns>
    private async Task<(List<int> IncludedChapters, string Usfm)> AssembleDraftBookUsfmAsync(
        IConnection connection,
        UserSecret userSecret,
        SFProject project,
        int bookNum,
        List<int> chapters,
        DateTime snapshotCutoff
    )
    {
        string[] docIds =
        [
            .. chapters.Select(chapter => TextDocument.GetDocId(project.Id, bookNum, chapter, TextDocument.Draft)),
        ];
        Snapshot<TextDocument>[] snapshots = await connection.FetchSnapshotsAsync<TextDocument>(docIds, snapshotCutoff);
        Dictionary<string, Snapshot<TextDocument>> snapshotsByDocId = snapshots
            .Where(s => s.Id is not null)
            .ToDictionary(s => s.Id);

        List<object> content = [];
        List<int> includedChapters = [];
        for (int i = 0; i < chapters.Count; i++)
        {
            if (
                snapshotsByDocId.TryGetValue(docIds[i], out Snapshot<TextDocument>? snapshot)
                && snapshot.Data?.Content is { } chapterContent
            )
            {
                content.AddRange(chapterContent);
                includedChapters.Add(chapters[i]);
            }
        }

        if (includedChapters.Count == 0)
        {
            return ([], string.Empty);
        }

        IUsj usj = new Usj
        {
            Type = Usj.UsjType,
            Version = Usj.UsjVersion,
            Content = content,
        };
        XDocument usx = UsjToUsx.UsjToUsxXDocument(usj);
        return (includedChapters, paratextService.ConvertUsxToUsfm(userSecret, project.ParatextId, bookNum, usx));
    }

    public async Task<string> GetPreTranslationUsfmAsync(
        string curUserId,
        string sfProjectId,
        int bookNum,
        int chapterNum,
        bool isServalAdmin,
        DateTime timestamp,
        DraftUsfmConfig? draftUsfmConfig,
        CancellationToken cancellationToken
    )
    {
        // Ensure that the user has permission
        SFProject project = await EnsureProjectPermissionAsync(
            curUserId,
            sfProjectId,
            isServalAdmin,
            cancellationToken
        );

        // If the user is a serval admin, get the highest ranked user on the project
        string userId = isServalAdmin ? GetHighestRankedUserId(project) : curUserId;

        // Retrieve the user secret
        Attempt<UserSecret?> attempt = await userSecrets.TryGetAsync(userId, cancellationToken);
        if (!attempt.TryResult(out UserSecret? userSecret))
        {
            throw new DataNotFoundException("The user does not exist.");
        }

        // Get the USJ document
        IUsj usj = await GetPreTranslationUsjAsync(
            curUserId,
            sfProjectId,
            bookNum,
            chapterNum,
            isServalAdmin,
            timestamp,
            draftUsfmConfig,
            cancellationToken
        );

        // Then convert it to USX
        XDocument usx = UsjToUsx.UsjToUsxXDocument(usj);

        // Then convert it to USFM
        return paratextService.ConvertUsxToUsfm(userSecret, project.ParatextId, bookNum, usx);
    }

    public async Task<IUsj> GetPreTranslationUsjAsync(
        string curUserId,
        string sfProjectId,
        int bookNum,
        int chapterNum,
        bool isServalAdmin,
        DateTime timestamp,
        DraftUsfmConfig? draftUsfmConfig,
        CancellationToken cancellationToken
    )
    {
        // Ensure that the user has permission
        SFProject project = await EnsureProjectPermissionAsync(
            curUserId,
            sfProjectId,
            isServalAdmin,
            cancellationToken
        );

        // If the user is a serval admin, get the highest ranked user on the project
        string userId = isServalAdmin ? GetHighestRankedUserId(project) : curUserId;

        // Retrieve the user secret
        Attempt<UserSecret?> attempt = await userSecrets.TryGetAsync(userId, cancellationToken);
        if (!attempt.TryResult(out UserSecret? userSecret))
        {
            throw new DataNotFoundException("The user does not exist.");
        }

        // Connect to the realtime server
        await using IConnection connection = await realtimeService.ConnectAsync(userId);
        string id = TextDocument.GetDocId(sfProjectId, bookNum, chapterNum, TextDocument.Draft);

        DateTime latestTimestampForRevision = await LatestTimestampForRevisionAsync(
            curUserId,
            project,
            bookNum,
            chapterNum,
            isServalAdmin,
            timestamp,
            cancellationToken
        );

        // First, see if the document exists in the realtime service, if we are not retrieving a custom draft configuration
        IDocument<TextDocument>? textDocument = null;
        if (draftUsfmConfig is null)
        {
            // Retrieve the chapters for this book from the realtime server, if the chapter is zero
            if (chapterNum == 0)
            {
                // Get the draft project versification so we can get the number of chapters in the book
                ScrVers versification =
                    paratextService.GetParatextSettings(userSecret, project.ParatextId)?.Versification
                    ?? VerseRef.defaultVersification;
                // Just in case the versification is incorrect, use the last chapter in Mongo if it is larger
                int lastChapterInMongo =
                    project.Texts.SingleOrDefault(t => t.BookNum == bookNum)?.Chapters.Max(c => c.Number) ?? 0;
                int lastChapter = Math.Max(versification.GetLastChapter(bookNum), lastChapterInMongo);
                List<object> content = [];
                for (int chapter = 1; chapter <= lastChapter; chapter++)
                {
                    id = TextDocument.GetDocId(sfProjectId, bookNum, chapter, TextDocument.Draft);
                    textDocument = await connection.FetchAsync<TextDocument>(id);
                    if (textDocument.IsLoaded)
                    {
                        // Retrieve the snapshot if it exists
                        Snapshot<TextDocument> snapshot = await connection.FetchSnapshotAsync<TextDocument>(
                            id,
                            latestTimestampForRevision
                        );
                        if (snapshot.Data?.Content is not null)
                        {
                            // Append the chapter to the book content
                            content.AddRange(snapshot.Data.Content);
                        }
                    }
                }

                // Return the USJ of the entire book, if present
                if (content.Count > 0)
                {
                    return new Usj
                    {
                        Type = Usj.UsjType,
                        Version = Usj.UsjVersion,
                        Content = content,
                    };
                }
            }
            else
            {
                // Otherwise, retrieve the specific chapter from the realtime server
                textDocument = await connection.FetchAsync<TextDocument>(id);
                if (textDocument.IsLoaded)
                {
                    // Retrieve the snapshot if it exists
                    Snapshot<TextDocument> snapshot = await connection.FetchSnapshotAsync<TextDocument>(
                        id,
                        latestTimestampForRevision
                    );
                    if (snapshot.Data is not null)
                    {
                        return snapshot.Data;
                    }

                    // There is no draft at the timestamp
                    throw new DataNotFoundException("A draft cannot be retrieved at that timestamp");
                }
            }
        }

        DraftUsfmConfig config =
            draftUsfmConfig ?? project.TranslateConfig.DraftConfig.UsfmConfig ?? new DraftUsfmConfig();

        // There is no snapshot or the snapshot is being ignored, so retrieve the draft from Serval
        try
        {
            string usfm = await preTranslationService.GetPreTranslationUsfmAsync(
                sfProjectId,
                bookNum,
                chapterNum,
                config,
                cancellationToken
            );
            string usx = paratextService.GetBookText(userSecret, project.ParatextId, bookNum, usfm);
            IUsj usj = UsxToUsj.UsxStringToUsj(usx);

            // Do not save the USJ if the chapter is 0 or accessing the snapshot is ignored
            if (chapterNum != 0 && draftUsfmConfig is null)
            {
                await SaveTextDocumentAsync(textDocument!, usj);
            }

            return usj;
        }
        catch (ServalApiException e)
        {
            ProcessServalApiException(e);
            throw;
        }
    }

    public async Task<string> GetPreTranslationUsxAsync(
        string curUserId,
        string sfProjectId,
        int bookNum,
        int chapterNum,
        bool isServalAdmin,
        DateTime timestamp,
        DraftUsfmConfig? draftUsfmConfig,
        CancellationToken cancellationToken
    )
    {
        // Get the USJ then convert to USX
        IUsj usj = await GetPreTranslationUsjAsync(
            curUserId,
            sfProjectId,
            bookNum,
            chapterNum,
            isServalAdmin,
            timestamp,
            draftUsfmConfig,
            cancellationToken
        );
        return UsjToUsx.UsjToUsxString(usj);
    }

    public async Task<LanguageDto> IsLanguageSupportedAsync(string languageCode, CancellationToken cancellationToken)
    {
        LanguageInfo languageInfo = await translationEngineTypesClient.GetLanguageInfoAsync(
            engineType: MachineProjectService.Nmt,
            languageCode,
            cancellationToken
        );
        return new LanguageDto
        {
            LanguageCode = languageInfo.InternalCode ?? languageCode,
            IsSupported = languageInfo.IsNative,
        };
    }

    /// <summary>
    /// Processes a build, and retrieves the pre-translations for it
    /// </summary>
    /// <param name="translationEngineId">The translation engine identifier.</param>
    /// <param name="buildId">The build identifier.</param>
    /// <param name="buildState">The build state.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>An asynchronous task.</returns>
    public async Task ProcessBuildAsync(
        string translationEngineId,
        string buildId,
        JobState buildState,
        CancellationToken cancellationToken
    )
    {
        // Get the project id from the project secret
        string? projectId = await projectSecrets
            .Query()
            .Where(p => p.ServalData!.PreTranslationEngineId == translationEngineId)
            .Select(p => p.Id)
            .FirstOrDefaultAsync(cancellationToken);

        // Ensure we have a project id
        if (string.IsNullOrWhiteSpace(projectId))
        {
            // Log the error in the console. We do not need to throw it, as the engine will be for another SF environment
            logger.LogWarning(
                "A project id could not be found for translation engine id {translationEngineId}",
                translationEngineId
            );
            return;
        }

        // Notify any SignalR clients subscribed to the project
        await hubContext.NotifyBuildProgress(
            projectId,
            new ServalBuildState { BuildId = buildId, State = buildState.ToString() }
        );

        // Job was canceled or faulted
        if (buildState != JobState.Completed)
        {
            backgroundJobClient.Enqueue<IMachineApiService>(r =>
                r.BuildCompletedAsync(
                    projectId,
                    buildId,
                    buildState,
                    siteOptions.Value.WebsiteUrl,
                    CancellationToken.None
                )
            );
            return;
        }

        // Run the background job
        string jobId = backgroundJobClient.Enqueue<IMachineApiService>(r =>
            r.RetrievePreTranslationStatusAsync(projectId, CancellationToken.None)
        );

        // Run the build completed job afterward, which will notify the user if needed
        backgroundJobClient.ContinueJobWith<IMachineApiService>(
            jobId,
            r =>
                r.BuildCompletedAsync(
                    projectId,
                    buildId,
                    buildState,
                    siteOptions.Value.WebsiteUrl,
                    CancellationToken.None
                ),
            JobContinuationOptions.OnAnyFinishedState
        );
    }

    /// <summary>
    /// Retrieves the pre-translation status and text from Serval.
    /// </summary>
    /// <param name="sfProjectId">The Scripture Forge project identifier.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The id of the build the pre-translations were retrieved for.</returns>
    /// <remarks>We return the build id so it can be logged in event metrics.</remarks>
    public async Task<string?> RetrievePreTranslationStatusAsync(
        string sfProjectId,
        CancellationToken cancellationToken
    )
    {
        try
        {
            // Record the SF Project id to help with debugging
            exceptionHandler.RecordEndpointInfoForException(
                new Dictionary<string, string> { { "sfProjectId", sfProjectId } }
            );

            // Get the project secret to see if this is being run from another process
            if (
                !(await projectSecrets.TryGetAsync(sfProjectId, cancellationToken)).TryResult(
                    out SFProjectSecret? projectSecret
                )
            )
            {
                throw new DataNotFoundException("The project secret does not exist.");
            }

            // Ensure that the flag is unset or successfully set previously.
            // False means another process is running this function.
            if (projectSecret.ServalData?.PreTranslationsRetrieved ?? true)
            {
                // Get the last completed build
                string translationEngineId = GetTranslationEngineId(projectSecret);
                TranslationBuild translationBuild =
                    (await translationEnginesClient.GetAllBuildsAsync(translationEngineId, cancellationToken))
                        .Where(b => b.State == JobState.Completed)
                        .MaxBy(b => b.DateFinished)
                    ?? throw new DataNotFoundException("The build does not exist.");

                // Set the retrieved flag as in progress
                await projectSecrets.UpdateAsync(
                    sfProjectId,
                    u => u.Set(p => p.ServalData!.PreTranslationsRetrieved, false),
                    cancellationToken: cancellationToken
                );

                // Connect to the realtime server to get the project
                await using IConnection conn = await realtimeService.ConnectAsync();
                IDocument<SFProject> projectDoc = await conn.FetchAsync<SFProject>(sfProjectId);
                if (!projectDoc.IsLoaded)
                {
                    throw new DataNotFoundException("The project does not exist.");
                }

                // Get the user to perform this action as
                string userId = GetHighestRankedUserId(projectDoc.Data);

                // Retrieve the user secret
                Attempt<UserSecret?> attempt = await userSecrets.TryGetAsync(userId, cancellationToken);
                if (!attempt.TryResult(out UserSecret? userSecret))
                {
                    throw new DataNotFoundException("The user does not exist.");
                }

                // Get the project versification
                ScrVers versification =
                    paratextService.GetParatextSettings(userSecret, projectDoc.Data.ParatextId)?.Versification
                    ?? VerseRef.defaultVersification;

                // Store the CurrentScriptureRange based on the books we asked Serval to draft
                ScriptureRangeParser scriptureRangeParser = new ScriptureRangeParser(versification);
                string currentScriptureRange = GetDraftedScriptureRange(translationBuild, scriptureRangeParser);
                if (string.IsNullOrWhiteSpace(currentScriptureRange))
                {
                    throw new DataNotFoundException(
                        "The latest completed build does not have a valid scripture range."
                    );
                }

                // Store the current scripture range
                await projectDoc.SubmitJson0OpAsync(u =>
                    u.Set(p => p.TranslateConfig.DraftConfig.CurrentScriptureRange, currentScriptureRange)
                );

                // Update the pre-translation text documents
                string? buildId = translationBuild.Id;
                await UpdatePreTranslationTextDocumentsAsync(sfProjectId, buildId, cancellationToken);

                // Update the drafted scripture range to include the current scripture range
                string draftedScriptureRange =
                    projectDoc.Data.TranslateConfig.DraftConfig.DraftedScriptureRange ?? string.Empty;
                Dictionary<string, SortedSet<int>> booksWithDrafts = [];
                ParseScriptureRange(currentScriptureRange, scriptureRangeParser, ref booksWithDrafts);
                ParseScriptureRange(draftedScriptureRange, scriptureRangeParser, ref booksWithDrafts);
                draftedScriptureRange = GetScriptureRange(booksWithDrafts);
                await projectDoc.SubmitJson0OpAsync(u =>
                    u.Set(p => p.TranslateConfig.DraftConfig.DraftedScriptureRange, draftedScriptureRange)
                );

                // Set the retrieved flag as complete
                await projectSecrets.UpdateAsync(
                    sfProjectId,
                    u => u.Set(p => p.ServalData!.PreTranslationsRetrieved, true),
                    cancellationToken: cancellationToken
                );

                // Notify any SignalR clients subscribed to the project
                await hubContext.NotifyBuildProgress(
                    sfProjectId,
                    new ServalBuildState { BuildId = buildId, State = nameof(ServalData.PreTranslationsRetrieved) }
                );

                if (!string.IsNullOrEmpty(buildId))
                {
                    string? draftGenerationRequestId = await GetDraftGenerationRequestIdForBuildAsync(
                        sfProjectId,
                        buildId
                    );
                    if (!string.IsNullOrEmpty(draftGenerationRequestId))
                    {
                        Activity.Current?.AddTag(
                            MachineProjectService.DraftGenerationRequestIdKey,
                            draftGenerationRequestId
                        );
                    }
                }

                // Return the build id
                return buildId;
            }
        }
        catch (TaskCanceledException e) when (e.InnerException is not TimeoutException)
        {
            // Do not log error - the job was cancelled
            // Exclude TaskCanceledException with an inner TimeoutException, as this generated by an HttpClient timeout

            // Ensure that the retrieved flag is cleared
            await projectSecrets.UpdateAsync(
                sfProjectId,
                u => u.Unset(p => p.ServalData!.PreTranslationsRetrieved),
                cancellationToken: cancellationToken
            );
        }
        catch (Exception e)
        {
            // Log the error and report to bugsnag
            const string message =
                "Retrieve pre-translation status exception occurred for project {sfProjectId} running in background job.";
            logger.LogError(e, message, sfProjectId.Sanitize());
            exceptionHandler.ReportException(e);

            // Ensure that the retrieved flag is cleared
            await projectSecrets.UpdateAsync(
                sfProjectId,
                u => u.Unset(p => p.ServalData!.PreTranslationsRetrieved),
                cancellationToken: cancellationToken
            );

            // Rethrow the exception so that Hangfire can run the job again,
            // unless the exception is caused by missing data in Scripture Forge.
            if (e is not DataNotFoundException)
            {
                throw;
            }
        }

        return null;
    }

    public async Task StartPreTranslationBuildAsync(
        string curUserId,
        BuildConfig buildConfig,
        CancellationToken cancellationToken
    )
    {
        string draftGenerationRequestId = ObjectId.GenerateNewId().ToString();
        Activity.Current?.AddTag(MachineProjectService.DraftGenerationRequestIdKey, draftGenerationRequestId);

        // Load the project from the realtime service
        await using IConnection conn = await realtimeService.ConnectAsync(curUserId);
        IDocument<SFProject> projectDoc = await conn.FetchAsync<SFProject>(buildConfig.ProjectId);
        if (!projectDoc.IsLoaded)
        {
            throw new DataNotFoundException("The project does not exist.");
        }

        // Ensure that the user has permission to create drafts
        if (!projectRights.HasRight(projectDoc.Data, curUserId, SFProjectDomain.Drafts, Operation.Create))
        {
            throw new ForbiddenException();
        }

        // See if the drafting engine is available for the project.
        // Echo is always allowed, as it is for developer testing. Developer options such as fast training do not change
        // the engine, so they are not checked here.
        HashSet<string> availableDraftingEngines =
        [
            nameof(DraftingEngine.Echo),
            .. projectDoc.Data.TranslateConfig.DraftConfig.AvailableDraftingEngines ?? [nameof(DraftingEngine.Nmt)],
        ];
        if (!availableDraftingEngines.Contains(buildConfig.DraftingEngine.ToString()))
        {
            throw new InvalidOperationException();
        }

        // See if there is a build limit enforced
        SiteConfig? siteConfig = await siteConfigs
            .Query()
            .FirstOrDefaultAsync(s => s.Name == siteOptions.Value.Id, cancellationToken);

        // Check the build quota for the last day
        if (siteConfig is not null && siteConfig.BuildQuotaPerDay > 0)
        {
            // Get all build events during the last day
            QueryResults<EventMetric> eventMetrics = await eventMetricService.GetEventMetricsAsync(
                buildConfig.ProjectId,
                scopes: [EventScope.Drafting],
                eventTypes: [nameof(MachineProjectService.BuildProjectAsync)],
                fromDate: DateTime.UtcNow.AddDays(-1),
                pageSize: 0 // Use a zero page size as we only want the count not the results
            );
            if (eventMetrics.UnpagedCount >= siteConfig.BuildQuotaPerDay)
            {
                throw new LimitExceededException("Build quota exceeded.");
            }
        }

        // Check the build quota for the last week
        if (siteConfig is not null && siteConfig.BuildQuotaPerWeek > 0)
        {
            // Get all build events during the last week
            QueryResults<EventMetric> eventMetrics = await eventMetricService.GetEventMetricsAsync(
                buildConfig.ProjectId,
                scopes: [EventScope.Drafting],
                eventTypes: [nameof(MachineProjectService.BuildProjectAsync)],
                fromDate: DateTime.UtcNow.AddDays(-7),
                pageSize: 0 // Use a zero page size as we only want the count not the results
            );
            if (eventMetrics.UnpagedCount >= siteConfig.BuildQuotaPerWeek)
            {
                throw new LimitExceededException("Build quota exceeded.");
            }
        }

        // Check the build quota for the last month
        if (siteConfig is not null && siteConfig.BuildQuotaPerMonth > 0)
        {
            // Get all build events during the last month
            QueryResults<EventMetric> eventMetrics = await eventMetricService.GetEventMetricsAsync(
                buildConfig.ProjectId,
                scopes: [EventScope.Drafting],
                eventTypes: [nameof(MachineProjectService.BuildProjectAsync)],
                fromDate: DateTime.UtcNow.AddMonths(-1),
                pageSize: 0 // Use a zero page size as we only want the count not the results
            );
            if (eventMetrics.UnpagedCount >= siteConfig.BuildQuotaPerMonth)
            {
                throw new LimitExceededException("Build quota exceeded.");
            }
        }

        // Atomically claim the queued-build slot for this project. Exactly one of any set of concurrent
        // requests will match the filter; the others must not proceed, or they would clobber the winner's
        // draft configuration and job id and enqueue a duplicate job chain that Serval would reject long
        // after this request has returned. The queued timestamp is the claim: a missing timestamp means no
        // build is queued, and one older than the stale threshold is treated as abandoned, matching how
        // GetQueuedStateAsync reports such a build as faulted. The job id must not be part of the filter,
        // because it can outlive its job chain (e.g. a continuation Hangfire deletes because a parent sync
        // job failed) and would then block drafting forever.
        DateTime staleCutoff = DateTime.UtcNow - QueuedBuildStaleThreshold;

        // Capture the job id of an abandoned queued build, if any, so that its Hangfire job chain can be
        // deleted once this request wins the claim; otherwise the abandoned chain could still be alive and
        // start a duplicate build after the new one is enqueued.
        string? abandonedJobId = null;
        if (
            (await projectSecrets.TryGetAsync(buildConfig.ProjectId, cancellationToken)).TryResult(
                out SFProjectSecret? existingProjectSecret
            )
            && existingProjectSecret.ServalData?.PreTranslationJobId is not null
            && (
                existingProjectSecret.ServalData.PreTranslationQueuedAt is null
                || existingProjectSecret.ServalData.PreTranslationQueuedAt < staleCutoff
            )
        )
        {
            abandonedJobId = existingProjectSecret.ServalData.PreTranslationJobId;
        }

        SFProjectSecret? projectSecret =
            await projectSecrets.UpdateAsync(
                p =>
                    p.Id == buildConfig.ProjectId
                    && (
                        p.ServalData == null
                        || p.ServalData.PreTranslationQueuedAt == null
                        || p.ServalData.PreTranslationQueuedAt < staleCutoff
                    ),
                u =>
                {
                    u.Set(p => p.ServalData!.PreTranslationQueuedAt, DateTime.UtcNow);
                    u.Unset(p => p.ServalData!.PreTranslationJobId);
                },
                cancellationToken: cancellationToken
            ) ?? throw new BuildAlreadyRunningException("A draft build is already queued for this project.");
        try
        {
            if (abandonedJobId is not null)
            {
                backgroundJobClient.Delete(abandonedJobId);
            }

            // A build past the queued phase is tracked by Serval rather than the project secret, so also check
            // Serval while holding the claim. The queued fields are only cleared after Serval knows about a
            // build, so no build can be invisible to both checks.
            string? translationEngineId = projectSecret.ServalData?.PreTranslationEngineId;
            if (!string.IsNullOrWhiteSpace(translationEngineId))
            {
                TranslationBuild? activeBuild = null;
                try
                {
                    activeBuild = await translationEnginesClient.GetCurrentBuildAsync(
                        translationEngineId,
                        minRevision: null,
                        cancellationToken
                    );
                }
                catch (ServalApiException)
                {
                    // A 204 means no build is running. Any other Serval error is not this request's concern;
                    // the background job has its own handling for Serval failures.
                }

                if (activeBuild is not null)
                {
                    throw new BuildAlreadyRunningException("A draft build is already running for this project.");
                }
            }

            await StartClaimedPreTranslationBuildAsync(
                curUserId,
                buildConfig,
                projectDoc,
                draftGenerationRequestId,
                cancellationToken
            );
        }
        catch
        {
            // Release the claim so the failed request does not block subsequent build requests
            await projectSecrets.UpdateAsync(
                buildConfig.ProjectId,
                u => u.Unset(p => p.ServalData!.PreTranslationQueuedAt),
                cancellationToken: CancellationToken.None
            );
            throw;
        }
    }

    /// <summary>
    /// Configures and enqueues the pre-translation build. Only call this while holding the queued-build claim
    /// taken in <see cref="StartPreTranslationBuildAsync"/>.
    /// </summary>
    private async Task StartClaimedPreTranslationBuildAsync(
        string curUserId,
        BuildConfig buildConfig,
        IDocument<SFProject> projectDoc,
        string draftGenerationRequestId,
        CancellationToken cancellationToken
    )
    {
        // Save the selected books
        await projectDoc.SubmitJson0OpAsync(op =>
        {
            op.Set(
                p => p.TranslateConfig.DraftConfig.LastSelectedTrainingDataFiles,
                [.. buildConfig.TrainingDataFiles],
                _listStringComparer
            );
            // Only record the available files when the client reported them, so that a null value continues to mean
            // "no record" (i.e. a build made before this was tracked) rather than "zero files were available".
            if (buildConfig.AvailableTrainingDataFiles is not null)
            {
                op.Set<IList<string>?>(
                    p => p.TranslateConfig.DraftConfig.LastAvailableTrainingDataFiles,
                    [.. buildConfig.AvailableTrainingDataFiles],
                    _nullableListStringComparer
                );
            }
            op.Set(
                p => p.TranslateConfig.DraftConfig.LastSelectedTrainingScriptureRanges,
                [.. buildConfig.TrainingScriptureRanges],
                _listProjectScriptureRangeComparer
            );
            op.Set(
                p => p.TranslateConfig.DraftConfig.LastSelectedTranslationScriptureRanges,
                [.. buildConfig.TranslationScriptureRanges],
                _listProjectScriptureRangeComparer
            );
            op.Set(pd => pd.TranslateConfig.DraftConfig.DraftInProgress, true);
            op.Set(p => p.TranslateConfig.DraftConfig.FastTraining, buildConfig.FastTraining);
            op.Set(p => p.TranslateConfig.DraftConfig.UseCheaperLlm, buildConfig.UseCheaperLlm);
            op.Set(p => p.TranslateConfig.DraftConfig.SendEmailOnBuildFinished, buildConfig.SendEmailOnBuildFinished);
            op.Set(p => p.TranslateConfig.DraftConfig.UseEcho, buildConfig.DraftingEngine == DraftingEngine.Echo);
            if (!projectDoc.Data!.TranslateConfig.PreTranslate)
            {
                op.Set(p => p.TranslateConfig.PreTranslate, true);
                op.Set(p => p.TranslateConfig.DraftConfig.DraftingEngine, nameof(DraftingEngine.Nmt));
            }
        });

        // Sync the source and target before running the build
        // We use project service, as it provides permission and token checks
        string jobId = await projectService.SyncAsync(curUserId, buildConfig.ProjectId);

        // Store the project ids to sync in a hashset to prevent duplicates
        HashSet<string> syncProjectIds =
        [
            .. projectDoc.Data!.TranslateConfig.DraftConfig.TrainingSources.Select(s => s.ProjectRef),
            .. projectDoc.Data!.TranslateConfig.DraftConfig.DraftingSources.Select(s => s.ProjectRef),
        ];

        // Remove the source project, as it was synced when the target was synced
        string? sourceProjectId = projectDoc.Data.TranslateConfig.Source?.ProjectRef;
        if (sourceProjectId is not null && syncProjectIds.Contains(sourceProjectId))
        {
            syncProjectIds.Remove(sourceProjectId);
        }

        // Sync the projects
        foreach (string syncProjectId in syncProjectIds)
        {
            jobId = await syncService.SyncAsync(
                new SyncConfig
                {
                    ParentJobId = jobId,
                    ProjectId = syncProjectId,
                    TargetOnly = true,
                    UserId = curUserId,
                }
            );
        }

        // Run the training after the sync has completed
        // NOTE: This must be MachineProjectService, not IMachineProjectService
        //       so that the interceptor functions for BuildProjectAsync().
        jobId = backgroundJobClient.ContinueJobWith<MachineProjectService>(
            jobId,
            r =>
                r.BuildProjectForBackgroundJobAsync(
                    curUserId,
                    buildConfig,
                    true,
                    draftGenerationRequestId,
                    CancellationToken.None
                )
        );

        // Set the hangfire job id; the queued date and time was set when the claim was taken
        await projectSecrets.UpdateAsync(
            buildConfig.ProjectId,
            u =>
            {
                u.Set(p => p.ServalData!.PreTranslationJobId, jobId);
                u.Unset(p => p.ServalData!.PreTranslationErrorMessage);
            },
            cancellationToken: cancellationToken
        );
    }

    /// <summary>
    /// Updates the text documents locally with the latest pre-translation drafts.
    /// </summary>
    /// <param name="sfProjectId">The Scripture Forge project identifier.</param>
    /// <param name="buildId">The Serval build identifier.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>An asynchronous task.</returns>
    /// <exception cref="DataNotFoundException">Required data could not be found.</exception>
    /// <remarks>This can be mocked in unit tests.</remarks>
    protected internal virtual async Task UpdatePreTranslationTextDocumentsAsync(
        string sfProjectId,
        string buildId,
        CancellationToken cancellationToken
    )
    {
        // Load the project from the realtime service
        await using IConnection conn = await realtimeService.ConnectAsync();
        IDocument<SFProject> projectDoc = await conn.FetchAsync<SFProject>(sfProjectId);
        if (!projectDoc.IsLoaded)
        {
            throw new DataNotFoundException("The project does not exist.");
        }

        // Get the user to perform this action as
        string userId = GetHighestRankedUserId(projectDoc.Data);

        // Retrieve the user secret
        Attempt<UserSecret?> attempt = await userSecrets.TryGetAsync(userId, cancellationToken);
        if (!attempt.TryResult(out UserSecret? userSecret))
        {
            throw new DataNotFoundException("The user does not exist.");
        }

        // Load the project secrets, so we can get the translation engine ID and corpus ID
        if (
            !(await projectSecrets.TryGetAsync(sfProjectId, cancellationToken)).TryResult(
                out SFProjectSecret? projectSecret
            )
        )
        {
            throw new DataNotFoundException("The project secret cannot be found.");
        }

        // Get the translation engine id
        string? translationEngineId = projectSecret.ServalData?.PreTranslationEngineId;
        if (string.IsNullOrWhiteSpace(translationEngineId))
        {
            throw new DataNotFoundException("The translation engine ID cannot be found.");
        }

        // Get the parallel corpus id
        string? parallelCorpusId = projectSecret.ServalData?.ParallelCorpusIdForPreTranslate;
        if (string.IsNullOrWhiteSpace(parallelCorpusId))
        {
            throw new DataNotFoundException("The parallel corpus ID cannot be found.");
        }

        // Ensure that the selected user has permission to create drafts
        if (!projectRights.HasRight(projectDoc.Data, userId, SFProjectDomain.Drafts, Operation.Create))
        {
            throw new ForbiddenException();
        }

        // Retrieve the pre-translation verse confidences from Serval
        List<VerseConfidence> verseConfidences =
        [
            .. await preTranslationService.GetVerseConfidencesAsync(sfProjectId, cancellationToken),
        ];

        // Get the project versification
        ScrVers versification =
            paratextService.GetParatextSettings(userSecret, projectDoc.Data.ParatextId)?.Versification
            ?? VerseRef.defaultVersification;

        // For every text we have a draft applied to, get the pre-translation
        ScriptureRangeParser scriptureRangeParser = new ScriptureRangeParser(versification);
        foreach (
            (string bookId, List<int> chapters) in scriptureRangeParser.GetChapters(
                projectDoc.Data.TranslateConfig.DraftConfig.CurrentScriptureRange
            )
        )
        {
            // Set up variables
            string paratextId = projectDoc.Data.ParatextId;
            int bookNum = Canon.BookIdToNumber(bookId);
            if (chapters.Count == 0)
            {
                chapters.Add(0);
            }

            foreach (int chapter in chapters)
            {
                // Get the USFM
                string usfm = await preTranslationService.GetPreTranslationUsfmAsync(
                    sfProjectId,
                    bookNum,
                    chapter,
                    projectDoc.Data.TranslateConfig.DraftConfig.UsfmConfig ?? new DraftUsfmConfig(),
                    cancellationToken
                );

                // Iterate over the chapters from the USFM, as the target may not yet have all the chapters and books.
                // We only skip empty chapters if we are retrieving a specific chapter.
                int chapterNum = chapter;
                foreach (
                    Usj usj in paratextService
                        .GetChaptersAsUsj(userSecret, paratextId, bookNum, usfm)
                        .Where(usj => usj.Content.Count > 0 || chapter == 0)
                )
                {
                    // Save the USJ to the realtime service
                    string id = TextDocument.GetDocId(
                        sfProjectId,
                        bookNum,
                        chapter == 0 ? ++chapterNum : chapter,
                        TextDocument.Draft
                    );
                    IDocument<TextDocument> textDocument = await conn.FetchAsync<TextDocument>(id);
                    await SaveTextDocumentAsync(textDocument, usj);
                }
            }
        }

        // Generate the draft metrics containing the confidence scores

        // Use a dummy slope/intercept as we only want the per chapter/book confidence values
        ChrF3QualityEstimator estimator = new ChrF3QualityEstimator(0.0, 0.0);
        (
            List<ScriptureSegmentUsability> _, // We do not require segment level confidence values
            List<ScriptureChapterUsability> usabilityChapters,
            List<ScriptureBookUsability> usabilityBooks
        ) = estimator.EstimateQuality(
            verseConfidences.Select(vc => (new ScriptureRef(vc.ToVerseRef()), vc.Confidence))
        );
        var entity = new DraftMetrics
        {
            Id = DraftMetrics.GetDocId(sfProjectId, buildId),
            BookConfidences =
            [
                .. usabilityBooks.Select(b => new BookConfidence
                {
                    BookNum = Canon.BookIdToNumber(b.Book),
                    Confidence = b.Confidence,
                }),
            ],
            ChapterConfidences =
            [
                .. usabilityChapters.Select(c => new ChapterConfidence
                {
                    BookNum = Canon.BookIdToNumber(c.Book),
                    ChapterNum = c.Chapter,
                    Confidence = c.Confidence,
                }),
            ],
            VerseConfidences = verseConfidences,
            DateUpdated = DateTime.UtcNow,
        };
        await draftMetrics.ReplaceAsync(entity, upsert: true, cancellationToken);
    }

    /// <summary>
    /// Gets the <see cref="DraftingEngine" /> value for the <see cref="TranslationBuild" />.
    /// </summary>
    /// <param name="translationBuild">The build from Serval.</param>
    /// <returns>The drafting engine. Returns <c>null</c> if the drafting engine could not be determined.</returns>
    internal static DraftingEngine? GetDraftingEngine(TranslationBuild translationBuild)
    {
        // Normalize the engine types to handle kebab-case and PascalCase (bug in Serval 1.22.0 and 1.23.0-rc.1)
        string? engineType = translationBuild.EngineType?.ToLowerInvariant();
        if (engineType == MachineProjectService.Llm.Replace("-", string.Empty, StringComparison.OrdinalIgnoreCase))
        {
            engineType = MachineProjectService.Llm;
        }

        return engineType switch
        {
            MachineProjectService.Echo => DraftingEngine.Echo,
            MachineProjectService.Llm => DraftingEngine.Llm,
            MachineProjectService.Nmt when translationBuild.PostEditingOptions?.Count > 0 =>
                DraftingEngine.NmtWithLlmPostProcessing,
            MachineProjectService.Nmt => DraftingEngine.Nmt,
            _ => null,
        };
    }

    /// <summary>
    /// Gets whether the <see cref="TranslationBuild" /> was trained with the few steps of a fast training build.
    /// </summary>
    /// <param name="translationBuild">The build from Serval.</param>
    /// <returns><c>true</c> if the build used fast training; otherwise, <c>false</c>.</returns>
    internal static bool IsFastTraining(TranslationBuild translationBuild)
    {
        if (GetDraftingEngine(translationBuild) is not (DraftingEngine.Nmt or DraftingEngine.NmtWithLlmPostProcessing))
        {
            return false;
        }

        int? trainedOnSteps = translationBuild.Phases?.FirstOrDefault(p => p.Stage == PhaseStage.Train)?.StepCount;
        int? maxSteps = (translationBuild.Options as JObject)?["max_steps"] is JValue { Type: JTokenType.Integer } tags
            ? tags.Value<int>()
            : null;
        return (trainedOnSteps ?? maxSteps) == MachineProjectService.FastTrainingSteps;
    }

    /// <summary>
    /// Gets whether the <see cref="TranslationBuild" /> was made with the cheaper LLM.
    /// </summary>
    /// <param name="translationBuild">The build from Serval.</param>
    /// <returns><c>true</c> if the build used the cheaper LLM; otherwise, <c>false</c>.</returns>
    internal static bool IsCheaperLlm(TranslationBuild translationBuild)
    {
        // The LLM engine takes its model from "model", while NMT with LLM post-processing takes it from
        // "post_edit_model"
        string? modelOption = GetDraftingEngine(translationBuild) switch
        {
            DraftingEngine.Llm => "model",
            DraftingEngine.NmtWithLlmPostProcessing => "post_edit_model",
            _ => null,
        };
        return modelOption is not null
            && (string?)(translationBuild.Options as JObject)?[modelOption] == MachineProjectService.CheaperLlmModel;
    }

    /// <summary>
    /// Creates the Build DTO for the front end.
    /// </summary>
    /// <param name="translationBuild">The translation build from Serval.</param>
    /// <returns>The build DTO.</returns>
    private static ServalBuildDto CreateDto(TranslationBuild translationBuild)
    {
        ExecutionData? executionData = translationBuild.ExecutionData;
        var buildDto = new ServalBuildDto
        {
            Id = translationBuild.Id,
            Revision = translationBuild.Revision,
            PercentCompleted = translationBuild.Progress ?? 0.0,
            Message = translationBuild.Message,
            QueueDepth = translationBuild.QueueDepth ?? 0,
            State = translationBuild.State.ToString().ToUpperInvariant(),
            AdditionalInfo = new ServalBuildAdditionalInfo
            {
                BuildId = translationBuild.Id,
                CorporaIds = new HashSet<string>(
                // Use a HashSet to ensure there are no duplicate corpus ids
                [
                    .. translationBuild.Pretranslate?.SelectMany(t => t.SourceFilters ?? []).Select(f => f.Corpus.Id)
                        ?? [],
                    .. translationBuild.TrainOn?.SelectMany(t => t.SourceFilters ?? []).Select(f => f.Corpus.Id) ?? [],
                    .. translationBuild.TrainOn?.SelectMany(t => t.TargetFilters ?? []).Select(f => f.Corpus.Id) ?? [],
                ]),
                ParallelCorporaIds = new HashSet<string>(
                // Use a HashSet to ensure there are no duplicate parallel corpus ids
                [
                    .. translationBuild
                        .Pretranslate?.Select(t => t.ParallelCorpus?.Id ?? string.Empty)
                        .Where(id => !string.IsNullOrEmpty(id))
                        ?? [],
                    .. translationBuild
                        .TrainOn?.Select(t => t.ParallelCorpus?.Id ?? string.Empty)
                        .Where(id => !string.IsNullOrEmpty(id))
                        ?? [],
                ]),
                CanDenormalizeQuotes = translationBuild.CanDenormalizeQuotes,
                DateFinished = translationBuild.DateFinished,
                Step = translationBuild.Step,
                TranslationEngineId = translationBuild.Engine.Id,
                TranslationEngineType = GetDraftingEngine(translationBuild)?.ToString(),
                FastTraining = IsFastTraining(translationBuild),
                UseCheaperLlm = IsCheaperLlm(translationBuild),
            },
            DeploymentVersion = translationBuild.DeploymentVersion,
            ExecutionData =
                executionData == null
                    ? null
                    : new ServalBuildExecutionData
                    {
                        AveragePretranslationConfidence = executionData.AveragePretranslationConfidence,
                        DiagnosticsTruncated = executionData.DiagnosticsTruncated,
                        IsPretranslateFilteredByChapter = executionData.IsPretranslateFilteredByChapter,
                        IsTrainFilteredByChapter = executionData.IsTrainFilteredByChapter,
                        PretranslateCount = executionData.PretranslateCount,
                        ResolvedSourceLanguage = executionData.ResolvedSourceLanguage,
                        ResolvedTargetLanguage = executionData.ResolvedTargetLanguage,
                        SourceLanguageTag = executionData.EngineSourceLanguageTag,
                        TargetLanguageTag = executionData.EngineTargetLanguageTag,
                        TrainCount = executionData.TrainCount,
                        Usage = executionData.Usage is null
                            ? null
                            : new ServalBuildUsage
                            {
                                TotalCostCredits = executionData.Usage.TotalCostCredits,
                                TotalInputTokens = executionData.Usage.TotalInputTokens,
                                TotalOutputTokens = executionData.Usage.TotalOutputTokens,
                            },
                    },
        };

        // Add new diagnostic messages
        if (executionData?.Diagnostics is { Count: > 0 } diagnostics)
        {
            buildDto.ExecutionData?.Diagnostics.AddRange(
                diagnostics.Select(d => new ServalBuildDiagnostic
                {
                    Category = d.Category,
                    Code = d.Code,
                    Data = new Dictionary<string, object>(d.Data),
                    Message = d.Message,
                    Severity = (ServalDiagnosticSeverity)d.Severity,
                })
            );
        }
#pragma warning disable CS0612 // Type or member is obsolete
        else if (executionData?.Warnings is { Count: > 0 } warnings)
#pragma warning restore CS0612 // Type or member is obsolete
        {
            // Add the legacy warnings to the diagnostic messages, if there were no diagnostic messages
            buildDto.ExecutionData?.Diagnostics.AddRange(
                warnings.Select(w => new ServalBuildDiagnostic
                {
                    Category = "LEGACY",
                    Code = "LEGACY-0001",
                    Data = [],
                    Message = w,
                    Severity = ServalDiagnosticSeverity.Warn,
                })
            );
        }

        // Create an initial value for the date requested, based on the object id from Mongo
        // This will be overwritten with the value from the EventMetric, if that exists
        if (ObjectId.TryParse(translationBuild.Id, out ObjectId objectId))
        {
            buildDto.AdditionalInfo!.DateRequested = new DateTimeOffset(objectId.CreationTime, TimeSpan.Zero);
        }

        return buildDto;
    }

    /// <summary>
    /// Gets the drafted scripture range for a translation build.
    /// </summary>
    /// <param name="translationBuild">The translation build.</param>
    /// <param name="scriptureRangeParser">The scripture range parser.</param>
    /// <returns>
    /// The scripture range that was drafted. This will include the book name and any chapters (where specified).
    /// </returns>
    private static string GetDraftedScriptureRange(
        TranslationBuild translationBuild,
        ScriptureRangeParser scriptureRangeParser
    )
    {
        Dictionary<string, SortedSet<int>> booksWithDrafts = [];
        foreach (PretranslateCorpus ptc in translationBuild.Pretranslate ?? [])
        {
            // We are using the TranslationBuild.Pretranslate.SourceFilters.ScriptureRange to find the
            // books selected for drafting. Some projects may have used the now obsolete field
            // TranslationBuild.Pretranslate.ScriptureRange, but these will be ignored.
            foreach (ParallelCorpusFilter source in ptc.SourceFilters?.Where(s => s.ScriptureRange is not null) ?? [])
            {
                ParseScriptureRange(source.ScriptureRange, scriptureRangeParser, ref booksWithDrafts);
            }
        }

        return GetScriptureRange(booksWithDrafts);
    }

    /// <summary>
    /// Gets a range in the format 1,3-5,7 from a sequential collection of chapters
    /// </summary>
    /// <param name="chapters">The collection of chapters.</param>
    /// <returns>A chapter range string.</returns>
    private static string GetChaptersAsRange(IEnumerable<int> chapters)
    {
        List<string> result = [];
        int? start = null;
        int? prev = null;

        foreach (int chapter in chapters)
        {
            if (start is null)
            {
                start = prev = chapter;
                continue;
            }

            if (chapter == prev + 1)
            {
                prev = chapter;
                continue;
            }

            result.Add(start == prev ? $"{start}" : $"{start}-{prev}");
            start = prev = chapter;
        }

        if (start is not null)
        {
            result.Add(start == prev ? $"{start}" : $"{start}-{prev}");
        }

        return string.Join(',', result);
    }

    /// <summary>
    /// Gets the scripture range from a dictionary of books and chapters.
    /// </summary>
    /// <param name="booksAndChapters">The dictionary of books and chapters to update.</param>
    /// <returns>The scripture range.</returns>
    private static string GetScriptureRange(Dictionary<string, SortedSet<int>> booksAndChapters) =>
        string.Join(
            ';',
            booksAndChapters
                .OrderBy(kvp => Array.IndexOf(Canon.AllBookIds, kvp.Key))
                .Select(b => b.Key + GetChaptersAsRange(b.Value))
        );

    /// <summary>
    /// Gets the highest ranked user id on a project.
    /// </summary>
    /// <param name="project">The project.</param>
    /// <returns>The user id.</returns>
    private static string GetHighestRankedUserId(SFProject project)
    {
        // Rank the Paratext roles
        var rolePriority = new Dictionary<string, int>
        {
            { SFProjectRole.Administrator, 1 },
            { SFProjectRole.Translator, 2 },
            { SFProjectRole.Consultant, 3 },
            { SFProjectRole.PTObserver, 4 },
        };

        // Get the highest ranking user id, if the current user id is not set
        return project
            .UserRoles.Where(ur => SFProjectRole.IsParatextRole(ur.Value))
            .OrderBy(kvp => rolePriority[kvp.Value])
            .FirstOrDefault()
            .Key;
    }

    private static string GetTranslationEngineId(SFProjectSecret? projectSecret)
    {
        // Ensure we have a translation engine ID
        string? translationEngineId = projectSecret?.ServalData?.PreTranslationEngineId;
        if (string.IsNullOrWhiteSpace(translationEngineId))
        {
            throw new DataNotFoundException("The translation engine is not configured");
        }

        return translationEngineId;
    }

    /// <summary>
    /// Retrieves the latest timestamp for the revision corresponding to the specified timestamp.
    /// </summary>
    /// <param name="curUserId">The current user identifier.</param>
    /// <param name="project">The Scripture Forge project.</param>
    /// <param name="bookNum">The book number.</param>
    /// <param name="chapterNum">The chapter number.</param>
    /// <param name="isServalAdmin">If <c>true</c>, the current user is a Serval Administrator.</param>
    /// <param name="timestamp">The timestamp to retrieve the timestamp of the closest revision for.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The timestamp of the draft that immediate follows the intended draft revision.</returns>
    /// <remarks>This function is internal so it can be unit tests.</remarks>
    internal async Task<DateTime> LatestTimestampForRevisionAsync(
        string curUserId,
        SFProject project,
        int bookNum,
        int chapterNum,
        bool isServalAdmin,
        DateTime timestamp,
        CancellationToken cancellationToken
    )
    {
        IReadOnlyList<ServalBuildDto> builds = await GetBuildsAsync(
            curUserId,
            project.Id,
            isServalAdmin,
            cancellationToken
        );
        builds = await FilterBuildsByBookAndChapterAsync(project, builds, bookNum, chapterNum, cancellationToken);

        // See if there is a build that was requested after the timestamp
        DateTimeOffset? time = builds
            .FirstOrDefault(b => b.AdditionalInfo?.DateRequested?.UtcDateTime > timestamp)
            ?.AdditionalInfo?.DateRequested;

        // If not, search for a build that comes before the timestamp and use the current time if the build exists
        time ??= builds.LastOrDefault(b => b.AdditionalInfo?.DateRequested?.UtcDateTime < timestamp) is not null
            ? DateTime.UtcNow
            : null;

        // Return the latest time to access a draft, or the original timestamp is none is found
        return time?.UtcDateTime ?? timestamp;
    }

    /// <summary>
    /// Filters a list of builds to only those that contain the specified book number and chapter in their translation scripture ranges.
    /// </summary>
    /// <param name="project">The project.</param>
    /// <param name="builds">The builds.</param>
    /// <param name="bookNum">The book number.</param>
    /// <param name="chapterNum">The chapter number.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The builds containing the specified book and chapter.</returns>
    private async Task<IReadOnlyList<ServalBuildDto>> FilterBuildsByBookAndChapterAsync(
        SFProject project,
        IReadOnlyList<ServalBuildDto> builds,
        int bookNum,
        int chapterNum,
        CancellationToken cancellationToken
    )
    {
        // Get the user to perform this action as
        string userId = GetHighestRankedUserId(project);

        // Retrieve the user secret
        Attempt<UserSecret?> attempt = await userSecrets.TryGetAsync(userId, cancellationToken);
        if (!attempt.TryResult(out UserSecret? userSecret))
        {
            throw new DataNotFoundException("The user does not exist.");
        }

        // Get the project versification
        ScrVers versification =
            paratextService.GetParatextSettings(userSecret, project.ParatextId)?.Versification
            ?? VerseRef.defaultVersification;
        ScriptureRangeParser scriptureRangeParser = new ScriptureRangeParser(versification);
        return
        [
            .. builds.Where(b =>
                b.State == BuildStateCompleted
                && (
                    b.AdditionalInfo?.TranslationScriptureRanges.Any(r =>
                        scriptureRangeParser.TryGetChapters(
                            r.ScriptureRange,
                            out Dictionary<string, List<int>>? chapters
                        )
                        && chapters.TryGetValue(Canon.BookNumberToId(bookNum), out List<int>? bookChapters)
                        && (bookChapters.Count == 0 || bookChapters.Contains(chapterNum) || chapterNum == 0)
                    )
                    ?? false
                )
            ),
        ];
    }

    /// <summary>
    /// Maps a translation build to a Serval build DTO, including the scripture ranges from the event metrics.
    /// </summary>
    /// <param name="sfProjectId">The scripture forge project identifier.</param>
    /// <param name="translationBuild">The translation build from Serval.</param>
    /// <param name="eventMetrics">(Optional) The event metrics for the project's builds or this specific build.</param>
    /// <returns>The Serval build DTO.</returns>
    private static ServalBuildDto MapDto(
        string sfProjectId,
        TranslationBuild translationBuild,
        QueryResults<EventMetric> eventMetrics
    )
    {
        // Create the initial DTO
        ServalBuildDto buildDto = CreateDto(translationBuild);

        // See if we have event metrics for downloading the pre-translation USFM to Scripture Forge
        EventMetric? eventMetric = eventMetrics.Results.FirstOrDefault(e =>
            e.Result == translationBuild.Id && e.EventType == nameof(RetrievePreTranslationStatusAsync)
        );
        if (eventMetric is not null)
        {
            buildDto.AdditionalInfo!.DateGenerated = new DateTimeOffset(
                eventMetric.TimeStamp,
                TimeSpan.Zero
            ).ToUniversalTime();
        }

        // If we have event metrics for sending the build to Serval, add the scripture ranges to the DTO
        eventMetric = eventMetrics.Results.FirstOrDefault(e =>
            e.Result == translationBuild.Id && e.EventType == nameof(MachineProjectService.BuildProjectAsync)
        );
        if (eventMetric is not null)
        {
            buildDto = UpdateDto(buildDto, eventMetric);
        }
        else
        {
            // Fallback for builds previous to the event metric being recorded:
            //  - As there is no event metric, get the translation scripture range from the pre-translation corpus
            //  - We cannot accurately determine the source projects, so do not record the training scripture ranges.

            // Get the translation scripture range
            PretranslateCorpus? translationCorpus = translationBuild.Pretranslate?.FirstOrDefault();
            if (translationCorpus is not null)
            {
                string? scriptureRange = translationCorpus.SourceFilters?.FirstOrDefault()?.ScriptureRange;
                if (!string.IsNullOrWhiteSpace(scriptureRange))
                {
                    buildDto.AdditionalInfo!.TranslationScriptureRanges.Add(
                        new ProjectScriptureRange { ProjectId = sfProjectId, ScriptureRange = scriptureRange }
                    );
                }
            }

            // Get the training scripture range
            TrainingCorpus? trainingCorpus = translationBuild.TrainOn?.FirstOrDefault();
            if (trainingCorpus is not null)
            {
                string? scriptureRange = trainingCorpus.SourceFilters?.FirstOrDefault()?.ScriptureRange;
                if (!string.IsNullOrWhiteSpace(scriptureRange))
                {
                    // We do not accurately know the training, project, so leave it blank
                    buildDto.AdditionalInfo!.TrainingScriptureRanges.Add(
                        new ProjectScriptureRange { ProjectId = string.Empty, ScriptureRange = scriptureRange }
                    );
                }
            }
        }

        return UpdateDto(buildDto, sfProjectId);
    }

    /// <summary>
    /// Parses a scripture range, and updates the books with drafts with the books and chapters in the scripture range.
    /// </summary>
    /// <param name="scriptureRange">The scripture range.</param>
    /// <param name="scriptureRangeParser">The scripture range parsers.</param>
    /// <param name="booksAndChapters">The dictionary of books and chapters to update.</param>
    private static void ParseScriptureRange(
        string? scriptureRange,
        ScriptureRangeParser scriptureRangeParser,
        ref Dictionary<string, SortedSet<int>> booksAndChapters
    )
    {
        foreach ((string bookId, List<int> chapters) in scriptureRangeParser.GetChapters(scriptureRange))
        {
            if (booksAndChapters.TryGetValue(bookId, out SortedSet<int>? bookChapters))
            {
                if (bookChapters.Count == 0)
                {
                    // If the chapter list is empty, all chapters are selected, so do not alter the list
                }
                else if (chapters.Count == 0)
                {
                    // No chapters = all chapters, so ensure any existing chapters are cleared
                    bookChapters.Clear();
                }
                else
                {
                    chapters.ForEach(chapter => bookChapters.Add(chapter));
                }
            }
            else
            {
                booksAndChapters.Add(bookId, [.. chapters]);
            }
        }
    }

    /// <summary>
    /// This method maps Serval API exceptions to the exceptions that Machine.js understands.
    /// </summary>
    /// <param name="e">The Serval API Exception</param>>
    /// <exception cref="DataNotFoundException">Entity Deleted.</exception>
    /// <exception cref="ForbiddenException">Access Denied.</exception>
    /// <exception cref="NotSupportedException">
    /// Method not allowed or not supported for the specified translation engine.
    /// </exception>
    /// <remarks>
    /// If this method returns, it is expected that the DTO will be null.
    /// The following status codes may be thrown by Serval, and are not handled by this method:
    ///  - 499: Operation Cancelled
    /// </remarks>
    private static void ProcessServalApiException(ServalApiException e)
    {
        switch (e)
        {
            case { StatusCode: StatusCodes.Status204NoContent }:
                throw new DataNotFoundException("Entity Deleted");
            case { StatusCode: StatusCodes.Status400BadRequest }:
                throw new NotSupportedException();
            case { StatusCode: StatusCodes.Status401Unauthorized }:
            case { StatusCode: StatusCodes.Status403Forbidden }:
                throw new ForbiddenException();
            case { StatusCode: StatusCodes.Status404NotFound }:
                throw new DataNotFoundException("Entity Deleted");
            case { StatusCode: StatusCodes.Status405MethodNotAllowed }:
                throw new NotSupportedException();
            case { StatusCode: StatusCodes.Status408RequestTimeout }:
                return;
            case { StatusCode: StatusCodes.Status409Conflict }:
                throw new InvalidOperationException();
            default:
                throw e;
        }
    }

    /// <summary>
    /// Saves the text document to the realtime service.
    /// </summary>
    /// <param name="textDocument">The text document.</param>
    /// <param name="usj">The USJ to save to the text document.</param>
    /// <returns>The asynchronous task.</returns>
    private static async Task SaveTextDocumentAsync(IDocument<TextDocument> textDocument, IUsj usj)
    {
        // Create the USJ text document for the chapter
        TextDocument chapterTextDocument = new TextDocument(textDocument.Id, usj);

        // Create or update the text document
        if (!textDocument.IsLoaded)
        {
            await textDocument.CreateAsync(chapterTextDocument, OpSource.Draft);
        }
        else
        {
            await textDocument.ReplaceAsync(chapterTextDocument, OpSource.Draft);
        }
    }

    private static ServalBuildDto UpdateDto(ServalBuildDto buildDto, string sfProjectId)
    {
        buildDto.Href = MachineApi.GetBuildHref(sfProjectId, buildDto.Id);
        buildDto.Engine = new ServalResourceDto { Id = sfProjectId, Href = MachineApi.GetEngineHref(sfProjectId) };

        // We use this special ID format so that the DTO ID can be an optional URL parameter
        buildDto.Id = $"{sfProjectId}.{buildDto.Id}".TrimEnd('.');
        return buildDto;
    }

    /// <summary>
    /// Updates the Serval build DTO with the scripture ranges and training files for the latest build.
    /// </summary>
    /// <param name="buildDto">The Serval build DTO.</param>
    /// <param name="draftConfig">The draft configuration from the project document.</param>
    /// <returns>The updated Serval build DTO.</returns>
    /// <remarks>This should only be called for queued or current builds.</remarks>
    private static ServalBuildDto UpdateDto(ServalBuildDto buildDto, DraftConfig draftConfig)
    {
        ArgumentNullException.ThrowIfNull(buildDto.AdditionalInfo);

        // Add the training scripture ranges
        if (buildDto.AdditionalInfo.TrainingScriptureRanges.Count == 0)
        {
            foreach (ProjectScriptureRange scriptureRange in draftConfig.LastSelectedTrainingScriptureRanges)
            {
                buildDto.AdditionalInfo.TrainingScriptureRanges.Add(scriptureRange);
            }
        }

        // Add the translation scripture ranges
        if (buildDto.AdditionalInfo.TranslationScriptureRanges.Count == 0)
        {
            foreach (ProjectScriptureRange scriptureRange in draftConfig.LastSelectedTranslationScriptureRanges)
            {
                buildDto.AdditionalInfo.TranslationScriptureRanges.Add(scriptureRange);
            }
        }

        // Add training data files
        if (buildDto.AdditionalInfo.TrainingDataFileIds.Count == 0)
        {
            foreach (string trainingFileDataId in draftConfig.LastSelectedTrainingDataFiles)
            {
                buildDto.AdditionalInfo.TrainingDataFileIds.Add(trainingFileDataId);
            }
        }

        return buildDto;
    }

    private static ServalBuildDto UpdateDto(ServalBuildDto buildDto, EventMetric eventMetric)
    {
        // Ensure that there is the Serval additional data
        buildDto.AdditionalInfo ??= new ServalBuildAdditionalInfo();

        // Set the user who requested the build and when they did so
        buildDto.AdditionalInfo.DateRequested = new DateTimeOffset(
            eventMetric.TimeStamp,
            TimeSpan.Zero
        ).ToUniversalTime();
        buildDto.AdditionalInfo.RequestedByUserId = eventMetric.UserId;

        // Retrieve the training and translation books from the build config, as the build from Serval
        // will not have project information.

        // Get the build config from the event metric, by converting BSON to JSON, and then to the object type
        BuildConfig buildConfig = JsonConvert.DeserializeObject<BuildConfig>(
            eventMetric.Payload["buildConfig"].ToJson()
        )!;

        // Add the training scripture ranges
        buildDto.AdditionalInfo.TrainingScriptureRanges.Clear();
        foreach (ProjectScriptureRange scriptureRange in buildConfig.TrainingScriptureRanges)
        {
            buildDto.AdditionalInfo.TrainingScriptureRanges.Add(scriptureRange);
        }

        // Add the translation scripture ranges
        buildDto.AdditionalInfo.TranslationScriptureRanges.Clear();
        foreach (ProjectScriptureRange scriptureRange in buildConfig.TranslationScriptureRanges)
        {
            buildDto.AdditionalInfo.TranslationScriptureRanges.Add(scriptureRange);
        }

        // Add training data files
        buildDto.AdditionalInfo.TrainingDataFileIds.Clear();
        foreach (string trainingFileDataId in buildConfig.TrainingDataFiles)
        {
            buildDto.AdditionalInfo.TrainingDataFileIds.Add(trainingFileDataId);
        }

        return buildDto;
    }

    /// <summary>
    /// Ensures that the user has permission to access Serval and the project.
    /// </summary>
    /// <param name="curUserId">The current user identifier.</param>
    /// <param name="sfProjectId">The Scripture Forge project identifier.</param>
    /// <param name="isServalAdmin">If <c>true</c>, the current user is a Serval Administrator.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The project.</returns>
    /// <exception cref="DataNotFoundException">The project does not exist.</exception>
    /// <exception cref="ForbiddenException">
    /// The user does not have permission to access the Serval/Machine API.
    /// </exception>
    private async Task<SFProject> EnsureProjectPermissionAsync(
        string curUserId,
        string sfProjectId,
        bool isServalAdmin,
        CancellationToken cancellationToken
    )
    {
        // Load the project from the realtime service
        Attempt<SFProject> attempt = await realtimeService.TryGetSnapshotAsync<SFProject>(
            sfProjectId,
            cancellationToken
        );
        if (!attempt.TryResult(out SFProject? project))
        {
            throw new DataNotFoundException("The project does not exist.");
        }

        // If the user is not a serval admin, ensure that the user has permission to create drafts
        if (!isServalAdmin && !projectRights.HasRight(project, curUserId, SFProjectDomain.Drafts, Operation.Create))
        {
            throw new ForbiddenException();
        }

        // Return the project, in case the caller needs it
        return project;
    }

    /// <summary>
    /// Gets the SF-specific draft generation request identifier for a build by looking up the BuildProjectAsync event.
    /// </summary>
    /// <returns>The draft generation request identifier, or null if not found.</returns>
    private async Task<string?> GetDraftGenerationRequestIdForBuildAsync(string sfProjectId, string servalBuildId)
    {
        // BuildProjectAsync events serve as a record of what Serval build id corresponds to what draft generation
        // request id.
        const int lookupTimeframeDays = 14;
        DateTime startDate = DateTime.UtcNow.AddDays(-lookupTimeframeDays);
        QueryResults<EventMetric> buildProjectEvents = await eventMetricService.GetEventMetricsAsync(
            projectId: sfProjectId,
            scopes: [EventScope.Drafting],
            eventTypes: [nameof(MachineProjectService.BuildProjectAsync)],
            fromDate: startDate
        );
        EventMetric? buildEvent = buildProjectEvents.Results.FirstOrDefault(e => e.Result?.ToString() == servalBuildId);
        return buildEvent != null ? GetRequestIdFromEvent(buildEvent) : null;
    }

    private async Task<string> GetTranslationIdAsync(string sfProjectId)
    {
        // Load the project secret, so we can get the translation engine ID
        if (!(await projectSecrets.TryGetAsync(sfProjectId)).TryResult(out SFProjectSecret? projectSecret))
        {
            throw new DataNotFoundException("The project secret is missing");
        }

        return GetTranslationEngineId(projectSecret);
    }

    /// <summary>
    /// Maps a translation build to a Serval build DTO, including the scripture ranges from the event metrics.
    /// </summary>
    /// <param name="sfProjectId">The scripture forge project identifier.</param>
    /// <param name="translationBuild">The translation build from Serval.</param>
    /// <returns>The Serval build DTO.</returns>
    private async Task<ServalBuildDto> MapDtoAsync(string sfProjectId, TranslationBuild translationBuild)
    {
        // Get the event metrics for build configurations
        QueryResults<EventMetric> eventMetrics = await eventMetricService.GetEventMetricsAsync(
            sfProjectId,
            scopes: [EventScope.Drafting],
            eventTypes:
            [
                nameof(MachineProjectService.BuildProjectAsync),
                nameof(RetrievePreTranslationStatusAsync),
                nameof(StartPreTranslationBuildAsync),
            ]
        );

        return MapDto(sfProjectId, translationBuild, eventMetrics);
    }
}
