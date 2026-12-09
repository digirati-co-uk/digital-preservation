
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
    /// Sent with a terminal status: the files in the deposit that have a virus recorded against
    /// them when the run finishes (#551). That is what this run's scan found, and also any
    /// detection already recorded by an earlier run or by the deposit's own METS for a file this
    /// run didn't scan again. Null or empty when there are none.
    /// </summary>
    public List<InfectedFile>? Infected { get; set; }
}
