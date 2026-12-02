using System.Diagnostics;
using System.Net;
using DigitalPreservation.Utils;
using Storage.API.Fedora;
using Storage.API.Fedora.Model;

namespace Storage.API.Features.Import.Requests;

/// <summary>
/// Keeps a Fedora transaction alive while an import fills it, and marks it lost if Fedora no longer
/// has it. Fedora expires a transaction it hasn't heard about for 3 minutes.
/// </summary>
/// <remarks>
/// Its job ends when the commit starts. It used to poll the transaction every 30 minutes during the
/// commit, and cancel the commit PUT if Fedora said the transaction was gone (#350). That was
/// removed in #451 (RFC 010 T13): Fedora only says a transaction is gone once the commit has
/// finished, and by then the PUT has an answer of its own. A commit that runs past the load
/// balancer's idle cap gets a 504, and a broken connection is found by TCP keepalive; both reach
/// the handler's checks from #383, which wait for the transaction to finish and then verify the
/// commit. And past the transaction's 3-minute expiry the poll wasn't a quick check: its GET blocked
/// until the commit ended, as a second long request on the same path.
/// </remarks>
public sealed class FedoraTransactionMonitor(
    ILogger logger,
    IFedoraClient fedoraClient,
    Transaction tx,
    Stopwatch stopwatch)
{
    /// <summary>
    /// Sends the commit PUT. Nothing cancels it: it ends with Fedora's answer, the load balancer's
    /// 504, a connection error, or the Fedora client's own timeout, and the handler checks each.
    /// </summary>
    public async Task CommitTransaction()
    {
        tx.CommitStarted = true;
        await fedoraClient.CommitTransaction(tx, CancellationToken.None);
    }

    public async void MaintainTransactionState(object? state)
    {
        if (state != tx)
        {
            logger.LogError("(TX) (M) State passed to timer is not the transaction.");
            return;
        }

        var transactionId = tx.Location.GetSlug();

        // Nothing below may escape this method: it's a TimerCallback, so it has to stay async void,
        // and an exception escaping an async void terminates the process.
        try
        {
            if (tx.CommitStarted)
            {
                // The handler stops the timer before committing, but a tick can already be under
                // way. A keep-alive POST during the commit is answered 409 and means nothing (#383).
                logger.LogInformation("(TX) (M) Transaction {TransactionId} is being committed; no keep-alive needed.", transactionId);
                return;
            }

            logger.LogInformation("(TX) (M) Keeping transaction {TransactionId} alive after {ElapsedMilliseconds} ms",
                transactionId, stopwatch.ElapsedMilliseconds);
            await fedoraClient.KeepTransactionAlive(tx);
            var statusCode = tx.StatusCode;
            if (statusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            {
                // Fedora has expired or otherwise lost this transaction (issue #350) - most
                // likely during a stall long enough to pass its 3-minute session timeout. Record
                // it so the import loop can stop feeding a transaction that is already gone,
                // rather than reaching a commit whose outcome would then be undefined. Scoped to
                // 404/410 specifically (issue #383 review point 6), as the issue originally
                // asked: a transient 502/503/504 from the ALB on a single keep-alive is not
                // evidence the transaction itself is gone, and must not end a multi-hour import
                // over one blip.
                logger.LogWarning(
                    "(TX) (M) KeepTransactionAlive for transaction {TransactionId} returned {StatusCode}; the transaction appears to be lost.",
                    transactionId, (int)statusCode);
                tx.TransactionLost = true;
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "(TX) (M) Monitoring transaction {TransactionId} failed", transactionId);
        }
    }

    /// <summary>
    /// Whether a GET on the transaction means Fedora no longer has it - the only statuses that are
    /// a real answer, not just a failure of the GET itself or a status that still means "this
    /// transaction is live" (issue #383's third review, reading fcrepo's own source at 6.5.1: a GET
    /// answers 204 while the transaction hasn't passed its 3-minute expiry, then blocks - Fedora
    /// synchronizes the expiry check against the commit - until the commit finishes, and only then
    /// answers 404 or 410). Used by ExecuteImportJobHandler's WaitForTransactionToFinish and by
    /// ImportJobCommitReconciler, so the two can't drift apart on what counts as "finished".
    /// </summary>
    public static bool IsTransactionFinished(HttpStatusCode status) =>
        status is HttpStatusCode.NotFound or HttpStatusCode.Gone;
}
