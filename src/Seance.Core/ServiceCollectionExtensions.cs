using System.Net.Http.Headers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Seance.Core.Catalog;
using Seance.Core.Bundle;
using Seance.Core.Github;
using Seance.Core.Planning;
using Seance.Core.Preflight;
using Seance.Core.Security;
using Seance.Core.Verification;

namespace Seance.Core;

/// <summary>Adds the GITHUB_TOKEN bearer header. Only attached to the api.github.com client.</summary>
internal sealed class GitHubAuthHandler(string? token) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(token) && request.RequestUri?.Host == "api.github.com")
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return base.SendAsync(request, ct);
    }
}

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddSeanceCore(this IServiceCollection services, Action<CatalogOptions>? configure = null)
    {
        services.AddMemoryCache();
        services.TryAddSingleton(TimeProvider.System);
        var opts = services.AddOptions<CatalogOptions>();
        if (configure is not null) opts.Configure(configure);

        var token = Environment.GetEnvironmentVariable("GITHUB_TOKEN");
        const string ua = "Seance/1.0 (+https://github.com/arm-pz/caffeinity-skills)";

        services.AddTransient(_ => new GitHubAuthHandler(token));
        services.AddHttpClient(Clients.Site, c =>
        {
            c.BaseAddress = new Uri("https://skillsmith.tech/");
            c.Timeout = TimeSpan.FromSeconds(10);
            c.DefaultRequestHeaders.UserAgent.ParseAdd(ua);
        }).AddHttpMessageHandler(() => new HostAllowListHandler("skillsmith.tech"))
          .ConfigurePrimaryHttpMessageHandler(NoRedirects);

        services.AddHttpClient(Clients.GitHubApi, c =>
        {
            c.BaseAddress = new Uri("https://api.github.com/");
            c.Timeout = TimeSpan.FromSeconds(10);
            c.DefaultRequestHeaders.UserAgent.ParseAdd(ua);
            c.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        }).AddHttpMessageHandler<GitHubAuthHandler>()
          .AddHttpMessageHandler(() => new HostAllowListHandler("api.github.com"))
          .ConfigurePrimaryHttpMessageHandler(NoRedirects);

        services.AddHttpClient(Clients.GitHubRaw, c =>
        {
            c.BaseAddress = new Uri("https://raw.githubusercontent.com/");
            c.Timeout = TimeSpan.FromSeconds(10);
            c.DefaultRequestHeaders.UserAgent.ParseAdd(ua);
        }).AddHttpMessageHandler(() => new HostAllowListHandler("raw.githubusercontent.com"))
          .ConfigurePrimaryHttpMessageHandler(NoRedirects);

        services.TryAddSingleton<IDnsResolver, SystemDnsResolver>();
        services.TryAddSingleton<ISsrfGuard, SsrfGuard>();
        services.TryAddSingleton<ISafeHttpFetcher, SafeHttpFetcher>();

        services.AddSingleton<ICatalogSource, SkillSmithSiteSource>();
        services.AddSingleton<ICatalogSource, GitHubTreeSource>();
        services.AddSingleton<ISkillSmithCatalog, SkillSmithCatalog>();

        services.AddSingleton<IGitHubClient, GitHubClient>();
        services.AddSingleton<IAutopsyCheck, ReadmeCheck>();
        services.AddSingleton<IAutopsyCheck, LicenseCheck>();
        services.AddSingleton<IAutopsyCheck, KiroDirCheck>();
        services.AddSingleton<IAutopsyCheck, SkillFrontmatterCheck>();
        services.AddSingleton<IAutopsyCheck, WebSeoCheck>();
        services.AddSingleton<IAutopsyCheck, CiCheck>();
        services.AddSingleton<IAutopsyCheck, PrHealthCheck>();
        services.AddSingleton<IAutopsyCheck, SecretsCheck>();
        services.AddSingleton<IRepoAuditor, RepoAuditor>();

        services.AddSingleton<IDynamicGraphPlanner, DynamicGraphPlanner>();
        services.AddSingleton<IKiroBundleCompiler, KiroBundleCompiler>();

        services.AddOptions<OwnershipOptions>();
        services.AddSingleton<ITxtResolver, DnsClientTxtResolver>();
        services.AddSingleton<ITokenStore>(sp =>
        {
            var time = sp.GetRequiredService<TimeProvider>();
            if (string.Equals(Environment.GetEnvironmentVariable("SEANCE_TOKEN_STORE"), "dynamodb", StringComparison.OrdinalIgnoreCase))
            {
                var table = Environment.GetEnvironmentVariable("SEANCE_TOKEN_TABLE") ?? "seance-tokens";
                return new DynamoTokenStore(new Amazon.DynamoDBv2.AmazonDynamoDBClient(), table, time);
            }
            return new InMemoryTokenStore(time);
        });
        services.AddSingleton<IOwnershipVerifier, OwnershipVerifier>();
        services.AddSingleton<IPreflightCheck, HttpsRedirectCheck>();
        services.AddSingleton<IPreflightCheck, SecurityHeadersCheck>();
        services.AddSingleton<IPreflightCheck, SensitivePathsCheck>();
        services.AddSingleton<IPreflightCheck, RobotsSitemapCheck>();
        services.AddSingleton<IUrlPreflightScanner, UrlPreflightScanner>();
        return services;
    }

    private static HttpMessageHandler NoRedirects() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = System.Net.DecompressionMethods.All,
    };
}
