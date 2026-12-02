using System.Diagnostics;
using System.Net;
using FakeItEasy;
using Microsoft.Extensions.Logging.Abstractions;
using Storage.API.Fedora;
using Storage.API.Fedora.Model;
using Storage.API.Features.Import.Requests;

namespace Storage.API.Tests.Features.Import;

/// <summary>
/// MaintainTransactionState is a TimerCallback, so it has to stay async void - and an exception
/// escaping an async void method terminates the whole process (#250). It keeps the transaction
/// alive until the commit starts, and does nothing after that (#451).
/// </summary>
public class FedoraTransactionMonitorTests
{
    private static Transaction MakeTransaction() => new()
    {
        Location = new Uri("https://fedora.test/rest/tx/abc123")
    };

    [Fact]
    public void MaintainTransactionState_Does_Not_Throw_When_KeepTransactionAlive_Fails_And_Commit_Has_Not_Started()
    {
        var fedoraClient = A.Fake<IFedoraClient>();
        var tx = MakeTransaction();
        tx.CommitStarted = false;
        A.CallTo(() => fedoraClient.KeepTransactionAlive(tx)).Throws(new InvalidOperationException("boom"));
        var monitor = new FedoraTransactionMonitor(NullLogger.Instance, fedoraClient, tx, Stopwatch.StartNew());

        var act = () => monitor.MaintainTransactionState(tx);

        act.Should().NotThrow();
    }

    /// <summary>
    /// Issue #350: a lost transaction was previously only visible in the logs. Recording it on the
    /// transaction itself is what lets ExecuteImportJobHandler's loop notice and stop feeding it,
    /// rather than reaching a commit whose outcome would then be undefined.
    /// </summary>
    [Fact]
    public async Task MaintainTransactionState_Marks_The_Transaction_Lost_When_KeepTransactionAlive_Returns_NonSuccess()
    {
        var fedoraClient = A.Fake<IFedoraClient>();
        var tx = MakeTransaction();
        tx.CommitStarted = false;
        A.CallTo(() => fedoraClient.KeepTransactionAlive(tx))
            .Invokes(() => tx.StatusCode = HttpStatusCode.NotFound)
            .Returns(Task.CompletedTask);
        var monitor = new FedoraTransactionMonitor(NullLogger.Instance, fedoraClient, tx, Stopwatch.StartNew());

        monitor.MaintainTransactionState(tx);
        await WaitUntilAsync(() => tx.TransactionLost, TimeSpan.FromSeconds(2));

        tx.TransactionLost.Should().BeTrue();
    }

    [Fact]
    public async Task MaintainTransactionState_Does_Not_Mark_The_Transaction_Lost_When_KeepTransactionAlive_Succeeds()
    {
        var fedoraClient = A.Fake<IFedoraClient>();
        var tx = MakeTransaction();
        tx.CommitStarted = false;
        A.CallTo(() => fedoraClient.KeepTransactionAlive(tx))
            .Invokes(() => tx.StatusCode = HttpStatusCode.NoContent)
            .Returns(Task.CompletedTask);
        var monitor = new FedoraTransactionMonitor(NullLogger.Instance, fedoraClient, tx, Stopwatch.StartNew());

        monitor.MaintainTransactionState(tx);
        await Task.Delay(TimeSpan.FromMilliseconds(200), TestContext.Current.CancellationToken);

        tx.TransactionLost.Should().BeFalse();
    }

    [Fact]
    public void MaintainTransactionState_Does_Not_Throw_When_The_Timer_State_Is_Not_The_Transaction()
    {
        var fedoraClient = A.Fake<IFedoraClient>();
        var tx = MakeTransaction();
        var monitor = new FedoraTransactionMonitor(NullLogger.Instance, fedoraClient, tx, Stopwatch.StartNew());

        var act = () => monitor.MaintainTransactionState(new object());

        act.Should().NotThrow();
    }

    /// <summary>
    /// #451 (RFC 010 T13): once the commit has started, a tick neither keeps the transaction alive
    /// nor polls it. A keep-alive POST during the commit is answered 409 (#383 review point 1), and
    /// the poll that used to run here blocked until the commit ended and could cancel the PUT.
    /// </summary>
    [Fact]
    public async Task Nothing_Is_Sent_To_Fedora_Once_The_Commit_Has_Started()
    {
        var fedoraClient = A.Fake<IFedoraClient>();
        var tx = MakeTransaction();
        tx.CommitStarted = true;
        var monitor = new FedoraTransactionMonitor(NullLogger.Instance, fedoraClient, tx, Stopwatch.StartNew());

        monitor.MaintainTransactionState(tx);
        await Task.Delay(TimeSpan.FromMilliseconds(200), TestContext.Current.CancellationToken);

        A.CallTo(fedoraClient).MustNotHaveHappened();
        tx.TransactionLost.Should().BeFalse();
    }

    [Fact]
    public async Task Committing_Marks_The_Commit_Started_And_Sends_It_With_Nothing_To_Cancel_It()
    {
        var fedoraClient = A.Fake<IFedoraClient>();
        var tx = MakeTransaction();
        var monitor = new FedoraTransactionMonitor(NullLogger.Instance, fedoraClient, tx, Stopwatch.StartNew());

        await monitor.CommitTransaction();

        tx.CommitStarted.Should().BeTrue();
        A.CallTo(() => fedoraClient.CommitTransaction(tx, A<CancellationToken>.That.Matches(token => !token.CanBeCanceled)))
            .MustHaveHappenedOnceExactly();
    }

    /// <summary>
    /// Issue #383 review point 6: the issue scoped a lost transaction to 404/410. The previous
    /// version flagged it on any non-2xx, so a transient 502/503/504 from the ALB on a single
    /// pre-commit keep-alive would have ended a multi-hour import over one blip.
    /// </summary>
    [Theory]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.GatewayTimeout)]
    public async Task A_Transient_Error_Before_Commit_Does_Not_Mark_The_Transaction_Lost(HttpStatusCode transientStatus)
    {
        var fedoraClient = A.Fake<IFedoraClient>();
        var tx = MakeTransaction();
        tx.CommitStarted = false;
        A.CallTo(() => fedoraClient.KeepTransactionAlive(tx))
            .Invokes(() => tx.StatusCode = transientStatus)
            .Returns(Task.CompletedTask);
        var monitor = new FedoraTransactionMonitor(NullLogger.Instance, fedoraClient, tx, Stopwatch.StartNew());

        monitor.MaintainTransactionState(tx);
        await Task.Delay(TimeSpan.FromMilliseconds(200), TestContext.Current.CancellationToken);

        tx.TransactionLost.Should().BeFalse();
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }
    }
}
