using System.Net.Http.Json;
using DigitalPreservation.Common.Model;
using DigitalPreservation.Common.Model.Identity;
using DigitalPreservation.Common.Model.Results;
using DigitalPreservation.Utils;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LeedsDlipServices.Identity;

public class IdentityService(
    ILogger<IdentityService> logger,
    HttpClient httpClient,
    IOptions<IdentityOptions> options) : IIdentityService
{
    const string ApiPrefix = "/api/v1/";
    private const string MessageTemplate = "{Message}";
    private readonly IdentityOptions identityOptions = options.Value;
    
    public string MintIdentity(string resourceType, Uri? equivalent = null)
    {
        return Identifiable.Generate(12, true);
    }

    private async Task<Result<IdentityRecord>> GetSingleIdentityFromSchemaQuery(
        string schema, string q, CancellationToken cancellationToken)
    {
        if (schema == "id" || schema == "pid")
        {
            return await GetIdentityDirect(q, cancellationToken);
        }
        try
        {
            var uri = new Uri($"{ApiPrefix}ids?q={Uri.EscapeDataString(q)}&s={Uri.EscapeDataString(schema)}", UriKind.Relative);
            logger.LogInformation("Calling identity Service for {Uri}", uri);
            var response = await httpClient.GetAsync(uri, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                var queryResult = await response.Content.ReadFromJsonAsync<QueryResult>(cancellationToken: cancellationToken);
                if (queryResult == null)
                {
                    return Result.FailNotNull<IdentityRecord>(ErrorCodes.UnknownError, "Unable to deserialize IdentityRecord response");
                }
                if (queryResult.Results == null || queryResult.Results.Count == 0)
                {
                    return Result.FailNotNull<IdentityRecord>(ErrorCodes.NotFound, $"No Identity record found for {schema}={q}");
                }
                if (queryResult.Results.Count > 1)
                {
                    return Result.FailNotNull<IdentityRecord>(ErrorCodes.UnknownError, $"Multiple results ({queryResult.Results.Count}) found for {schema}={q}");
                }
                var identityRecord = queryResult.Results[0];
                var mutated = Mutate(identityRecord);
                return Result.OkNotNull(mutated);
                
            }

            return NotAnswered(response, $"{schema}={q}");
        }
        catch (Exception e)
        {
            return Failed(e, $"{schema}={q}", cancellationToken);
        }
    }

    private async Task<Result<IdentityRecord>> GetIdentityDirect(string pid, CancellationToken cancellationToken)
    {
        try
        {
            var uri = new Uri($"{ApiPrefix}ids/{Uri.EscapeDataString(pid)}", UriKind.Relative);
            var response = await httpClient.GetAsync(uri, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                var identityRecord = await response.Content.ReadFromJsonAsync<IdentityRecord>(cancellationToken: cancellationToken);
                if (identityRecord == null)
                {
                    return Result.FailNotNull<IdentityRecord>(ErrorCodes.UnknownError, "Unable to find or deserialize IdentityRecord response");
                }
                var mutated = Mutate(identityRecord);
                return Result.OkNotNull(mutated);
                
            }

            return NotAnswered(response, $"id={pid}");
        }
        catch (Exception e)
        {
            return Failed(e, $"id={pid}", cancellationToken);
        }
    }

    /// <summary>
    /// A response that isn't a success. A 404 is the ordinary answer for a value that isn't of that kind
    /// (a search tries a PID, then a CatIRN), so it's logged quietly. A 5xx means the identity service
    /// couldn't answer, and is reported as UpstreamUnavailable, so a caller doesn't take it for "no such
    /// identifier" (issue #589).
    /// </summary>
    private Result<IdentityRecord> NotAnswered(HttpResponseMessage response, string what)
    {
        var status = (int)response.StatusCode;
        var message = $"Identity Service returned {response.StatusCode} for {what}, {response.ReasonPhrase ?? "(no reason given)"}";
        if (status == 404)
        {
            if (logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation(MessageTemplate, message);
            }
            return Result.FailNotNull<IdentityRecord>(ErrorCodes.NotFound, message);
        }
        logger.LogWarning(MessageTemplate, message);
        var errorCode = status >= 500 ? ErrorCodes.UpstreamUnavailable : ErrorCodes.GetErrorCode(status);
        return Result.FailNotNull<IdentityRecord>(errorCode, message);
    }

    /// <summary>
    /// A call that threw. A timeout (HttpClient's, not the caller's cancellation) or a connection
    /// failure means the identity service didn't answer: logged, and reported as UpstreamUnavailable
    /// (issue #589, where a 5-second timeout on a PID lookup was swallowed, and the search showed
    /// "0 results").
    /// </summary>
    private Result<IdentityRecord> Failed(Exception e, string what, CancellationToken cancellationToken)
    {
        if (e is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            var timedOut = $"Identity Service didn't answer {what} within {identityOptions.TimeoutMs} ms";
            logger.LogWarning(MessageTemplate, timedOut);
            return Result.FailNotNull<IdentityRecord>(ErrorCodes.UpstreamUnavailable, timedOut);
        }
        if (e is HttpRequestException)
        {
            var unreachable = $"Identity Service couldn't be reached for {what}: {e.Message}";
            logger.LogWarning(e, MessageTemplate, unreachable);
            return Result.FailNotNull<IdentityRecord>(ErrorCodes.UpstreamUnavailable, unreachable);
        }
        logger.LogError(e, "Identity Service call for {What} failed", what);
        return Result.FailNotNull<IdentityRecord>(ErrorCodes.UnknownError, e.Message);
    }

    private IdentityRecord Mutate(IdentityRecord identityFromService)
    {
        var mutated = identityFromService.Clone();
        var repositoryPath = identityFromService.RepositoryUri!.AbsolutePath;
        if (identityOptions.AlternativeCollectionsContainer.HasText())
        {
            repositoryPath =
                repositoryPath.ReplaceFirst("/cc/", $"/{identityOptions.AlternativeCollectionsContainer}/");
        }
        mutated.RepositoryUri = new Uri(identityOptions.PreservationRoot, repositoryPath);
        return mutated;
    }

    public async Task<Result<IdentityRecord>> GetIdentityBySchema(SchemaAndValue schemaAndValue, CancellationToken cancellationToken)
    {
        var result = await GetSingleIdentityFromSchemaQuery(schemaAndValue.Schema, schemaAndValue.Value, cancellationToken);
        return result;
    }


    public async Task<Result<IdentityRecord>> GetIdentityByCatIrn(string catIrn, CancellationToken cancellationToken)
    {
        var result = await GetSingleIdentityFromSchemaQuery(SchemaAndValue.SchemaCatIrn, catIrn, cancellationToken);
        return result;
    }

    public async Task<Result<IdentityRecord>> GetIdentityByArchivalGroup(Uri archivalGroupUri, CancellationToken cancellationToken)
    {
        var result = await GetSingleIdentityFromSchemaQuery(SchemaAndValue.SchemaArchivalGroupUri, archivalGroupUri.ToString(), cancellationToken);
        return result;
    }
}