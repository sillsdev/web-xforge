using System.Text.Json.Serialization;

namespace SIL.XForge.Scripture.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DraftingEngine
{
    Nmt,
    Echo,
    Llm,

    /// <summary>
    /// Sent by clients from before fast training could be combined with an engine. It is read as <see cref="Nmt"/>
    /// with <see cref="BuildConfig.FastTraining"/>.
    /// </summary>
    NmtWithFastTraining,
    NmtWithLlmPostProcessing,
}
