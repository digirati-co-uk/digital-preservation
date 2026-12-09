namespace Preservation.API.Data.Entities;

/// <summary>
/// Someone's decision that a file in a deposit, in which the virus scan found something, is to be
/// preserved as it is (#551). An import job that would add or patch an infected file is refused
/// unless there is a row here for that file and that detection.
/// <para>
/// The row is the record of the decision and is never removed: a deposit is archived, but the data
/// about it is kept.
/// </para>
/// </summary>
public class InfectedFileAcknowledgement
{
    public int Id { get; set; }

    /// <summary>The deposit's minted id.</summary>
    public required string Deposit { get; set; }

    /// <summary>The file's path in the deposit, such as <c>objects/thesis.pdf</c>.</summary>
    public required string Path { get; set; }

    /// <summary>
    /// What the scan had found when this was acknowledged. Part of what is acknowledged: a later
    /// scan that finds something else in the same file isn't covered. Empty when the scan named
    /// nothing.
    /// </summary>
    public required string VirusFound { get; set; }

    /// <summary>
    /// The file's SHA-256 when this was acknowledged. Part of what is acknowledged: different
    /// content at the same path isn't covered, whatever is found in it. Empty when the platform
    /// had no single digest for the file.
    /// </summary>
    public required string Digest { get; set; }

    /// <summary>The caller identity that acknowledged it.</summary>
    public required string AcknowledgedBy { get; set; }

    public DateTime Acknowledged { get; set; }
}
