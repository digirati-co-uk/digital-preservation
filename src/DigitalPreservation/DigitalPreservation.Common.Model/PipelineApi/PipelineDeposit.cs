
using DigitalPreservation.Common.Model.Import;

namespace DigitalPreservation.Common.Model.PipelineApi;
public class PipelineDeposit
{
    public required string Id { get; set; }
    public string? DepositId { get; set; }
    public string? Status { get; set; }
    public string? RunUser { get; set; }
    public string? Errors { get; set; }

    /// <summary>
    /// Sent with a terminal status: the files in which this run's virus scan found something
    /// (#551). Null or empty when it found nothing, or didn't scan.
    /// </summary>
    public List<InfectedFile>? Infected { get; set; }
}
