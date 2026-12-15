using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using SIL.XForge.Scripture.Services;

namespace SIL.XForge.Scripture.Models;

/// <summary>
/// A build configuration to run on Serval.
/// </summary>
/// <remarks>
/// If you add any additional properties, you must update
/// <see cref="BuildConfigJsonConverter.WriteJson(JsonWriter, BuildConfig?, JsonSerializer)" />.
/// </remarks>
[JsonConverter(typeof(BuildConfigJsonConverter))]
public class BuildConfig
{
    /// <summary>
    /// Gets or sets the DataIds of the files to use for training.
    /// </summary>
    /// <value>The DataIds of the files to use as for training.</value>
    public HashSet<string> TrainingDataFiles { get; set; } = [];

    /// <summary>
    /// Gets or sets the DataIds of all the training data files that were available to choose from for this build.
    /// </summary>
    /// <value>The DataIds of the files that were offered to the user, of which <see cref="TrainingDataFiles" /> is the
    /// selected subset. <c>null</c> if the client did not report the available files.</value>
    /// <remarks>
    /// When provided, this is persisted to <see cref="DraftConfig.LastAvailableTrainingDataFiles" /> so that a later
    /// build can tell newly added files apart from files the user deliberately deselected.
    /// </remarks>
    public HashSet<string>? AvailableTrainingDataFiles { get; set; }

    /// <summary>
    /// Gets or sets the per-project books and chapters to use for training.
    /// </summary>
    /// <value>
    /// A list containing the project identifiers and scripture ranges.
    /// </value>
    public HashSet<ProjectScriptureRange> TrainingScriptureRanges { get; set; } = [];

    /// <summary>
    /// Gets or sets the per-project books and chapters to use for translation.
    /// </summary>
    /// <value>
    /// A list containing the project identifiers and scripture ranges.
    /// </value>
    public HashSet<ProjectScriptureRange> TranslationScriptureRanges { get; set; } = [];

    /// <summary>
    /// Gets or sets the project identifier.
    /// </summary>
    /// <value>The Scripture Forge project identifier.</value>
    public string ProjectId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value that configures the Serval build to run with a minimum number of steps.
    /// </summary>
    /// <value><c>true</c> if we are performing a fast training build; otherwise, <c>false</c>.</value>
    /// <remarks>
    /// A fast training build will be very inaccurate. Only use this value if you are testing or debugging.
    /// It applies to the engines that train a model (<see cref="DraftingEngine.Nmt"/> and
    /// <see cref="DraftingEngine.NmtWithLlmPostProcessing"/>), and is ignored for the others.
    /// </remarks>
    public bool FastTraining { get; set; }

    /// <summary>
    /// Gets or sets a value that configures the Serval build to use a cheaper LLM than the one Serval would choose.
    /// </summary>
    /// <value><c>true</c> if the build uses the cheaper LLM; otherwise, <c>false</c>.</value>
    /// <remarks>
    /// Only use this value if you are testing or debugging. It applies to the engines that use an LLM
    /// (<see cref="DraftingEngine.Llm"/> and <see cref="DraftingEngine.NmtWithLlmPostProcessing"/>), and is ignored
    /// for the others.
    /// </remarks>
    public bool UseCheaperLlm { get; set; }

    /// <summary>
    /// Gets or sets a value that configures the Serval build to use the Echo translation engine
    /// </summary>
    /// <value><c>true</c> if we are using the echo translation engine; otherwise, <c>false</c>.</value>
    /// <remarks>
    /// A build made using echo will just echo the source text. Only use this value if you are testing or debugging.
    /// </remarks>
    [Obsolete("Use DraftingEngine instead. Deprecated 2026-11.")]
    public bool UseEcho { get; set; }

    /// <summary>
    /// Gets or sets a value that specifies whether to send an email when the build is finished.
    /// </summary>
    /// <value><c>true</c> if we are sending an email when the build finishes; otherwise, <c>false</c>.</value>
    public bool SendEmailOnBuildFinished { get; set; }

    /// <summary>
    /// Gets or sets the currently selected drafting engine to use by default for the next build.
    /// </summary>
    /// <value>The drafting engine selected for this build.</value>
    /// <remarks>See <see cref="DraftingEngine"/> for valid values.</remarks>
    public DraftingEngine DraftingEngine { get; set; } = DraftingEngine.Nmt;
}
