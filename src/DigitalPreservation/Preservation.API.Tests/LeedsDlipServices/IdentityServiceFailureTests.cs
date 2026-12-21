using System.Net;
using DigitalPreservation.Common.Model;
using DigitalPreservation.Common.Model.Identity;
using LeedsDlipServices.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Preservation.API.Tests.LeedsDlipServices;

/// <summary>
/// Issue #589: a PID lookup that timed out was swallowed without a log line, and reported as a plain
/// failure the search then treated like "not found". A failure to answer must be logged, and reported
/// as UpstreamUnavailable; a 404 stays NotFound.
/// </summary>
public class IdentityServiceFailureTests
{
    private const int TimeoutMs = 200;

    private static (IdentityService Service, ListLogger Log) Build(HttpMessageHandler handler)
    {
        var log = new ListLogger();
        var service = new IdentityService(
            log,
            new HttpClient(handler, disposeHandler: false)
            {
                BaseAddress = new Uri("https://identity.example/"),
                Timeout = TimeSpan.FromMilliseconds(TimeoutMs)
            },
            Options.Create(new IdentityOptions
            {
                Root = new Uri("https://identity.example/"),
                ApiKeyHeader = "X-API-KEY",
                ApiKeyValue = "test-key",
                PreservationRoot = new Uri("https://preservation.example/"),
                TimeoutMs = TimeoutMs
            }));
        return (service, log);
    }

    private static SchemaAndValue Pid(string value) => new() { Schema = "pid", Value = value };

    [Fact]
    public async Task A_PID_Lookup_That_Times_Out_Is_Logged_And_Reported_As_Unavailable()
    {
        var (service, log) = Build(new Handler(delay: TimeSpan.FromSeconds(5)));

        var result = await service.GetIdentityBySchema(Pid("pdc7mlqc"), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be(ErrorCodes.UpstreamUnavailable);
        result.ErrorMessage.Should().Be($"Identity Service didn't answer id=pdc7mlqc within {TimeoutMs} ms");
        log.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning && e.Message == result.ErrorMessage);
    }

    [Fact]
    public async Task A_CatIrn_Lookup_That_Times_Out_Is_Reported_The_Same_Way()
    {
        var (service, log) = Build(new Handler(delay: TimeSpan.FromSeconds(5)));

        var result = await service.GetIdentityByCatIrn("1000008", CancellationToken.None);

        result.ErrorCode.Should().Be(ErrorCodes.UpstreamUnavailable);
        result.ErrorMessage.Should().Contain("didn't answer catirn=1000008");
        log.Entries.Should().Contain(e => e.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task A_Server_Error_Is_Reported_As_Unavailable_And_Logged()
    {
        var (service, log) = Build(new Handler(status: HttpStatusCode.ServiceUnavailable));

        var result = await service.GetIdentityBySchema(Pid("pdc7mlqc"), CancellationToken.None);

        result.ErrorCode.Should().Be(ErrorCodes.UpstreamUnavailable);
        log.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning && e.Message.Contains("ServiceUnavailable"));
    }

    [Fact]
    public async Task A_404_Is_Still_NotFound_And_Logged_Quietly()
    {
        var (service, log) = Build(new Handler(status: HttpStatusCode.NotFound));

        var result = await service.GetIdentityBySchema(Pid("not-a-pid"), CancellationToken.None);

        result.ErrorCode.Should().Be(ErrorCodes.NotFound);
        log.Entries.Should().OnlyContain(e => e.Level < LogLevel.Warning);
    }

    [Fact]
    public async Task The_Callers_Own_Cancellation_Is_Not_Reported_As_A_Timeout()
    {
        var (service, _) = Build(new Handler(delay: TimeSpan.FromSeconds(5)));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(20));

        var result = await service.GetIdentityBySchema(Pid("pdc7mlqc"), cts.Token);

        result.ErrorCode.Should().NotBe(ErrorCodes.UpstreamUnavailable);
    }

    private sealed class Handler(TimeSpan? delay = null, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (delay.HasValue)
            {
                await Task.Delay(delay.Value, cancellationToken);
            }
            return new HttpResponseMessage(status) { ReasonPhrase = status.ToString() };
        }
    }

    private sealed class ListLogger : ILogger<IdentityService>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, formatter(state, exception)));
    }
}
