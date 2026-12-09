using System.Text.Json.Serialization;

namespace DigitalPreservation.Common.Model.Import;

/// <summary>
/// A file in a deposit in which the virus scan found something (#551). Listed on a diff import
/// job, for the binaries it would add or patch; on a finished pipeline job; and as the deposit's
/// acknowledgements, which are also what a caller posts to make one.
/// </summary>
public class InfectedFile
{
    /// <summary>
    /// The binary this file would become in the repository. On an import job only; a pipeline job
    /// has no Archival Group to place it in.
    /// </summary>
    [JsonPropertyName("id")]
    [JsonPropertyOrder(1)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Uri? Id { get; set; }

    /// <summary>The file's path in the deposit, such as <c>objects/thesis.pdf</c>.</summary>
    [JsonPropertyName("path")]
    [JsonPropertyOrder(2)]
    public required string Path { get; set; }

    /// <summary>What the scan found, as ClamAV names it.</summary>
    [JsonPropertyName("virusFound")]
    [JsonPropertyOrder(3)]
    public string? VirusFound { get; set; }

    /// <summary>
    /// The file's SHA-256. An acknowledgement is of this content: the same path with different
    /// content, even with the same thing found in it, has to be acknowledged again.
    /// </summary>
    [JsonPropertyName("digest")]
    [JsonPropertyOrder(4)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Digest { get; set; }

    /// <summary>
    /// Who acknowledged that this file is to be preserved as it is, and when. Absent when nobody
    /// has: an import job that would preserve the file is then refused.
    /// </summary>
    [JsonPropertyName("acknowledgedBy")]
    [JsonPropertyOrder(5)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Uri? AcknowledgedBy { get; set; }

    [JsonPropertyName("acknowledged")]
    [JsonPropertyOrder(6)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? Acknowledged { get; set; }

    public override string ToString() => VirusFound is { Length: > 0 } ? $"{Path} ({VirusFound})" : Path;
}
