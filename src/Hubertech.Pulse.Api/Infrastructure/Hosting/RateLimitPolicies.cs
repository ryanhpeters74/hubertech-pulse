using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

namespace Hubertech.Pulse.Api.Infrastructure.Hosting;

public static class RateLimitPolicies
{
    /// <summary>Apply with <c>.RequireRateLimiting(RateLimitPolicies.WriteEndpoints)</c> on mutating endpoints.</summary>
    public const string WriteEndpoints = "write-endpoints";

    public sealed class WriteEndpointOptions
    {
        public int PermitLimit { get; set; } = 30;
        public int WindowSeconds { get; set; } = 60;
        public int QueueLimit { get; set; }
    }

    public static IServiceCollection AddPulseRateLimiting(this IServiceCollection services, IConfiguration configuration)
    {
        var options = configuration.GetSection("RateLimiting:WriteEndpoints").Get<WriteEndpointOptions>()
            ?? new WriteEndpointOptions();

        services.AddRateLimiter(limiter =>
        {
            limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            limiter.AddPolicy(WriteEndpoints, context =>
                RateLimitPartition.GetFixedWindowLimiter(
                    context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = Math.Max(1, options.PermitLimit),
                        Window = TimeSpan.FromSeconds(Math.Max(1, options.WindowSeconds)),
                        QueueLimit = Math.Max(0, options.QueueLimit),
                        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                    }));
        });

        return services;
    }
}
