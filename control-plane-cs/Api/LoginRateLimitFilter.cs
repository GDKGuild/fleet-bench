using FleetBench.Services;

namespace FleetBench.Api;

public sealed class LoginRateLimitFilter(LoginRateLimiter limiter) : IEndpointFilter
{
    private const int Limit = 5;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        if (!limiter.TryAcquire(LoginRateLimiter.KeyFor(context.HttpContext), Limit, Window))
        {
            return Results.StatusCode(StatusCodes.Status429TooManyRequests);
        }

        return await next(context);
    }
}
