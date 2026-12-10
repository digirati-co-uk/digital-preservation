using System.Text.Json.Serialization;

using DigitalPreservation.Common.Model.Import;

namespace DigitalPreservation.Common.Model.PipelineApi;

public class ProcessPipelineResult : Resource
{
    [JsonPropertyOrder(2)]
    [JsonPropertyName("type")]
    public override string Type { get; set; } = nameof(ProcessPipelineResult);

    [JsonPropertyOrder(3)]
    [JsonPropertyName("jobId")]
    public string? JobId { get; set; }

    /// <summary>
    /// A list of errors encountered. These are error objects, not strings. 
    /// </summary>
    [JsonPropertyName("errors")]
    [JsonPropertyOrder(700)]
    public Error[]? Errors { get; set; }

    /// <summary>
    /// One of PipelineJobStates
    /// </summary>
    [JsonPropertyName("status")]
    [JsonPropertyOrder(520)]
    public required string Status { get; set; }


    /// <summary>
    /// Timestamp indicating when the API finished processing the job. Will be null/missing until then.
    /// </summary>
    [JsonPropertyName("dateBegun")]
    [JsonPropertyOrder(611)]
    public DateTime? DateBegun { get; set; }

    /// <summary>
    /// Timestamp indicating when the API finished processing the job. Will be null/missing until then.
    /// </summary>
    [JsonPropertyName("dateFinished")]
    [JsonPropertyOrder(610)]
    public DateTime? DateFinished { get; set; }


    /// <summary>
    /// Explicitly included for convenience; the deposit the job was started from.
    /// </summary>
    [JsonPropertyName("deposit")]
    [JsonPropertyOrder(100)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Deposit { get; set; }

    /// <summary>
    /// Also included for convenience, the repository object the changes specified in the job are being applied to
    /// </summary>
    [JsonPropertyName("archivalGroupName")]
    [JsonPropertyOrder(510)]
    public string? ArchivalGroupName { get; set; }

    [JsonPropertyOrder(511)]
    [JsonPropertyName("runUser")]
    public string? RunUser { get; set; }

    [JsonPropertyOrder(512)]
    [JsonPropertyName("cleanupProcessJob")]
    public bool CleanupProcessJob { get; set; } = false;

    [JsonPropertyOrder(513)]
    [JsonPropertyName("virusDefinition")]
    public string? VirusDefinition { get; set; }

    /// <summary>
    /// The files in the deposit that had a virus recorded against them when this run finished,
    /// with what was found (#551): this run's detections, and any already recorded by an earlier
    /// run or the deposit's own METS. Absent when there are none. A run that finds a virus still
    /// ends <c>completed</c>: the scan worked. So a caller polling for <c>completed</c> reads this
    /// as well.
    /// </summary>
    [JsonPropertyOrder(521)]
    [JsonPropertyName("infected")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<InfectedFile>? Infected { get; set; }

}
