using Elysian.Infrastructure.Assistant;
using Azure.Core;
using Azure.Identity;
using Azure.Security.KeyVault.Secrets;
using Azure.Storage.Blobs;
using CapitolSharp.Congress;
using Elysian.Application.Features.Booking;
using Elysian.Application.Features.Payments;
using Elysian.Application.Features.Placements;
using Elysian.Application.Features.SiteContent;
using Elysian.Application.Features.Sites;
using Elysian.Application.Features.Testimonials;
using Elysian.Application.Features.UserManagement;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Identity;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Services.CongressTrades;
using Elysian.Infrastructure.Services.Economy;
using Elysian.Infrastructure.Services.Edgar;
using Elysian.Infrastructure.Services.Market;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Resend;

namespace Elysian.Infrastructure
{
    public static class DependencyInjection
    {
        public static IServiceCollection AddElysianFeatures<TStrategy>(this IServiceCollection services, IConfiguration configuration)
            where TStrategy : IMultiTenantStrategy
        {
            services.AddSingleton<IClaimsPrincipalAccessor, ClaimsPrincipalAccessor>();
            services.AddScoped<IIdentityService, IdentityService>();

            // Which modules each tenant has. Nothing is refused unless Modules:Enforce is on.
            services.Configure<ModuleSettings>(configuration.GetSection(ModuleSettings.SectionName));
            services.AddMemoryCache();
            services.AddScoped<ITenantModuleService, TenantModuleService>();

            // Settings and secrets that differ per tenant, falling back to this host's configuration
            services.Configure<TenantSettingsOptions>(configuration.GetSection(TenantSettingsOptions.SectionName));
            services.AddScoped(typeof(ITenantSettings<>), typeof(TenantSettingsReader<>));

            // What each site says about itself: categories, featured spots, page layouts
            services.TryAddScoped<SiteManifestReader>();
            services.Configure<TenantSecretOptions>(configuration.GetSection(TenantSecretOptions.SectionName));
            var tenantSecretVaultUri = configuration[$"{TenantSecretOptions.SectionName}:{nameof(TenantSecretOptions.VaultUri)}"];
            if (Uri.TryCreate(tenantSecretVaultUri, UriKind.Absolute, out var vaultUri))
            {
                services.AddSingleton(new SecretClient(vaultUri, new DefaultAzureCredential()));
                services.AddScoped<ITenantSecretStore, KeyVaultTenantSecretStore>();
            }
            else
            {
                services.AddScoped<ITenantSecretStore>(serviceProvider => new ConfigurationTenantSecretStore(configuration,
                    serviceProvider.GetRequiredService<IMultiTenantContextAccessor<ElysianTenantInfo>>()));
            }

            services.AddDbContext<ElysianContext>((serviceProvider, options) =>
            {
                options.UseSqlServer(configuration.GetConnectionString("DefaultConnection"));
                options.AddInterceptors(serviceProvider.GetServices<ISaveChangesInterceptor>());
                // Declares the request's tenant to SQL Server for row-level security
                options.AddInterceptors(new TenantSessionContextInterceptor());
            });

            services.AddScoped<ISaveChangesInterceptor, AuditableEntityInterceptor>();

            services.AddDbContext<TenantContext>(options => options.UseSqlServer(configuration.GetConnectionString("DefaultConnection")));

            services.AddMultiTenant<ElysianTenantInfo>()
                .WithEFCoreStore<TenantContext, ElysianTenantInfo>()
                .WithStrategy<TStrategy>(ServiceLifetime.Singleton, ["___tenant___"]);

            services.AddSingleton(TimeProvider.System);

            // Platform data read before the request's tenant is known: who at the edge may act for which tenant
            services.AddDbContext<PlatformContext>(options => options
                .UseSqlServer(configuration.GetConnectionString("DefaultConnection"))
                .AddInterceptors(new TenantSessionContextInterceptor(bypass: true)));
            // Removing a deleted site's rows, across its tables, on that connection
            services.AddScoped<ITenantDataEraser, SqlTenantDataEraser>();
            // A site's sandbox: which sites are offered one, and where the two of them are
            services.Configure<SandboxSettings>(configuration.GetSection(SandboxSettings.SectionName));
            services.AddScoped<Application.Features.Sandbox.SiteSandboxReader>();
            services.Configure<EdgeSettings>(configuration.GetSection(EdgeSettings.SectionName));
            services.AddScoped<IEdgeClientValidator, EdgeClientValidator>();

            // Scheduled work, queued once per tenant
            services.AddSingleton<ITenantJobQueue>(new AzureTenantJobQueue(configuration));

            // Who is signed in, and where their roles come from. Hosts serving one site keep the default.
            services.Configure<AuthSettings>(configuration.GetSection(AuthSettings.SectionName));
            // The domain a platform's new sites get their first address under
            services.Configure<PlatformDomainSettings>(configuration.GetSection(PlatformDomainSettings.SectionName));
            // How long a deleted site is kept before its photos and data are removed
            services.Configure<PlatformDeletionSettings>(configuration.GetSection(PlatformDeletionSettings.SectionName));
            // How much a site drawn with a shared template may upload
            services.Configure<PlatformStorageSettings>(configuration.GetSection(PlatformStorageSettings.SectionName));
            services.AddSingleton<ITokenValidator>(serviceProvider => new JwtTokenValidator(
                serviceProvider.GetRequiredService<IOptions<AuthSettings>>(),
                serviceProvider.GetRequiredService<ILogger<JwtTokenValidator>>()));

            return services;
        }

        public static IServiceCollection AddContentManagementFeatures(this IServiceCollection services, IConfiguration configuration)
        {
            services.Configure<ContentManagementSettings>(configuration.GetSection(nameof(ContentManagementSettings)))
                .AddHttpClient<IWordPressService, WordPressService>((serviceProvider, httpClient) =>
            {
                var multiTenantContextAccessor = serviceProvider.GetRequiredService<IMultiTenantContextAccessor<ElysianTenantInfo>>();
                var options = serviceProvider.GetRequiredService<IOptions<ContentManagementSettings>>();
                
                httpClient.BaseAddress = string.IsNullOrEmpty(multiTenantContextAccessor.MultiTenantContext.TenantInfo?.CmsUrl)
                    ? options.Value.CmsUri
                    : new Uri(multiTenantContextAccessor.MultiTenantContext.TenantInfo.CmsUrl);
            });
            return services;
        }

        public static IServiceCollection AddCodeFeatures(this IServiceCollection services, IConfiguration configuration)
        {
            services.Configure<GitHubSettings>(configuration.GetSection(nameof(GitHubSettings)))
                .AddHttpClient("GitHubApi", (serviceProvider, httpClient) =>
            {
                var options = serviceProvider.GetRequiredService<IOptions<GitHubSettings>>();
                httpClient.BaseAddress = new Uri("https://api.github.com");
                httpClient.DefaultRequestHeaders.Add("Authorization", $"Bearer {options.Value.DefaultAccessToken}");
                httpClient.DefaultRequestHeaders.Add("User-Agent", options.Value.UserAgent);
                httpClient.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
            });
            
            services.AddHttpClient("GitHubOAuth", (httpClient) =>
            {
                httpClient.BaseAddress = new Uri("https://github.com");
                httpClient.DefaultRequestHeaders.Add("Accept", "application/json");
            });
            
            services.AddTransient<IGitHubService, GitHubService>();

            return services;
        }

        public static IServiceCollection AddCongressFeatures(this IServiceCollection services, IConfiguration configuration)
        {
            services.Configure<CongressApiSettings>(configuration.GetSection(nameof(CongressApiSettings)));

            services.AddTransient<CapitolSharpCongress>(serviceProvider =>
            {
                var httpClientFactory = serviceProvider.GetRequiredService<IHttpClientFactory>();
                var congressApiSettings = serviceProvider.GetRequiredService<IOptions<CongressApiSettings>>();
                return new(httpClientFactory.CreateClient(), congressApiSettings.Value);
            });

            return services;
        }

        public static IServiceCollection AddFinancialFeatures(this IServiceCollection services, IConfiguration configuration)
        {
            services.Configure<PlaidSettings>(configuration.GetSection(nameof(PlaidSettings)));

            services.AddTransient<ICategoryService, CategoryService>();
            services.AddTransient<IAccessTokenService, AccessTokenService>();
            services.AddTransient<IBudgetService, BudgetService>();
            services.AddTransient<IIncomeService, IncomeService>();
            services.AddTransient<IFinancialService, PlaidService>();
            services.AddTransient(_ => new PlaidRetryHandler());
            services.AddHttpClient("PlaidClient", (serviceProvider, httpClient) =>
            {
                var plaidSettings = serviceProvider.GetRequiredService<IOptions<PlaidSettings>>();
                httpClient.BaseAddress = new Uri(plaidSettings.Value.BaseUrl);
            })
            // Temporary Plaid failures (rate limits, 5xx, bank outages) are retried with backoff
            .AddHttpMessageHandler<PlaidRetryHandler>();

            // Stored bank data: encrypted tokens, the sync from /transactions/sync, webhooks, and the pages' reads
            services.TryAddSingleton(TimeProvider.System);
            services.AddSingleton<IAccessTokenProtector, AccessTokenProtector>();
            services.AddSingleton<IPlaidSyncQueue, AzurePlaidSyncQueue>();
            services.AddTransient<ITransactionSyncService, TransactionSyncService>();
            services.AddTransient<IConnectionService, ConnectionService>();
            services.AddTransient<ITransactionClassifier, TransactionClassifier>();
            services.AddTransient<ITransactionService, TransactionService>();
            services.AddTransient<IBudgetMonthService, BudgetMonthService>();
            services.AddTransient<IDebtService, DebtService>();
            services.AddTransient<ICardService, CardService>();
            services.AddTransient<IGoalService, GoalService>();
            services.AddTransient<IPaydayService, PaydayService>();
            services.AddTransient<PlaidWebhookVerifier>();
            services.AddTransient<IPlaidWebhookService, PlaidWebhookService>();
            return services;
        }

        /// <summary>
        /// Investments: live prices for what a person's brokerages hold, from Finnhub on the platform's key
        /// (FinnhubSettings). Needs AddFinancialFeatures for the holdings. Market data is saved in shared tables and
        /// every call is counted against the plan's rate limit, across instances.
        /// </summary>
        public static IServiceCollection AddInvestmentFeatures(this IServiceCollection services, IConfiguration configuration)
        {
            services.Configure<FinnhubSettings>(configuration.GetSection(nameof(FinnhubSettings)));
            services.TryAddSingleton(TimeProvider.System);
            // Symbol searches, kept a day in each instance's memory and nowhere else
            services.AddMemoryCache();

            services.AddTransient<FinnhubTokenHandler>();
            services.AddHttpClient(FinnhubClient.HttpClientName, (serviceProvider, httpClient) =>
            {
                var baseUrl = serviceProvider.GetRequiredService<IOptions<FinnhubSettings>>().Value.BaseUrl;
                httpClient.BaseAddress = new Uri(baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/");
                httpClient.Timeout = TimeSpan.FromSeconds(8);
            })
            .AddHttpMessageHandler<FinnhubTokenHandler>()
            // The default request log writes each URL, and a URL names the symbol: FinnhubClient logs its own line
            .RemoveAllLoggers();

            services.AddTransient<IFinnhubClient, FinnhubClient>();
            services.AddScoped<MarketApiLimiter>();
            services.AddScoped<IMarketData, MarketDataService>();
            services.TryAddSingleton<MarketJobPacing>();

            // Two years of closes, splits and dividends from Massive (MassiveSettings), called only by the history job
            services.Configure<MassiveSettings>(configuration.GetSection(nameof(MassiveSettings)));
            services.AddTransient<MassiveTokenHandler>();
            services.AddHttpClient(MassiveClient.HttpClientName, (serviceProvider, httpClient) =>
            {
                var baseUrl = serviceProvider.GetRequiredService<IOptions<MassiveSettings>>().Value.BaseUrl;
                httpClient.BaseAddress = new Uri(baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/");
                // Each call sets its own shorter limit; this is only the outer bound
                httpClient.Timeout = TimeSpan.FromSeconds(90);
            })
            .AddHttpMessageHandler<MassiveTokenHandler>()
            // The default request log writes each URL, and a URL names the symbol: MassiveClient logs its own line
            .RemoveAllLoggers();
            services.AddTransient<IMassiveClient, MassiveClient>();
            // Each night's whole-market day, kept in the host's storage account when it has one (a private container
            // made on first use); without one, tracked symbols' bars are still saved and breadth isn't worked out
            services.AddSingleton<IMarketDayStore>(provider =>
            {
                Azure.Storage.Blobs.BlobServiceClient? blobs;
                try
                {
                    blobs = provider.GetService<Azure.Storage.Blobs.BlobServiceClient>();
                }
                catch (Exception ex) when (ex is ArgumentException or FormatException)
                {
                    blobs = null;
                }
                return blobs != null ? new BlobMarketDayStore(blobs, provider.GetRequiredService<ILogger<BlobMarketDayStore>>()) : new NoMarketDayStore();
            });
            services.AddScoped<IMarketHistory, MarketHistoryService>();
            services.AddScoped<IMarketFacts, MarketFactsService>();
            // Market scanners (robsmitha.com docs/market-scanners-plan.md): only for the sites in Scanners:Tenants
            services.Configure<ScannersSettings>(configuration.GetSection(ScannersSettings.SectionName));
            services.AddScoped<IMarketBars, MarketBarsReader>();
            services.TryAddScoped<Application.Features.Scanners.ScanStocks>();
            services.TryAddScoped<Application.Features.Scanners.ISignalContextSource, Application.Features.Scanners.SignalContextSource>();
            services.TryAddScoped<Application.Features.Scanners.ScanService>();
            services.TryAddScoped<Application.Features.Scanners.PastFactsReader>();
            services.TryAddScoped<Application.Features.Scanners.BacktestService>();
            services.TryAddScoped<Application.Features.Scanners.ScanReader>();
            services.TryAddScoped<Application.Features.Scanners.ScanBuilder>();
            services.TryAddScoped<Application.Features.Scanners.ScanSettingsPages>();
            services.TryAddScoped<Application.Features.Scanners.ScannerPages>();
            services.TryAddScoped<Application.Features.Investments.Queries.StockNotes>();

            // The economy panel from FRED (FredSettings). FRED's version 1 takes its key only in the URL: FredKeyHandler adds
            // it as the request leaves, redirects aren't followed, and no request is logged by the factory
            services.Configure<FredSettings>(configuration.GetSection(nameof(FredSettings)));
            services.AddTransient<FredKeyHandler>();
            services.AddHttpClient(FredClient.HttpClientName, (serviceProvider, httpClient) =>
            {
                var baseUrl = serviceProvider.GetRequiredService<IOptions<FredSettings>>().Value.BaseUrl;
                httpClient.BaseAddress = new Uri(baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/");
                httpClient.Timeout = TimeSpan.FromSeconds(10);
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false })
            .AddHttpMessageHandler<FredKeyHandler>()
            .RemoveAllLoggers();
            services.AddTransient<IFredClient, FredClient>();
            services.AddScoped<IEconomyData, EconomyDataService>();

            // Company filings from SEC EDGAR (EdgarSettings). No key; the SEC requires a User-Agent with a contact email,
            // set by EdgarUserAgentHandler as the request leaves. Its answers are gzip; redirects aren't followed, and
            // no request is logged by the factory
            services.Configure<EdgarSettings>(configuration.GetSection(nameof(EdgarSettings)));
            services.AddTransient<EdgarUserAgentHandler>();
            services.AddHttpClient(EdgarClient.HttpClientName, httpClient => httpClient.Timeout = TimeSpan.FromSeconds(45))
                .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
                {
                    AllowAutoRedirect = false,
                    AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate,
                })
                .AddHttpMessageHandler<EdgarUserAgentHandler>()
                .RemoveAllLoggers();
            services.AddTransient<IEdgarClient, EdgarClient>();
            services.AddScoped<EdgarFilingsService>();
            services.AddScoped<IFilingData>(provider => provider.GetRequiredService<EdgarFilingsService>());
            // Company figures from the SEC's company concept answers, for the assistant (docs/markets-assistant-review.md, Phase 3)
            services.AddScoped<ICompanyFigures, CompanyFiguresService>();
            // Insiders' Form 4s, read from their XML by the market-watch job (docs/market-briefings-review.md, Phase 6)
            services.AddScoped<IInsiderForms, InsiderFormsService>();
            // Filing text for search_filings (Phase 5), kept in the host's storage account when it has one (a private
            // container made on first use); without one, nothing is kept and each question reads from the SEC
            services.AddSingleton<IFilingTextStore>(provider =>
            {
                Azure.Storage.Blobs.BlobServiceClient? blobs;
                try
                {
                    blobs = provider.GetService<Azure.Storage.Blobs.BlobServiceClient>();
                }
                catch (Exception ex) when (ex is ArgumentException or FormatException)
                {
                    // The storage account's connection isn't set: keep nothing rather than lose the tool
                    blobs = null;
                }
                return blobs != null ? new BlobFilingTextStore(blobs, provider.GetRequiredService<ILogger<BlobFilingTextStore>>()) : new NoFilingTextStore();
            });
            services.AddScoped<IFilingText, FilingTextService>();

            AddCongressTradeFeatures(services, configuration);

            // Market briefings (robsmitha.com docs/market-briefings-review.md): only for the sites in Briefings:Tenants.
            // A briefing run reads a person's investments as that person, through the pages' own checks.
            services.Configure<BriefingsSettings>(configuration.GetSection(BriefingsSettings.SectionName));
            services.TryAddSingleton<IPersonScope, PersonScope>();
            services.TryAddScoped<Application.Features.Briefings.BriefingBuilder>();
            // Topics (Phase 5): the runner works without the assistant, reading saved data, filings and headlines
            services.TryAddScoped<Application.Features.Briefings.TopicRunner>();
            services.TryAddScoped<Application.Features.Briefings.TopicPages>();
            services.TryAddScoped<Application.Features.Briefings.BriefingPages>();
            return services;
        }

        /// <summary>
        /// Congress trades (robsmitha.com docs/congress-trades-plan.md), part of the investments module. Trades come
        /// from Bargo (BargoSettings), whose key is one person's licence: only the sites in CongressTrades:Tenants
        /// get them. Its key goes in the Authorization header (BargoKeyHandler), redirects aren't followed, and no
        /// request is logged by the factory.
        /// </summary>
        private static void AddCongressTradeFeatures(IServiceCollection services, IConfiguration configuration)
        {
            services.Configure<CongressTradesSettings>(configuration.GetSection(CongressTradesSettings.SectionName));
            services.Configure<BargoSettings>(configuration.GetSection(nameof(BargoSettings)));
            services.AddTransient<BargoKeyHandler>();
            services.AddHttpClient(BargoTradeSource.HttpClientName, (serviceProvider, httpClient) =>
            {
                var baseUrl = serviceProvider.GetRequiredService<IOptions<BargoSettings>>().Value.BaseUrl;
                httpClient.BaseAddress = new Uri(baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/");
                httpClient.Timeout = TimeSpan.FromSeconds(30);
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false })
            .AddHttpMessageHandler<BargoKeyHandler>()
            .RemoveAllLoggers();
            services.AddTransient<ICongressTradeSource, BargoTradeSource>();

            // Members and committees from the public-domain congress-legislators data: no key
            services.AddHttpClient(LegislatorsClient.HttpClientName, httpClient =>
            {
                httpClient.BaseAddress = new Uri(LegislatorsClient.BaseUrl);
                httpClient.Timeout = TimeSpan.FromSeconds(90);
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate,
            })
            .RemoveAllLoggers();
            services.AddTransient<ILegislatorsSource, LegislatorsClient>();

            // House votes and bills from Congress.gov, on the bill tracker's key (CongressApiSettings:ApiKey), sent as X-Api-Key
            services.Configure<CongressGovSettings>(settings =>
            {
                configuration.GetSection("CongressGov").Bind(settings);
                settings.ApiKey ??= configuration["CongressApiSettings:ApiKey"];
            });
            services.AddTransient<CongressGovKeyHandler>();
            services.AddHttpClient(CongressGovClient.HttpClientName, (serviceProvider, httpClient) =>
            {
                var baseUrl = serviceProvider.GetRequiredService<IOptions<CongressGovSettings>>().Value.BaseUrl;
                httpClient.BaseAddress = new Uri(baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/");
                httpClient.Timeout = TimeSpan.FromSeconds(30);
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false })
            .AddHttpMessageHandler<CongressGovKeyHandler>()
            .RemoveAllLoggers();
            services.AddTransient<ICongressGov, CongressGovClient>();

            // Senate votes from senate.gov's XML: no key
            services.AddHttpClient(SenateVotesClient.HttpClientName, httpClient =>
            {
                httpClient.BaseAddress = new Uri(SenateVotesClient.BaseUrl);
                httpClient.Timeout = TimeSpan.FromSeconds(30);
                httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("robsmitha.com-congress/1.0");
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false })
            .RemoveAllLoggers();
            services.AddTransient<ISenateVotes, SenateVotesClient>();

            // Lobbying reports from LDA.gov (LdaSettings), the key as "Authorization: Token"
            services.Configure<LdaSettings>(configuration.GetSection(nameof(LdaSettings)));
            services.AddTransient<LdaKeyHandler>();
            services.AddHttpClient(LdaClient.HttpClientName, (serviceProvider, httpClient) =>
            {
                var baseUrl = serviceProvider.GetRequiredService<IOptions<LdaSettings>>().Value.BaseUrl;
                httpClient.BaseAddress = new Uri(baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/");
                httpClient.Timeout = TimeSpan.FromSeconds(45);
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false })
            .AddHttpMessageHandler<LdaKeyHandler>()
            .RemoveAllLoggers();
            services.AddTransient<ILobbyingSource, LdaClient>();
        }

        /// <summary>The budget assistant (docs/assistant-plan.md). Needs AddFinancialFeatures. Assistant__Provider picks Claude or the offline fake.</summary>
        public static IServiceCollection AddAssistantFeatures(this IServiceCollection services, IConfiguration configuration)
        {
            services.Configure<AssistantSettings>(configuration.GetSection("Assistant"));
            services.Configure<AnthropicSettings>(configuration.GetSection("Anthropic"));
            services.TryAddSingleton(TimeProvider.System);
            // Both kept for the life of the process; which one answers is read from the settings on each request
            services.AddSingleton<AnthropicAssistantModel>();
            services.AddSingleton<FakeAssistantModel>();
            services.AddTransient<IAssistantModel>(serviceProvider =>
                serviceProvider.GetRequiredService<IOptionsMonitor<AssistantSettings>>().CurrentValue.Provider == "anthropic"
                    ? serviceProvider.GetRequiredService<AnthropicAssistantModel>()
                    : serviceProvider.GetRequiredService<FakeAssistantModel>());
            // Overnight requests at half price (the scanners' nightly reading), from the same provider
            services.AddSingleton<AnthropicAssistantBatch>();
            services.AddSingleton<FakeAssistantBatch>();
            services.AddTransient<IAssistantBatch>(serviceProvider =>
                serviceProvider.GetRequiredService<IOptionsMonitor<AssistantSettings>>().CurrentValue.Provider == "anthropic"
                    ? serviceProvider.GetRequiredService<AnthropicAssistantBatch>()
                    : serviceProvider.GetRequiredService<FakeAssistantBatch>());
            // The drawer's sealed web search (Assistant__WebSearch), from the same provider
            services.AddSingleton<AnthropicWebSearch>();
            services.AddSingleton<FakeWebSearch>();
            services.AddTransient<IWebSearch>(serviceProvider =>
                serviceProvider.GetRequiredService<IOptionsMonitor<AssistantSettings>>().CurrentValue.Provider == "anthropic"
                    ? serviceProvider.GetRequiredService<AnthropicWebSearch>()
                    : serviceProvider.GetRequiredService<FakeWebSearch>());
            services.AddTransient<AssistantLimiter>();
            services.AddTransient<IViewService, ViewService>();
            services.AddTransient<IPlannerNoticeService, PlannerNotices>();
            services.AddTransient<AssistantHistory>();
            services.AddTransient<IAssistantHistoryService>(serviceProvider => serviceProvider.GetRequiredService<AssistantHistory>());
            services.AddTransient<ICongressTradesLicence, Services.CongressTrades.CongressTradesLicence>();
            services.AddTransient<AssistantTools>();
            services.AddTransient<IAssistantService, AssistantService>();
            services.AddTransient<AssistantActions>();
            services.AddTransient<IAssistantActionService>(serviceProvider => serviceProvider.GetRequiredService<AssistantActions>());
            services.AddTransient<IAssistantDraftService>(serviceProvider => serviceProvider.GetRequiredService<AssistantActions>());
            services.AddTransient<IPaycheckPlanService, PaycheckPlanner>();
            services.Configure<PlannerSettings>(configuration.GetSection("Planner"));
            // A market briefing's short text, through the same model client (robsmitha.com docs/market-briefings-review.md,
            // Phase 3). A host without the assistant has no writer, and its digests are written by code.
            services.TryAddScoped<Application.Features.Briefings.BriefingWriter>();
            services.TryAddScoped<Application.Features.Briefings.TopicReader>();
            return services;
        }

        public static IServiceCollection AddAzureStorageFeatures(this IServiceCollection services, IConfiguration configuration)
        {
            return services.Configure<AzureStorageSettings>(configuration.GetSection(nameof(AzureStorageSettings)))
                .AddSingleton(serviceProvider =>
                {
                    var azureStorageSettings = serviceProvider.GetService<IOptions<AzureStorageSettings>>();
                    return new BlobServiceClient(azureStorageSettings.Value.ConnectionString);
                })
                .AddScoped<IAzureStorageClient, AzureStorageClient>();
        }

        /// <summary>
        /// Site content: what an owner changes within a shared template (colours, wording, links), edited as a
        /// draft and published to the edge. Pass the template schemas this host was built with. Editing works
        /// with nothing else configured; previews need StoryPreview:SigningKey, and publishing needs the edge
        /// store (the EdgeStore section).
        /// </summary>
        public static IServiceCollection AddSiteContentFeatures(this IServiceCollection services, IConfiguration configuration,
            SiteTemplateCatalog? templates = null, Elysian.Application.Features.Samples.SampleContentCatalog? samples = null)
        {
            services.AddSingleton(templates ?? new SiteTemplateCatalog());
            // What a new site can be filled with. A host given none offers none.
            services.AddSingleton(samples ?? Elysian.Application.Features.Samples.SampleContentCatalog.Empty);
            services.TryAddScoped<Elysian.Application.Features.Samples.SampleEdge>();
            services.TryAddScoped<Elysian.Application.Features.Samples.SampleContentService>();
            services.TryAddScoped<ISampleContentEdge>(serviceProvider => serviceProvider.GetRequiredService<EdgeSites>());
            services.AddScoped<SiteContentReader>();
            services.AddScoped<SiteTemplateChanger>();
            services.TryAddSingleton<ISiteLogoRenderer, ImageSharpSiteLogoRenderer>();
            services.TryAddSingleton<ISiteIconRenderer, ImageSharpSiteIconRenderer>();

            services.Configure<StoryPreviewSettings>(configuration.GetSection(StoryPreviewSettings.SectionName));
            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton<ISitePreviewTokens, HmacSitePreviewTokens>();

            // The edge store: published content and the host map, in a Cloudflare KV namespace. Without the
            // EdgeStore settings only publishing fails; everything else carries on.
            services.Configure<EdgeStoreSettings>(configuration.GetSection(EdgeStoreSettings.SectionName));
            services.AddHttpClient<IEdgeConfigStore, CloudflareKvEdgeStore>((serviceProvider, httpClient) =>
            {
                httpClient.BaseAddress = new Uri(serviceProvider.GetRequiredService<IOptions<EdgeStoreSettings>>().Value.ApiBaseUrl);
                httpClient.Timeout = TimeSpan.FromSeconds(15);
            });
            services.TryAddScoped<EdgeSites>();
            services.TryAddScoped<ISiteContentEdge>(serviceProvider => serviceProvider.GetRequiredService<EdgeSites>());
            // Testimonials are part of what is published, so showing or hiding one writes a new version
            services.TryAddScoped<SiteExtrasPublisher>();
            // A stays site's properties are published the same way, beside the content
            services.TryAddScoped<Elysian.Application.Features.Stays.StayPropertyReader>();
            // The picture of a property's area. The key rides in the address, so the factory's loggers are dropped.
            services.Configure<MapSettings>(configuration.GetSection(MapSettings.SectionName));
            services.AddHttpClient<IMapPictures, GeoapifyMapPictures>().RemoveAllLoggers();
            services.TryAddScoped<Elysian.Application.Features.Stays.StayMaps>();
            // A local business's locations and hours, the same way
            services.TryAddScoped<Elysian.Application.Features.Business.BusinessLocationReader>();
            services.TryAddScoped<Elysian.Application.Features.Shop.ShopCatalogReader>();
            services.TryAddScoped<Elysian.Application.Features.Shop.ShopOrderingReader>();
            // The mailing list box on the contact and booking forms
            services.TryAddScoped<Elysian.Application.Features.MailingList.MailingListInvites>();
            services.TryAddScoped<IEdgeHostMap>(serviceProvider => serviceProvider.GetRequiredService<EdgeSites>());
            return services;
        }

        /// <summary>
        /// Photo upload/processing/portfolio features. Requires <see cref="AddAzureStorageFeatures"/>.
        /// </summary>
        public static IServiceCollection AddPhotoFeatures(this IServiceCollection services, IConfiguration configuration)
        {
            // Story previews: links signed with StoryPreview:SigningKey. Without the key only previews fail.
            services.Configure<StoryPreviewSettings>(configuration.GetSection(StoryPreviewSettings.SectionName));
            services.TryAddSingleton(TimeProvider.System);
            services.AddSingleton<IStoryPreviewTokens, HmacStoryPreviewTokens>();

            // Which images host a tenant's photos are served from (see TenantImageHost)
            services.Configure<PlatformImagesSettings>(configuration.GetSection(PlatformImagesSettings.SectionName));
            services.TryAddScoped<TenantImageHost>();

            return services.Configure<PhotoStorageSettings>(configuration.GetSection(nameof(PhotoStorageSettings)))
                .AddScoped<IPhotoStorage, AzurePhotoStorage>()
                .AddSingleton<IPhotoProcessor, ImageSharpPhotoProcessor>();
        }

        /// <summary>
        /// Client galleries (the "delivery" module): private galleries delivered to clients by link. Reads the
        /// "ClientGalleries" section, and the AzureWebJobsStorage connection for the gallery-media queue.
        ///
        /// Requires <see cref="AddAzureStorageFeatures"/> (the storage account and its key, for upload links).
        /// Optional, and picked up when the host has them: the edge store from <see cref="AddSiteContentFeatures"/>
        /// (without it no head is published, and the Worker asks this backend for each one) and the CDN purger
        /// from <see cref="AddPlacementFeatures"/> (without it deleted images age out of the edge by themselves).
        /// The image pipeline is the one photos use, registered here if <see cref="AddPhotoFeatures"/> hasn't been called.
        ///
        /// Nothing is checked when the host starts. A request that needs ClientGalleries:MediaBaseUrl,
        /// MediaUrlSigningKey or VisitorTokenKey fails, naming the setting, when one is missing.
        ///
        /// The host: drains <see cref="Application.Features.ClientGalleries.ClientGalleryJobMessage.QueueName"/> with a queue
        /// trigger that sets the tenant from the message and sends RunClientGalleryJobCommand, queues the
        /// "delivery-sweep" and "delivery-mail" tenant jobs every quarter of an hour, "delivery-nightly" once a
        /// night and "delivery-digest" once a day at 23:20 UTC, and keeps the visitor's token in a cookie. ZIPs
        /// are kept in a third, private container (ClientGalleries:ArchivesContainer), made on first use.
        ///
        /// The day's summary to the photographer goes to the address booking notifications go to
        /// (Booking:NotificationEmailAddress, else Resend:ToEmailAddress, else the site's confirmed contact
        /// address), and its button opens the admin app at Stripe:AdminAppUrl when that is set. A site switches
        /// it off in its own "ClientGalleryNotices" settings; no host setting is needed.
        /// </summary>
        public static IServiceCollection AddClientGalleryFeatures(this IServiceCollection services, IConfiguration configuration)
        {
            services.Configure<ClientGallerySettings>(configuration.GetSection(ClientGallerySettings.SectionName));
            services.Configure<ClientGalleryNoticeSettings>(configuration.GetSection(ClientGalleryNoticeSettings.SectionName));
            // Bound here as well as by the features that own them, so the summary finds the photographer's
            // address and the admin app whichever order a host registers its features in
            services.Configure<BookingSettings>(configuration.GetSection(BookingSettings.SectionName));
            services.Configure<ResendSettings>(configuration.GetSection(ResendSettings.SectionName));
            services.Configure<StripeSettings>(configuration.GetSection(StripeSettings.SectionName));
            services.AddMemoryCache();
            // AddElysianFeatures replaces this with the per-tenant reader; without it the host's values are used
            services.TryAddScoped(typeof(ITenantSettings<>), typeof(HostTenantSettings<>));
            services.Configure<PlatformStorageSettings>(configuration.GetSection(PlatformStorageSettings.SectionName));
            services.Configure<PhotoStorageSettings>(configuration.GetSection(nameof(PhotoStorageSettings)));
            services.TryAddSingleton(TimeProvider.System);

            services.TryAddScoped<Elysian.Application.Features.Photos.StorageQuota>();
            services.TryAddScoped<IClientGalleryStorage, AzureClientGalleryStorage>();
            services.TryAddSingleton<IClientGalleryQueue>(new AzureClientGalleryQueue(configuration));
            services.TryAddSingleton<IClientGalleryVisitorTokens, HmacClientGalleryVisitorTokens>();
            services.TryAddSingleton<IClientGalleryMediaUrls, HmacClientGalleryMediaUrls>();
            services.TryAddSingleton<IClientGalleryHashes, HmacClientGalleryHashes>();
            services.TryAddSingleton<IClientGalleryPreviewTokens, HmacClientGalleryPreviewTokens>();
            services.TryAddSingleton<IPhotoRenditionProcessor, ImageSharpPhotoProcessor>();
            services.TryAddSingleton<IClientGalleryWatermarkImages, ImageSharpPhotoProcessor>();

            services.TryAddScoped<Elysian.Application.Features.ClientGalleries.ClientGalleryHeadBuilder>();
            services.TryAddScoped<Elysian.Application.Features.ClientGalleries.ClientGalleryHeads>();
            services.TryAddScoped<Elysian.Application.Features.ClientGalleries.ClientGalleryCdn>();
            services.TryAddScoped<IClientGalleryHeadPublisher, EdgeClientGalleryHeads>();
            services.TryAddScoped<Elysian.Application.Features.ClientGalleries.ClientGalleryFolderDocuments>();
            services.TryAddScoped<IClientGalleryFolderPublisher, EdgeClientGalleryFolders>();
            services.TryAddScoped<Elysian.Application.Features.ClientGalleries.ClientGalleryVisitors>();
            services.TryAddScoped<Elysian.Application.Features.ClientGalleries.ClientGalleryProofing>();
            services.TryAddScoped<Elysian.Application.Features.ClientGalleries.ClientGalleryMailer>();
            services.TryAddScoped<Elysian.Application.Features.Studio.StudioEmailSite>();
            services.TryAddScoped<Elysian.Application.Features.Studio.Commands.EmailNoteSite>();
            services.TryAddScoped<Elysian.Application.Features.Studio.StudioEmailSweep>();
            services.TryAddScoped<IClientGalleryMailer>(provider => provider.GetRequiredService<Elysian.Application.Features.ClientGalleries.ClientGalleryMailer>());
            services.TryAddScoped<Elysian.Application.Features.ClientGalleries.ClientGalleryArchiveJobs>();
            services.TryAddScoped<Elysian.Application.Features.ClientGalleries.ClientGalleryMarks>();
            services.TryAddScoped<Elysian.Application.Features.ClientGalleries.Commands.ClientGalleryWatermarkPage>();
            return services;
        }

        /// <summary>
        /// Reserved placement images: each slot gets fixed CDN URLs that are re-rendered, overwritten and purged when
        /// what it shows changes. A tenant's slots come from its site manifest. <paramref name="catalog"/> is for
        /// tenants without one: a host serving one site passes that site's catalog; a host serving many passes
        /// none, so a tenant without a manifest publishes nothing. Requires <see cref="AddPhotoFeatures"/>. Reads the
        /// "PlacementPublishing" and "Cloudflare" sections, and the PlacementsQueue connection the host's queue trigger
        /// uses (PlacementsQueue__queueServiceUri with managed identity, or a PlacementsQueue connection string).
        /// The host: enqueues on photo changes (<see cref="IPlacementPublishQueue"/>), sends PublishPlacementsCommand
        /// from a queue trigger on <see cref="PlacementQueue.QueueName"/>, and exposes RepublishPlacementsCommand and
        /// GetPlacementStatusQuery to admins.
        /// </summary>
        public static IServiceCollection AddPlacementFeatures(this IServiceCollection services, IConfiguration configuration,
            PlacementCatalog? catalog = null)
        {
            services.Configure<PlacementPublishingSettings>(configuration.GetSection(PlacementPublishingSettings.SectionName));
            services.Configure<CloudflareSettings>(configuration.GetSection(CloudflareSettings.SectionName));
            services.Configure<PlatformImagesSettings>(configuration.GetSection(PlatformImagesSettings.SectionName));
            services.TryAddScoped<TenantImageHost>();

            services.AddSingleton(new HostPlacementCatalog(catalog));
            services.AddMemoryCache();
            services.AddOptions<TenantSettingsOptions>();
            services.TryAddScoped<SiteManifestReader>();
            services.AddScoped<IPlacementCatalogSource, TenantPlacementCatalogSource>();
            services.AddSingleton(serviceProvider => new PlacementStorageClients(
                serviceProvider.GetRequiredService<IOptions<PlacementPublishingSettings>>().Value, configuration));

            services.AddScoped<PlacementResolver>();
            services.AddScoped<IPlacementStore, AzurePlacementStore>();
            services.AddScoped<IPlacementPublishQueue, AzurePlacementPublishQueue>();
            services.AddSingleton<IPlacementRenderer, ImageSharpPlacementRenderer>();
            services.AddScoped<Elysian.Application.Features.Photos.StorageQuota>();
            services.AddHttpClient<ICdnPurger, CloudflareCdnPurger>((serviceProvider, httpClient) =>
            {
                httpClient.BaseAddress = new Uri(serviceProvider.GetRequiredService<IOptions<CloudflareSettings>>().Value.ApiBaseUrl);
                httpClient.Timeout = TimeSpan.FromSeconds(30);
            });

            return services;
        }

        /// <summary>
        /// Public contact form: Turnstile verification and delivery through Resend.
        /// Reads the "Resend" (ApiKey, ToEmailAddress, FromEmailAddress) and "Turnstile" (SecretKey) sections.
        /// Rate limiting is left to the host, since it depends on how the host sees client IPs.
        /// A message that reads like a sales pitch is delivered with its subject marked: rules decide, and
        /// Claude is asked about what they pass when "Anthropic:ApiKey" is set ("ContactSpam" section).
        /// </summary>
        public static IServiceCollection AddContactFeatures(this IServiceCollection services, IConfiguration configuration)
        {
            services.Configure<TurnstileSettings>(configuration.GetSection(TurnstileSettings.SectionName));
            services.Configure<ContactSpamSettings>(configuration.GetSection(ContactSpamSettings.SectionName));
            services.Configure<AnthropicSettings>(configuration.GetSection("Anthropic"));
            // One client for the life of the process
            services.TryAddSingleton<Elysian.Application.Features.Contact.IContactSpamClassifier, AnthropicContactSpamClassifier>();
            services.TryAddTransient<Elysian.Application.Features.Contact.IContactSpamFilter, Elysian.Application.Features.Contact.ContactSpamFilter>();

            AddResendEmail(services, configuration);
            services.TryAddScoped<ITenantSecretStore>(serviceProvider => new ConfigurationTenantSecretStore(configuration,
                serviceProvider.GetRequiredService<IMultiTenantContextAccessor<ElysianTenantInfo>>()));
            services.AddHttpClient<IHumanVerificationService, TurnstileVerificationService>();

            return services;
        }

        /// <summary>
        /// Admin user management through Microsoft Entra ID: B2B guest invitations, app role assignments on the
        /// enterprise app, and invitation emails through Resend. Reads GRAPH_TENANT_ID, GRAPH_CLIENT_ID,
        /// GRAPH_CLIENT_SECRET, ENTERPRISE_APP_SP_ID, APP_ROLE_ID and APP_URL, and the "Resend" section. The Graph app
        /// needs the User.ReadWrite.All and AppRoleAssignment.ReadWrite.All application permissions.
        /// </summary>
        public static IServiceCollection AddUserManagementFeatures(this IServiceCollection services, IConfiguration configuration)
        {
            services.Configure<EntraSettings>(settings => EntraSettings.Bind(settings, configuration));
            AddResendEmail(services, configuration);

            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton(new GraphRetryOptions());

            // One credential for the app's lifetime so its token cache is shared
            services.AddSingleton<TokenCredential>(serviceProvider =>
            {
                var settings = serviceProvider.GetRequiredService<IOptions<EntraSettings>>().Value;
                var missing = settings.MissingSettings().ToList();
                if (missing.Count > 0)
                {
                    throw new InvalidOperationException($"User management is missing settings: {string.Join(", ", missing)}.");
                }
                return new ClientSecretCredential(settings.TenantId, settings.ClientId, settings.ClientSecret);
            });

            // Invitation responses carry redeem URLs, so drop the factory's loggers
            services.AddHttpClient<IGraphApiClient, GraphApiClient>(httpClient =>
            {
                httpClient.BaseAddress = new Uri(GraphApiClient.BaseAddress);
            }).RemoveAllLoggers();

            services.AddScoped<IEntraDirectoryService, EntraDirectoryService>();
            services.AddScoped<UserManagementService>();

            return services;
        }

        /// <summary>
        /// Registers Resend and <see cref="IEmailService"/> once, for whichever features need email
        /// </summary>
        private static void AddResendEmail(IServiceCollection services, IConfiguration configuration)
        {
            if (services.Any(s => s.ServiceType == typeof(IResend)))
            {
                return;
            }

            services.Configure<ResendSettings>(configuration.GetSection(ResendSettings.SectionName));
            services.Configure<PlatformEmailSettings>(configuration.GetSection(PlatformEmailSettings.SectionName));
            services.TryAddSingleton(TimeProvider.System);
            // AddElysianFeatures replaces this with the per-tenant reader; without it the host's values are used
            services.TryAddScoped(typeof(ITenantSettings<>), typeof(HostTenantSettings<>));
            services.AddResend(options => options.ApiToken = configuration[$"{ResendSettings.SectionName}:{nameof(ResendSettings.ApiKey)}"]!);

            // A developer's machine: every email goes to a mail catcher on that machine instead of out through Resend
            var local = configuration.GetSection(LocalEmailSettings.SectionName).Get<LocalEmailSettings>();
            if (local?.IsConfigured == true)
            {
                if (!LocalEmailSettings.IsLoopback(local.SmtpHost))
                {
                    throw new InvalidOperationException(
                        $"{LocalEmailSettings.SectionName}:{nameof(LocalEmailSettings.SmtpHost)} must be this machine (localhost). It is for local development only.");
                }
                services.Configure<LocalEmailSettings>(configuration.GetSection(LocalEmailSettings.SectionName));
                services.TryAddSingleton<ILocalMailbox, SmtpLocalMailbox>();
            }

            // Everything that is sent goes through the sandbox's own check first: an email from a site's sandbox
            // goes to the site's people and nobody else
            services.TryAddTransient<ResendEmailService>();
            services.TryAddTransient<IEmailService>(provider => provider.GetService<PlatformContext>() is { } platform
                ? new SandboxEmailService(provider.GetRequiredService<ResendEmailService>(), platform,
                    provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<SandboxEmailService>>(),
                    provider.GetService<Finbuckle.MultiTenant.Abstractions.IMultiTenantContextAccessor<Domain.Data.ElysianTenantInfo>>())
                : provider.GetRequiredService<ResendEmailService>());
        }

        /// <summary>
        /// Instagram feed: per-tenant tokens in the OAuthToken table (connected with CompleteInstagramConnectionCommand) and a
        /// mirror of recent posts with thumbnails in the public photos container. Requires <see cref="AddAzureStorageFeatures"/>
        /// and <see cref="AddPhotoFeatures"/>. Hosts schedule <c>SyncInstagramPostsCommand</c> and
        /// <c>RefreshInstagramTokenCommand</c> themselves (e.g. timers), with the tenant set.
        /// </summary>
        public static IServiceCollection AddInstagramFeatures(this IServiceCollection services, IConfiguration configuration)
        {
            services.Configure<InstagramSettings>(configuration.GetSection(InstagramSettings.SectionName));

            services.AddMemoryCache();
            services.TryAddSingleton(TimeProvider.System);

            services.AddScoped<IInstagramTokenStore, DbInstagramTokenStore>();

            // The token rides in the query string, so drop the factory's loggers, which write full request URIs.
            // The timeout also covers downloading full-size media for thumbnails.
            services.AddHttpClient<IInstagramService, InstagramService>(httpClient =>
            {
                httpClient.BaseAddress = new Uri("https://graph.instagram.com/");
                httpClient.Timeout = TimeSpan.FromSeconds(60);
            }).RemoveAllLoggers();

            // The app secret and tokens ride in these requests too
            services.AddHttpClient<IInstagramOAuthClient, InstagramOAuthClient>(httpClient =>
            {
                httpClient.Timeout = TimeSpan.FromSeconds(30);
            }).RemoveAllLoggers();

            return services;
        }

        /// <summary>
        /// Online booking against the tenant's Google Calendar: session products, availability, bookings and the
        /// connection's health check. Reads the "Booking" and "GoogleCalendar" sections; the refresh token is per tenant
        /// in the OAuthToken table (connected with ConnectGoogleCalendarCommand). Requires <see cref="AddContactFeatures"/>
        /// (emails and human verification) and <see cref="AddPhotoFeatures"/> (cover photos). Hosts schedule
        /// <c>CheckGoogleCalendarHealthCommand</c> themselves (e.g. a daily timer), with the tenant set, and rate limit bookings.
        /// </summary>
        public static IServiceCollection AddBookingFeatures(this IServiceCollection services, IConfiguration configuration)
        {
            services.Configure<BookingSettings>(configuration.GetSection(BookingSettings.SectionName));
            services.Configure<GoogleCalendarSettings>(configuration.GetSection(GoogleCalendarSettings.SectionName));

            services.TryAddSingleton(TimeProvider.System);

            services.AddScoped<IGoogleTokenStore, DbGoogleTokenStore>();
            services.AddSingleton<IGoogleOAuthClient, GoogleOAuthClient>();
            services.AddScoped<IGoogleAccessTokenProvider, GoogleAccessTokenProvider>();
            // Google's for a real site, and a stand-in for a site's sandbox
            services.AddScoped<GoogleCalendarService>();
            services.AddScoped<SandboxCalendarService>();
            services.AddScoped<IGoogleCalendarService>(provider => new TenantCalendarService(
                provider.GetRequiredService<Finbuckle.MultiTenant.Abstractions.IMultiTenantContextAccessor<Domain.Data.ElysianTenantInfo>>(),
                provider.GetRequiredService<GoogleCalendarService>, provider.GetRequiredService<SandboxCalendarService>()));
            services.AddScoped<BookingAvailabilityService>();
            services.AddScoped<BookingMailer>();

            // Taking a booking looks at whether a deposit is due, so a host with Booking always has these.
            // With no Stripe key configured they offer nothing and call nothing.
            services.AddPaymentFeatures(configuration);

            return services;
        }

        /// <summary>
        /// What a site costs, and the prices for it on the platform's own Stripe account. With no key
        /// configured the amounts can still be set, and nothing calls Stripe.
        /// </summary>
        public static IServiceCollection AddBillingFeatures(this IServiceCollection services, IConfiguration configuration)
        {
            services.Configure<StripeSettings>(configuration.GetSection(StripeSettings.SectionName));

            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton<IBillingGateway, StripeBillingGateway>();

            // Buying a site. Closed unless the Billing settings open it.
            services.Configure<BillingSettings>(configuration.GetSection(BillingSettings.SectionName));
            services.Configure<PlatformDomainSettings>(configuration.GetSection(PlatformDomainSettings.SectionName));
            services.TryAddScoped<Application.Features.Billing.SiteOrders>();
            services.TryAddScoped<Application.Features.Billing.SiteBilling>();
            services.TryAddScoped<Application.Features.Billing.SiteBillingActions>();
            services.TryAddScoped<Application.Features.Billing.SitePlanReader>();

            return services;
        }

        /// <summary>
        /// A payment account for each tenant, under the platform's own Stripe account. With no key configured
        /// nothing is offered to any tenant, and nothing calls Stripe.
        /// </summary>
        public static IServiceCollection AddPaymentFeatures(this IServiceCollection services, IConfiguration configuration)
        {
            services.Configure<StripeSettings>(configuration.GetSection(StripeSettings.SectionName));

            services.TryAddSingleton(TimeProvider.System);

            services.TryAddSingleton<StripePaymentGateway>();
            // The platform's sandbox beside its own key, for a site's sandbox and for test payments on a site
            // whose payments are in sandbox
            services.TryAddSingleton<IPaymentGateways>(provider => new StripePaymentGateways(provider.GetRequiredService<StripePaymentGateway>(),
                provider.GetRequiredService<IOptions<StripeSettings>>(), provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<StripePaymentGateways>>()));
            // What everything is handed: the one of the two that the tenant may use
            services.TryAddSingleton<IPaymentGateway, TenantPaymentGateway>();
            services.TryAddScoped<PaymentConnections>();
            services.TryAddScoped<Deposits>();
            services.TryAddScoped<BookingPayments>();
            services.TryAddScoped<BookingApprovals>();
            // Removing what was made through a site's test link
            services.TryAddScoped<TestCleanup>();
            services.TryAddScoped<Elysian.Application.Features.Invoices.InvoicePayments>();
            // A shop's invoice on its order desk
            services.TryAddScoped<Elysian.Application.Features.Invoices.InvoiceOrders>();
            // A guest paying for a stay on a stays site
            services.TryAddScoped<Elysian.Application.Features.Stays.StayPayments>();
            // A guest asking first and the owner answering, and the rest of a stay paid in two parts
            services.TryAddScoped<Elysian.Application.Features.Stays.StayRequests>();
            // Other sites' calendars for a stays property, read from addresses owners paste in: only ever through
            // the handler that connects to public addresses and nothing else
            services.AddHttpClient<IStayFeedFetcher, StayFeedFetcher>().ConfigurePrimaryHttpMessageHandler(StayFeedFetcher.NewHandler);
            services.TryAddScoped<Elysian.Application.Features.Stays.StayFeeds>();
            services.Configure<StaySettings>(configuration.GetSection(StaySettings.SectionName));
            // A stay after it is booked: changing it, everything about it on one page, cleans, reviews and the hour's work
            services.TryAddScoped<Elysian.Application.Features.Stays.StayChanges>();
            services.TryAddScoped<Elysian.Application.Features.Stays.StayReservations>();
            services.TryAddScoped<Elysian.Application.Features.Stays.StayCleans>();
            services.TryAddScoped<Elysian.Application.Features.Stays.StayReviewWork>();
            services.TryAddScoped<Elysian.Application.Features.Stays.StaySweeps>();
            // Claude reading a pasted listing and putting photos with their rooms
            services.Configure<StayAssistantSettings>(configuration.GetSection(StayAssistantSettings.SectionName));
            services.Configure<AnthropicSettings>(configuration.GetSection("Anthropic"));
            services.AddHttpClient(AnthropicStayAssistant.PictureClient, httpClient => httpClient.Timeout = TimeSpan.FromSeconds(15));
            services.TryAddSingleton<Elysian.Application.Features.Stays.IStayAssistant, AnthropicStayAssistant>();
            services.TryAddScoped<Elysian.Application.Features.Stays.StayAssistance>();

            // A shop's orders: what a cart comes to, what an order holds while it is paid for, and the payment itself
            services.Configure<ShopPlatformSettings>(configuration.GetSection(ShopPlatformSettings.SectionName));
            services.TryAddScoped<Elysian.Application.Features.Shop.ShopHolds>();
            services.TryAddScoped<Elysian.Application.Features.Shop.IShopCalendar, Elysian.Application.Features.Shop.GoogleShopCalendar>();
            services.TryAddScoped<Elysian.Application.Features.Shop.ShopCalendarSync>();
            services.TryAddScoped<Elysian.Application.Features.Shop.ShopPayments>();
            services.TryAddScoped<Elysian.Application.Features.Shop.ShopCarts>();
            services.TryAddScoped<Elysian.Application.Features.Shop.ShopOrderActions>();
            services.TryAddScoped<Elysian.Application.Features.Shop.ShopOrderChanger>();
            services.TryAddScoped<Elysian.Application.Features.Shop.ShopStockBook>();

            // Bringing a shop's items in from a file, and their photos from the addresses in it
            services.TryAddSingleton<Elysian.Application.Features.Shop.ShopImportSources>();
            services.TryAddScoped<Elysian.Application.Features.Shop.ShopImportReader>();
            services.TryAddScoped<Elysian.Application.Features.Shop.ShopImportRunner>();
            services.TryAddSingleton<IShopImportQueue>(new AzureShopImportQueue(configuration));
            services.Configure<ShopImportSettings>(configuration.GetSection(ShopImportSettings.SectionName));
            services.Configure<AnthropicSettings>(configuration.GetSection("Anthropic"));
            services.TryAddSingleton<Elysian.Application.Features.Shop.IShopImportAssistant, AnthropicShopImportAssistant>();
            services.TryAddScoped<Elysian.Application.Features.Shop.ShopImportAssistance>();
            services.AddHttpClient<IShopPhotoFetcher, ShopPhotoFetcher>().ConfigurePrimaryHttpMessageHandler(StayFeedFetcher.NewHandler);

            // Copying them from a Square account. Its tokens are kept encrypted with the key bank connections are
            // (PlaidSettings:TokenEncryptionKey, from AddFinancialFeatures): with no key, or no Square app, it isn't
            // offered. The app's secret and the tokens ride in these requests, so the factory's loggers are dropped.
            services.Configure<SquareSettings>(configuration.GetSection(SquareSettings.SectionName));
            services.AddMemoryCache();
            services.TryAddSingleton<IAccessTokenProtector, AccessTokenProtector>();
            services.AddHttpClient<ISquareClient, SquareClient>(httpClient => httpClient.Timeout = TimeSpan.FromSeconds(30)).RemoveAllLoggers();
            services.TryAddScoped<Elysian.Application.Features.Shop.SquareAccounts>();

            return services;
        }
    }
}
