using System.Threading.Channels;

namespace Storage.API.Features.Import;

public interface IImportJobQueue
{
    ValueTask QueueRequest(string jobIdentifier, CancellationToken cancellationToken);
    ValueTask<string> DequeueRequest(CancellationToken cancellationToken);

    /// <summary>
    /// Puts a job back on the queue to be taken again after <paramref name="delay"/>: a job that has to
    /// wait for Fedora staging capacity (issue #461). Its first message is already gone.
    /// </summary>
    ValueTask RequeueRequest(string jobIdentifier, TimeSpan delay, CancellationToken cancellationToken);
}

/// <summary>
/// Basic implementation of import job running service using bounded queue for managing / processing
/// </summary>
/// <remarks>This is purely for demo purposes - this would likely use SQS </remarks>
public class InProcessImportJobQueue : IImportJobQueue
{
    private readonly Channel<string> queue;
    
    public InProcessImportJobQueue()
    {
        var options = new BoundedChannelOptions(10)
        {
            FullMode = BoundedChannelFullMode.Wait
        };

        queue = Channel.CreateBounded<string>(options);
    }
    
    public ValueTask QueueRequest(string jobIdentifier, CancellationToken cancellationToken)
        => queue.Writer.WriteAsync(jobIdentifier, cancellationToken);

    public ValueTask<string> DequeueRequest(CancellationToken cancellationToken)
        => queue.Reader.ReadAsync(cancellationToken);

    /// <summary>
    /// Writes the job back after the delay, without holding up the caller. If the process stops first,
    /// the job is failed at the next startup with every other job left waiting in this in-memory queue
    /// (ImportJobStartupExtensions).
    /// </summary>
    public ValueTask RequeueRequest(string jobIdentifier, TimeSpan delay, CancellationToken cancellationToken)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, cancellationToken);
                await queue.Writer.WriteAsync(jobIdentifier, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                // Stopping: see above.
            }
        }, CancellationToken.None);
        return ValueTask.CompletedTask;
    }
}
