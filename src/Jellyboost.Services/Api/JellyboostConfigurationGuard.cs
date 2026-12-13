using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;

namespace Jellyboost.Services.Api;

/// <summary>
/// Upstream's <c>GET /System/Configuration/{key}</c> answers any signed-in user, and the Jellyboost named configurations hold
/// secrets (the jellyboost-grab token and its file, the TMDB token). This filter refuses (403) every <c>jellyboost-*</c> key to
/// whoever <see cref="Policies.RequiresElevation"/> refuses, as upstream already does for writing them. Only the Jellyboost
/// dashboard pages read these keys. Upstream's keys, and the route itself, are untouched.
/// Registered as a global MVC filter, so the upstream controller is not touched.
/// </summary>
public sealed class JellyboostConfigurationGuard : IAsyncAuthorizationFilter
{
    /// <summary>The prefix of every named configuration Jellyboost registers.</summary>
    public const string KeyPrefix = "jellyboost-";

    private readonly IAuthorizationService _authorization;

    /// <summary>Initializes a new instance of the <see cref="JellyboostConfigurationGuard"/> class.</summary>
    /// <param name="authorization">The authorization service.</param>
    public JellyboostConfigurationGuard(IAuthorizationService authorization) => _authorization = authorization;

    /// <summary>Whether a named configuration key is a Jellyboost one (keys are matched without regard to case, as the store does).</summary>
    /// <param name="key">The key.</param>
    /// <returns>Whether.</returns>
    public static bool IsJellyboostKey(string? key) => key is not null && key.Trim().StartsWith(KeyPrefix, StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc />
    public async Task OnAuthorizationAsync(AuthorizationFilterContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.ActionDescriptor is not ControllerActionDescriptor { ControllerName: "Configuration", ActionName: "GetNamedConfiguration" }
            || !IsJellyboostKey(context.RouteData.Values["key"]?.ToString()))
        {
            return;
        }

        var allowed = await _authorization.AuthorizeAsync(context.HttpContext.User, Policies.RequiresElevation).ConfigureAwait(false);
        if (!allowed.Succeeded)
        {
            context.Result = new ForbidResult();
        }
    }

    /// <summary>Adds the guard to MVC's global filters, once whatever the number of registrations.</summary>
    internal sealed class Setup : IConfigureOptions<MvcOptions>
    {
        /// <inheritdoc />
        public void Configure(MvcOptions options) => options.Filters.AddService<JellyboostConfigurationGuard>();
    }
}
