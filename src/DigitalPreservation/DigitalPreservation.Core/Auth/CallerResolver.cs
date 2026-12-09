using System.Security.Claims;
using Microsoft.Identity.Web;

namespace DigitalPreservation.Core.Auth;

/// <summary>
/// Resolves the full calling identity for the <c>/whoami</c> endpoint (RFC-0001 §9.1). Pure — takes
/// the claims, the (self-asserted) <c>X-Client-Identity</c> header value, the <see cref="IClientDirectory"/>
/// allow-list and the API's default working bucket, and returns what the API would attribute the call to.
/// Mirrors the dual-mode logic in <see cref="AuthFilterIdentifier"/> (token-resolved preferred, header fallback).
/// </summary>
public static class CallerResolver
{
    public const string SourceUser = "user";
    public const string SourceToken = "token";
    public const string SourceHeaderFallback = "header-fallback";
    public const string SourceUnknown = "unknown";

    /// <param name="requireKnownCaller">
    /// <c>FeatureFlags:RequireKnownCaller</c> (RFC-0001 Phase 4, issue #293): when true the header is
    /// ignored, as <see cref="AuthFilterIdentifier"/> ignores it, so an unknown machine resolves to
    /// <c>unknown</c> rather than <c>header-fallback</c>.
    /// </param>
    public static WhoAmIResult Resolve(
        ClaimsPrincipal user, string? clientIdentityHeader, IClientDirectory? clients, string defaultBucket,
        bool requireKnownCaller = false)
    {
        var appId = user.FindFirst("azp")?.Value ?? user.FindFirst("appid")?.Value;
        var hasCallerPermission = user.HasCallerPermission();

        // Single source of truth for bucket routing, shared with deposit creation - what /whoami
        // reports is what CreateDeposit does.
        var depositBucket = ResolveDepositBucket(user, clients) ?? defaultBucket;

        // 1. Human (delegated) caller — the same predicate AuthFilterIdentifier uses, so /whoami
        // mirrors attribution. Covers v2.0 (preferred_username) and v1.0 (upn/unique_name) token
        // shapes, and is not fooled by the "Name" claim the filter injects for machine callers.
        if (user.IsHumanCaller())
        {
            return new WhoAmIResult
            {
                Name = user.GetDisplayName() ?? HumanName(user) ?? "user",
                Source = SourceUser,
                AppId = appId,
                DepositBucket = depositBucket,
                HasCallerPermission = hasCallerPermission
            };
        }

        // 2. Machine caller resolved from the signed token (trustworthy).
        if (clients != null && clients.TryResolve(appId, out var profile))
        {
            return new WhoAmIResult
            {
                Name = profile.Name,
                Source = SourceToken,
                AppId = appId,
                DepositBucket = depositBucket,
                HasCallerPermission = hasCallerPermission
            };
        }

        // 3. Machine caller falling back to the self-asserted header (RFC-0001 Phase 0 dual mode).
        if (!requireKnownCaller && !string.IsNullOrEmpty(clientIdentityHeader))
        {
            return new WhoAmIResult
            {
                Name = clientIdentityHeader,
                Source = SourceHeaderFallback,
                AppId = appId,
                DepositBucket = depositBucket,
                HasCallerPermission = hasCallerPermission
            };
        }

        // 4. Unknown caller.
        return new WhoAmIResult
        {
            Name = "unknown",
            Source = SourceUnknown,
            AppId = appId,
            DepositBucket = null,
            HasCallerPermission = hasCallerPermission
        };
    }

    /// <summary>
    /// The deposit bucket override for the calling identity, or null when the caller's deposits
    /// belong in the default working bucket (RFC-0001 §8). Only a machine caller resolved from
    /// the SIGNED token (<c>azp</c>/<c>appid</c> found in <c>KnownClients</c>) is routed to a
    /// profile bucket — a human user, or a machine identified only by the self-asserted
    /// <c>X-Client-Identity</c> header, always gets the default, so the spoofable header can
    /// never steer deposits into another caller's bucket.
    /// </summary>
    public static string? ResolveDepositBucket(ClaimsPrincipal user, IClientDirectory? clients)
    {
        if (user.IsHumanCaller())
        {
            return null;
        }

        var appId = user.FindFirst("azp")?.Value ?? user.FindFirst("appid")?.Value;
        return clients != null && clients.TryResolve(appId, out var profile)
            ? profile.DepositBucket
            : null;
    }

    /// <summary>
    /// Whether the calling identity may acknowledge, for preservation, a file in which the virus
    /// scan found something (#551). A person may: they are shown the files and asked. A machine caller may only if it is
    /// resolved from the SIGNED token and its <c>KnownClients</c> entry has
    /// <see cref="ClientProfile.AllowInfectedFiles"/>. Every other caller may not: a known client
    /// with no such setting, an unknown machine, or one identified only by the self-asserted
    /// <c>X-Client-Identity</c> header. Being allowed is not enough on its own: each file still
    /// has to be acknowledged, by name, before an import job that includes it will run.
    /// </summary>
    public static bool MayPreserveInfectedFiles(ClaimsPrincipal user, IClientDirectory? clients)
    {
        if (user.IsHumanCaller())
        {
            return true;
        }

        var appId = user.FindFirst("azp")?.Value ?? user.FindFirst("appid")?.Value;
        return clients != null && clients.TryResolve(appId, out var profile) && profile.AllowInfectedFiles;
    }

    /// <summary>The user-identifying claim value for a human caller, across v2.0 and v1.0 token shapes.</summary>
    private static string? HumanName(ClaimsPrincipal user) =>
        user.FindFirstValue("preferred_username")
        ?? user.FindFirstValue(ClaimTypes.Upn)
        ?? user.FindFirstValue("upn")
        ?? user.FindFirstValue(ClaimTypes.Name)
        ?? user.FindFirstValue("unique_name");
}
