using Microsoft.AspNetCore.Http;
using TransactionProcessing.ClientProxyBase;
using TransactionProcessing.Shared.IntegrationTesting.TestContainers;
using TransactionProcessing.UnionResults;
using Results = TransactionProcessing.UnionResults.Results;

namespace MessagingService.IntegrationTests.Common
{
    using Client;
    using global::TransactionProcessing.Shared.IntegrationTesting;
    using global::TransactionProcessing.Shared.Serialisation;
    using Microsoft.Data.SqlClient;
    using SecurityService.Client;
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Net.Http;
    using System.Threading;
    using System.Threading.Tasks;
    
    /// <summary>
    /// 
    /// </summary>
    /// <seealso cref="DockerHelper" />
    public class DockerHelper : global::TransactionProcessing.Shared.IntegrationTesting.Docker.NewDockerHelper
    {
        #region Fields

        /// <summary>
        /// The security service client
        /// </summary>
        public ISecurityServiceClient SecurityServiceClient;

        /// <summary>
        /// The messaging service client
        /// </summary>
        public IMessagingServiceClient MessagingServiceClient;

        /// <summary>
        /// The testing context
        /// </summary>
        private readonly TestingContext TestingContext;

        #endregion

        #region Constructors

        /// <summary>
        /// Initializes a new instance of the <see cref="DockerHelper"/> class.
        /// </summary>
        /// <param name="logger">The logger.</param>
        /// <param name="testingContext">The testing context.</param>
        public DockerHelper() : base()
        {
            this.TestingContext = new TestingContext();     
            this.TestId = Guid.NewGuid();
        }

        #endregion

        #region Methods

        public override async Task StopContainersForScenarioRun(DockerServices dockerServices) {
            await base.StopContainersForScenarioRun(dockerServices).ConfigureAwait(false);

            // Shared SQL can contain catalogs from multiple services for this scenario.
            if (!this.UseSharedSql || this.SharedSql is null || this.TestId == Guid.Empty ||
                this.Containers.Count != 0 || this.TestNetworks.Count != 0)
                return;

            SqlServerTestRunFixture sql = this.SharedSql;
            SqlConnectionStringBuilder connectionString = new() {
                DataSource = $"127.0.0.1,{sql.MappedPort}",
                InitialCatalog = "master",
                UserID = sql.UserName,
                Password = sql.Password,
                Encrypt = false,
                Pooling = false,
                ConnectTimeout = 10
            };
            String testIdMarker = $"-{this.TestId:D}";
            List<String> databases = new();
            await using SqlConnection connection = new(connectionString.ConnectionString);
            await connection.OpenAsync(CancellationToken.None).ConfigureAwait(false);
            await using (SqlCommand find = new("SELECT name FROM sys.databases WHERE CHARINDEX(@testIdMarker, name) > 0", connection)) {
                find.Parameters.AddWithValue("@testIdMarker", testIdMarker);
                await using SqlDataReader reader = await find.ExecuteReaderAsync().ConfigureAwait(false);
                while (await reader.ReadAsync().ConfigureAwait(false)) {
                    String name = reader.GetString(0);
                    if (IsScenarioDatabase(name, this.TestId))
                        databases.Add(name);
                }
            }

            List<Exception> errors = new();
            foreach (String name in databases) {
                try {
                    // Only catalogs with this scenario's ID and an optional resource GUID are eligible.
                    await using SqlCommand drop = new(@"
DECLARE @sql nvarchar(max) = N'ALTER DATABASE ' + QUOTENAME(@name) +
    N' SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE ' + QUOTENAME(@name);
EXEC sys.sp_executesql @sql;", connection);
                    drop.Parameters.AddWithValue("@name", name);
                    drop.CommandTimeout = 120;
                    await drop.ExecuteNonQueryAsync().ConfigureAwait(false);
                    this.Trace($"Dropped scenario database [{name}]");
                }
                catch (Exception exception) {
                    errors.Add(new InvalidOperationException($"Failed to drop scenario database [{name}].", exception));
                }
            }

            if (errors.Count > 0)
                throw new AggregateException("Failed to clean up databases for the scenario.", errors);
        }

        internal static Boolean IsScenarioDatabase(String name, Guid testId) {
            if (testId == Guid.Empty || String.IsNullOrEmpty(name))
                return false;

            String marker = $"-{testId:D}";
            Int32 markerIndex = name.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (markerIndex <= 0)
                return false;

            String suffix = name.Substring(markerIndex + marker.Length);
            return suffix.Length == 0 ||
                   (suffix.StartsWith("-", StringComparison.Ordinal) && Guid.TryParseExact(suffix.Substring(1), "D", out _));
        }

        protected override async Task<Result> CreateSubscription(EndpointDefinition endpointDefinition, String indexName, String tag, CancellationToken cancellationToken) {
            if (endpointDefinition == null) {
                return Results.Fail("Endpoint definition must not be null");
            }

            if (this.SubscriptionServiceClient == null) {
                return Results.Fail("SubscriptionServiceClient needs initialised");
            }

            // Check if the endpoint exists already
            SubscriptionApiResponse<IReadOnlyCollection<EndpointDefinition>> existingEndpoints = await this.SubscriptionServiceClient.GetEndpointsAsync(cancellationToken);
            if (existingEndpoints.IsSuccessStatusCode == false) {
                return Results.Fail($"Error getting existing endpoints Status Code = {existingEndpoints.StatusCode}");
            }


            if (existingEndpoints.Value.SingleOrDefault(s => s.Url == endpointDefinition.Url) == null) {
                // Need to create a new endpoint here
                SubscriptionApiResponse<EndpointDefinition> result = await this.SubscriptionServiceClient.CreateEndpointAsync(endpointDefinition, cancellationToken);
                if (result.IsSuccessStatusCode == false)
                    return Results.Fail($"Error creating endpoint name {endpointDefinition.Name} Status Code = {result.StatusCode}");
            }

            String subscriptionId = $"{indexName}_{endpointDefinition.Name}_{tag}";

            SubscriptionApiResponse<IReadOnlyCollection<SubscriptionDefinition>> subscriptionConfigList = await this.SubscriptionServiceClient.GetSubscriptionConfigurationsAsync(cancellationToken);

            if (!subscriptionConfigList.IsSuccessStatusCode)
                return Results.Fail($"Error getting subscription configurations Status Code = {subscriptionConfigList.StatusCode}");

            if (subscriptionConfigList.Value.SingleOrDefault(x => x.SubscriptionId == subscriptionId) == null) {
                SubscriptionConfigurationRequest subscriptionConfigurationRequest = new();
                subscriptionConfigurationRequest = subscriptionConfigurationRequest with {
                    ContinueOnParked = true,
                    CheckpointBatchSize = 100,
                    EndpointUrl = endpointDefinition.Url,
                    RetryDelaySeconds = 5,
                    RetryMaxAttempts = 2,
                    SecondaryIndexName = indexName,
                    SoftDeleteParked = true,
                    SubscriptionId = subscriptionId,
                    Tag = tag,
                    TimeoutSeconds = 60,
                };

                SubscriptionApiResponse<SubscriptionDefinition> result = await this.SubscriptionServiceClient.CreateSubscriptionConfigurationAsync(subscriptionConfigurationRequest, cancellationToken);
                if (result.IsSuccessStatusCode == false)
                    return Results.Fail($"Error subscription configuration id {subscriptionConfigurationRequest.SubscriptionId} Status Code = {result.StatusCode}");
            }

            return Results.Ok();
        }

        public String AccessToken;

        public override async Task StartContainersForScenarioRun(String scenarioName, DockerServices dockerServices, CancellationToken cancellationToken)
        {
            await base.StartContainersForScenarioRun(scenarioName, dockerServices, cancellationToken);

            // Setup the base address resolvers
            String SecurityServiceBaseAddressResolver(String api) => $"https://127.0.0.1:{this.HostPorts[ContainerType.SecurityService]}";
            String MessagingServiceBaseAddressResolver(String api) => $"https://localhost:{this.HostPorts[ContainerType.MessagingService]}";
            
            HttpClient httpClient = CreateHttpClient();

            /*Int32 messagingPort = this.MessagingServicePort;
            try
            {
                using HttpResponseMessage messagingHealthResponse = await httpClient.GetAsync(
                    $"https://localhost:{messagingPort}/health",
                    cancellationToken).ConfigureAwait(false);
                messagingHealthResponse.EnsureSuccessStatusCode();
            }
            catch (HttpRequestException httpsException)
            {
                String httpProbeResult;
                using CancellationTokenSource diagnosticTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                diagnosticTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                try
                {
                    using HttpResponseMessage httpResponse = await httpClient.GetAsync(
                        $"http://localhost:{messagingPort}/health",
                        diagnosticTimeout.Token).ConfigureAwait(false);
                    httpProbeResult = $"HTTP returned {(Int32)httpResponse.StatusCode} ({httpResponse.StatusCode}).";
                }
                catch (Exception httpException) when (httpException is HttpRequestException or OperationCanceledException)
                {
                    httpProbeResult = $"HTTP probe failed with {httpException.GetType().Name}: {httpException.Message}";
                }

                throw new HttpRequestException(
                    $"HTTPS health probe to localhost:{messagingPort} failed. {httpProbeResult}",
                    httpsException);
            }*/
            
            this.SecurityServiceClient = new SecurityServiceClient(SecurityServiceBaseAddressResolver, httpClient, Serialise, Deserialise);
            this.MessagingServiceClient = new MessagingServiceClient(MessagingServiceBaseAddressResolver, httpClient, Serialise, Deserialise);

            var bootstrapToken = await this.SecurityServiceClient.GetToken("management-bootstrap", "management-bootstrap-secret", CancellationToken.None);
            if (bootstrapToken.Value is not Success<SecurityService.DataTransferObjects.TokenResponse> success ||
                String.IsNullOrWhiteSpace(success.Value?.AccessToken))
            {
                throw new InvalidOperationException("Unable to obtain the integration-test management bootstrap token.");
            }
            this.AccessToken = success.Value.AccessToken;
        }

        //protected override IReadOnlyList<IReadOnlyList<DockerServices>> GetStartupGroups()
        //{
        //    List<IReadOnlyList<DockerServices>> startupGroups = new();

        //    foreach (IReadOnlyList<DockerServices> group in base.GetStartupGroups())
        //    {
        //        if (group.Contains(DockerServices.MessagingService))
        //        {
        //            startupGroups.Add(new[] { DockerServices.MessagingService });

        //            DockerServices[] remainingServices = group
        //                .Where(service => service != DockerServices.MessagingService)
        //                .ToArray();

        //            if (remainingServices.Length > 0)
        //            {
        //                startupGroups.Add(remainingServices);
        //            }
        //        }
        //        else
        //        {
        //            startupGroups.Add(group);
        //        }
        //    }

        //    return startupGroups;
        //}

        //public override DotNet.Testcontainers.Builders.ContainerBuilder SetupMessagingServiceContainer()
        //{
        //    if (this.IntegrationTestCertificate is null)
        //    {
        //        throw new InvalidOperationException("Integration test certificate was not initialised before MessagingService container setup.");
        //    }

        //    this.SkipHealthChecks = true;
        //    this.AdditionalVariables[ContainerType.MessagingService] = new Dictionary<String, String>
        //    {
        //        ["ServiceOptions:KestrelOptions:Path"] = this.IntegrationTestCertificate.GetContainerCertificatePath(),
        //        ["ServiceOptions:KestrelOptions:Password"] = this.IntegrationTestCertificate.Password
        //    };

        //    return base.SetupMessagingServiceContainer()
        //        .WithEnvironment("AppSettings:MessagingServiceApi", $"https://messaging{this.TestId:N}:5006")
        //        .WithResourceMapping(
        //            this.IntegrationTestCertificate.CertificateDirectory,
        //            this.IntegrationTestCertificate.ContainerCertificateDirectory);
        //}

        //public override DotNet.Testcontainers.Builders.ContainerBuilder SetupSecurityServiceContainer()
        //{
        //    this.SkipHealthChecks = false;
        //    return base.SetupSecurityServiceContainer();
        //}
        #endregion

        //public override Dictionary<String, String> GetAdditionalVariables(ContainerType containerType) {
        //    Dictionary<String, String> variables = base.GetAdditionalVariables(containerType);
        //    if (containerType == ContainerType.CallbackHandler) {
        //        variables["ASPNETCORE_ENVIRONMENT"] = "IntegrationTest";
        //    }

        //    variables["CONFIG_SERVICE_URL"] = $"https://{this.ConfigServiceContainerName}:{DockerPorts.ConfigServiceDockerPort}";

        //    return variables;
        //}

        String Serialise(Object arg)
        {
            return StringSerialiser.Serialise<Object>(arg, new SerialiserOptions(SerialiserPropertyFormat.SnakeCase));
        }

        Object Deserialise(String arg, Type type)
        {
            return StringSerialiser.DeserializeObject<Object>(arg, type, new SerialiserOptions(SerialiserPropertyFormat.SnakeCase));
        }

        private HttpClient CreateHttpClient() {
            // Set up test HttpContext
            DefaultHttpContext context = new();
            context.TraceIdentifier = this.TestId.ToString();

            HttpContextAccessor httpContextAccessor = new()
            {
                HttpContext = context
            };

            // Configure inner-most handler with SSL bypass
            HttpClientHandler clientHandler = new()
            {
                UseProxy = false,
                ServerCertificateCustomValidationCallback = (message, cert, chain, errors) => true
            };

            // Wrap with CorrelationIdHandler
            CorrelationIdHandler correlationHandler = new CorrelationIdHandler(httpContextAccessor)
            {
                InnerHandler = clientHandler
            };

            // Create HttpClient
            HttpClient client = new HttpClient(correlationHandler);

            return client;
        }
    }
}
