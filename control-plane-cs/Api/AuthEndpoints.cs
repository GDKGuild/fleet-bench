using System.Security.Claims;
using FleetBench.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Antiforgery;

namespace FleetBench.Api;

public static class AuthEndpoints
{
    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/antiforgery", (HttpContext context, IAntiforgery antiforgery) =>
        {
            var tokens = antiforgery.GetAndStoreTokens(context);
            return Results.Ok(new { token = tokens.RequestToken });
        }).AllowAnonymous();

        app.MapPost("/auth/login", async (
            LoginRequest request,
            OperatorAuth auth,
            LoginRateLimiter limiter,
            HttpContext context) =>
        {
            if (!auth.Verify(request.Username, request.Password))
            {
                return Results.Unauthorized();
            }

            limiter.Clear(LoginRateLimiter.KeyFor(context));
            var identity = new ClaimsIdentity(
                [new Claim(ClaimTypes.Name, auth.Username)],
                CookieAuthenticationDefaults.AuthenticationScheme);
            await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));
            return Results.NoContent();
        })
        .AddEndpointFilter<AntiforgeryFilter>()
        .AddEndpointFilter<LoginRateLimitFilter>()
        .AllowAnonymous();

        app.MapPost("/auth/logout", async (HttpContext context) =>
        {
            await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.NoContent();
        })
        .AddEndpointFilter<AntiforgeryFilter>()
        .RequireAuthorization();

        app.MapGet("/auth/me", (HttpContext context) =>
            Results.Ok(new { username = context.User.Identity?.Name }))
            .RequireAuthorization();

        return app;
    }
}

public sealed record LoginRequest(string Username, string Password);
