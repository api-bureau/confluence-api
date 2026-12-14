using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Options;
using Polly;
using Polly.Timeout;
using System.Net.Http.Headers;
using System.Text;

namespace ApiBureau.Confluence.Api.Extensions;

public static class ServiceExtensions
{
    private static readonly TimeSpan _attemptTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan _totalTimeout = TimeSpan.FromSeconds(130);

    public static IServiceCollection AddConfluence(this IServiceCollection services, IConfiguration configuration)
    {
        services
            .AddOptions<ConfluenceSettings>()
            .Bind(configuration.GetSection(nameof(ConfluenceSettings)))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services
            .AddHttpClient<ConfluenceHttpClient>((serviceProvider, client) =>
            {
                var settings = serviceProvider.GetRequiredService<IOptions<ConfluenceSettings>>().Value;
                client.BaseAddress = new Uri(settings.BaseUrl.TrimEnd('/') + "/");
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                    "Basic",
                    Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.Email}:{settings.UserApiToken}")));
                client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                client.DefaultRequestHeaders.UserAgent.ParseAdd("ApiBureau.Confluence.Api/1.0");

                // The total timeout of the resilience handler below is the limit, not HttpClient's 100 seconds
                client.Timeout = Timeout.InfiniteTimeSpan;
            })
            // Total timeout, retry, circuit breaker and per-attempt timeout, in that order. Transient errors (5xx, 408,
            // 429, network) are retried up to three times.
            .AddStandardResilienceHandler(options =>
            {
                options.AttemptTimeout.Timeout = _attemptTimeout;
                options.TotalRequestTimeout.Timeout = _totalTimeout;
                options.Retry.MaxRetryAttempts = 3;
                options.Retry.Delay = TimeSpan.FromMilliseconds(500);
                options.Retry.BackoffType = DelayBackoffType.Exponential;
                options.Retry.UseJitter = true;

                // An attempt that timed out is only retried for a GET: the server may still be working on a write,
                // so sending it again could apply it twice
                options.Retry.ShouldHandle = args => ValueTask.FromResult(
                    HttpClientResiliencePredicates.IsTransient(args.Outcome)
                    && (args.Outcome.Exception is not TimeoutRejectedException || args.Context.GetRequestMessage()?.Method == HttpMethod.Get));

                // Must be at least twice the attempt timeout
                options.CircuitBreaker.SamplingDuration = _attemptTimeout * 2;
            });

        services.AddSingleton<IConfluenceClient, ConfluenceClient>();

        return services;
    }
}