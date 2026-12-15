using Lamar;
using Lamar.Microsoft.DependencyInjection;
using MessagingService.Bootstrapper;
using MessagingService.Common;
using MessagingService.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NLog;
using NLog.Extensions.Logging;
using Sentry.Extensibility;
using TransactionProcessing.Shared.Extensions;
using TransactionProcessing.Shared.General;
using TransactionProcessing.Shared.Logger;
using TransactionProcessing.Shared.Middleware;
using TransactionProcessing.Shared.Serialisation;
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Net.Http;
using System.Reflection;
using TransactionProcessing.ApiDefaults;
using TransactionProcessing.CertificateDefaults;
using TransactionProcessing.ConfigurationService;

namespace MessagingService;

[ExcludeFromCodeCoverage]
public static class Program
{
    public static void Main(string[] args)
    {
        ConfigureLogging();

        string assemblyDirectory = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)
                                   ?? AppContext.BaseDirectory;
        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            ContentRootPath = assemblyDirectory
        });

        builder.Host.UseWindowsService();
        builder.Logging.AddConsole();
        builder.Logging.AddNLog();

        bool isIntegrationTest = builder.Environment.IsEnvironment("IntegrationTest");
        // Now get the values from the config
        IReadOnlySet<IConfigurationProvider> trackedProviders = builder.Configuration.TrackConfigurationProviders(configuration => {
            configuration.AddConfigurationService(options => {
                string? configServiceUrl = Environment.GetEnvironmentVariable("CONFIG_SERVICE_URL");
                string baseAddress = string.IsNullOrWhiteSpace(configServiceUrl)
                    ? configuration["ConfigurationHost:BaseAddress"]!
                    : configServiceUrl;
                options.BaseAddress = new Uri(baseAddress);
                options.ServiceId = configuration["ConfigurationHost:ServiceId"]!;
                options.ApiKey = configuration["ConfigurationHost:ApiKey"]!;

                if (isIntegrationTest) {
                    options.HttpClient = new HttpClient(new HttpClientHandler {
                                                                                  ServerCertificateCustomValidationCallback = (message, cert, chain, errors) => true
                                                                              });
                }
            });

            configuration.AddInMemoryCollection(new Dictionary<string, string?> {
                                                                                    ["HealthMonitoring:Service:Version"] =
                                                                                        Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "0.0.0.0"
                                                                                });

            // Add any other sources you want the endpoint to include here.

        });
        builder.Configuration.AddEnvironmentVariables();

        ConfigureCertificateDefaults(builder);
        
        ConfigurationReader.Initialise(builder.Configuration);
        ConfigureSentry(builder);

        builder.Services.AddHostedService<SubscriptionPreWarmHostedService>();

        builder.Host.UseLamar((_, services) =>
        {
            IConfiguration configuration = builder.Configuration;
            services.IncludeRegistry(new MediatorRegistry());
            services.IncludeRegistry(new RepositoryRegistry(configuration));
            services.IncludeRegistry(new MiddlewareRegistry(configuration));
            services.IncludeRegistry(new DomainServiceRegistry());
            services.IncludeRegistry(new DomainEventHandlerRegistry(configuration));
            services.IncludeRegistry(new MessagingProxyRegistry(configuration));
            services.IncludeRegistry(new SerialiserRegistry());
        });

        WebApplication app = builder.Build();
        ConfigureApplication(app, trackedProviders);
        app.Run();
    }

    internal static void ConfigureCertificateDefaults(WebApplicationBuilder builder)
    {
        const string reloadEnabledKey = "ServiceOptions:KestrelOptions:ReloadEnabled";
        if (builder.Configuration[reloadEnabledKey] is null)
        {
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                [reloadEnabledKey] = "true"
            });
        }

        builder.WebHost.ConfigureTransactionProcessingHttps();
    }
    
    private static void ConfigureLogging()
    {
        string nlogConfigPath = Path.Combine(Directory.GetCurrentDirectory(), "nlog.config");

        LogManager.Setup(b =>
        {
            b.SetupLogFactory(setup =>
            {
                setup.AddCallSiteHiddenAssembly(typeof(NlogLogger).Assembly);
                setup.AddCallSiteHiddenAssembly(typeof(TransactionProcessing.Shared.Logger.Logger).Assembly);
                setup.AddCallSiteHiddenAssembly(typeof(TenantMiddleware).Assembly);
            });
            b.LoadConfigurationFromFile(nlogConfigPath);
        });
    }
    
    private static string GetHttpsHealthUrl(string? healthUrl)
    {
        if (!Uri.TryCreate(healthUrl, UriKind.Absolute, out Uri? uri))
        {
            return "https://localhost:5006/healthui";
        }

        UriBuilder uriBuilder = new(uri)
        {
            Scheme = Uri.UriSchemeHttps,
            Port = 5006
        };

        return uriBuilder.Uri.ToString();
    }

    private static void ConfigureSentry(WebApplicationBuilder builder)
    {
        IConfiguration configuration = builder.Configuration;
        IHostEnvironment environment = builder.Environment;
        IConfigurationSection sentrySection = configuration.GetSection("SentryConfiguration");

        if (sentrySection.Exists() && environment.IsDevelopment() == false)
        {
            builder.WebHost.UseSentry(options =>
            {
                options.Dsn = configuration["SentryConfiguration:Dsn"];
                options.SendDefaultPii = true;
                options.MaxRequestBodySize = RequestSize.Always;
                options.CaptureBlockingCalls = configuration.GetValue("SentryConfiguration:CaptureBlockingCalls", false);
                options.IncludeActivityData = configuration.GetValue("SentryConfiguration:IncludeActivityData", false);
                options.Release = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "unknown";
            });
        }
    }

    private static void ConfigureApplication(WebApplication app, IReadOnlySet<IConfigurationProvider> trackedProviders)
    {
        if (app.Environment.IsDevelopment())
        {
            app.UseDeveloperExceptionPage();
        }

        NLog.Logger logger = LogManager.GetLogger("MessagingService");
        TransactionProcessing.Shared.Logger.Logger.Initialise(logger, "messagingservice");
        ((IConfigurationRoot)app.Configuration).LogConfiguration(TransactionProcessing.Shared.Logger.Logger.LogWarning);

        IStringSerialiser serialiser = app.Services.GetRequiredService<IStringSerialiser>();
        StringSerialiser.Initialise(serialiser);

        foreach (KeyValuePair<Type, string> type in TypeMap.Map)
        {
            TransactionProcessing.Shared.Logger.Logger.LogInformation($"Type name {type.Value} mapped to {type.Key.Name}");
        }

        app.UseMiddleware<TenantMiddleware>();
        app.AddRequestResponseLogging();
        app.AddExceptionHandler();

        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();

        app.MapEmailEndpoints();
        app.MapSMSEndpoints();
        app.MapDomainEventEndpoint();
        app.MapConfigurationEndpoint(trackedProviders);

        app.MapHealthChecks("health", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
        {
            Predicate = _ => true,
            ResponseWriter = TransactionProcessing.Shared.HealthChecks.HealthCheckMiddleware.WriteResponse
        })
            .WithName("HealthCheck")
            .WithMetadata(
                new EndpointSummaryMetadata("Checks the health of the Messaging Service"),
                new EndpointDescriptionMetadata("Returns the health status of the service and its configured dependency checks."));
        app.MapHealthChecks("healthui", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
        {
            Predicate = _ => true,
            ResponseWriter = HealthChecks.UI.Client.UIResponseWriter.WriteHealthCheckUIResponse
        })
            .WithName("HealthCheckUi")
            .WithMetadata(
                new EndpointSummaryMetadata("Returns health details for the health-check UI"),
                new EndpointDescriptionMetadata("Returns the health-check data formatted for the health monitoring UI."));

        app.UseApiDefaults();
    }

    private sealed record EndpointSummaryMetadata(string Summary) : IEndpointSummaryMetadata;

    private sealed record EndpointDescriptionMetadata(string Description) : IEndpointDescriptionMetadata;
}
