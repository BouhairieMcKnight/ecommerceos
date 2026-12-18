using Amazon.CDK;
using Distribution = Amazon.CDK.AWS.CloudFront.Distribution;
using Amazon.CDK.AWS.CloudFront;
using Amazon.CDK.AWS.CloudFront.Origins;
using Amazon.CDK.AWS.EC2;
using Amazon.CDK.AWS.Ecr.Assets;
using Amazon.CDK.AWS.ECS;
using Amazon.CDK.AWS.ElastiCache;
using Amazon.CDK.AWS.ElasticLoadBalancingV2;
using Amazon.CDK.AWS.Logs;
using Amazon.CDK.AWS.MSK;
using Amazon.CDK.AWS.RDS;
using Amazon.CDK.AWS.S3;
using Amazon.CDK.AWS.Cognito;
using Amazon.CDK.CustomResources;
using Constructs;
using EcsSecret = Amazon.CDK.AWS.ECS.Secret;
using HealthCheck = Amazon.CDK.AWS.ElasticLoadBalancingV2.HealthCheck;
using Protocol = Amazon.CDK.AWS.ElasticLoadBalancingV2.Protocol;
using SmSecret = Amazon.CDK.AWS.SecretsManager.Secret;
using SecretProps = Amazon.CDK.AWS.SecretsManager.SecretProps;
using SecretStringGenerator = Amazon.CDK.AWS.SecretsManager.SecretStringGenerator;

namespace ECommerceOS.Deploy.Aws;

public sealed record DeploymentSettings
{
    public required string EnvironmentName { get; init; }
    public required string SenderEmail { get; init; }
    public string? CertificateArn { get; init; }
    public string? PublicUrl { get; init; }
    public required string PlatformFeePercent { get; init; }
    public required string RepositoryRoot { get; init; }
}

/// <summary>
/// Local Aspire resource → AWS service:
///   PostgreSQL       → Amazon RDS for PostgreSQL (one instance, one database per service)
///   Kafka            → Amazon MSK (2 brokers) + Confluent Schema Registry on Fargate
///   Redis            → Amazon ElastiCache for Redis
///   Azurite/LocalStack → Amazon S3 + CloudFront (catalog images)
///   Cognito emulator → Amazon Cognito, sending its email through Amazon SES
///   user secrets     → AWS Secrets Manager (injected as environment variables)
///   service discovery → ECS Service Connect (same short names as Aspire: paymentservice, catalogservice, ...)
///   YARP/Ocelot port 8001 → Application Load Balancer in front of the Ocelot gateway
/// </summary>
public sealed class ECommerceOsStack : Stack
{
    private const string Namespace = "ecommerceos.local";
    private const int HttpPort = 8080;
    private const int GrpcPort = 8081;
    private const int KafkaBrokers = 2;

    private readonly DeploymentSettings _settings;
    private readonly Cluster _cluster;
    private readonly SecurityGroup _servicesSecurityGroup;
    private readonly Dictionary<string, string> _commonEnvironment;
    private readonly Dictionary<string, EcsSecret> _commonSecrets;

    public ECommerceOsStack(Construct scope, string id, DeploymentSettings settings, IStackProps props)
        : base(scope, id, props)
    {
        _settings = settings;

        // ---------- Network ----------
        var vpc = new Vpc(this, "Vpc", new VpcProps
        {
            MaxAzs = 2,
            NatGateways = 1
        });
        var privateSubnets = new SubnetSelection { SubnetType = SubnetType.PRIVATE_WITH_EGRESS };

        _servicesSecurityGroup = new SecurityGroup(this, "ServicesSg", new SecurityGroupProps
        {
            Vpc = vpc,
            Description = "ECommerceOS ECS tasks"
        });
        // Service Connect traffic between tasks.
        _servicesSecurityGroup.AddIngressRule(_servicesSecurityGroup, Port.AllTcp(), "Service-to-service");

        // ---------- Secrets ----------
        // Fill in the Stripe values after the first deploy (see deploy/README.md).
        // JwtSecret and the Google values are no longer read. They stay because any change to GenerateSecretString
        // makes CloudFormation generate the whole secret again, which would erase the Stripe values.
        var appSecret = new SmSecret(this, "AppSecrets", new SecretProps
        {
            SecretName = $"ecommerceos/{settings.EnvironmentName}/app",
            Description = "ECommerceOS application secrets. Replace the empty Stripe values.",
            GenerateSecretString = new SecretStringGenerator
            {
                SecretStringTemplate =
                    """{"StripeApiKey":"","StripeWebhookSecret":"","StripeConnectWebhookSecret":"","GoogleClientId":"","GoogleClientSecret":""}""",
                GenerateStringKey = "JwtSecret",
                PasswordLength = 64,
                ExcludePunctuation = true
            }
        });

        // ---------- PostgreSQL (RDS) ----------
        var dbSecurityGroup = new SecurityGroup(this, "DatabaseSg", new SecurityGroupProps { Vpc = vpc });
        dbSecurityGroup.AddIngressRule(_servicesSecurityGroup, Port.Tcp(5432), "Services to PostgreSQL");

        var database = new DatabaseInstance(this, "Postgres", new DatabaseInstanceProps
        {
            Engine = DatabaseInstanceEngine.Postgres(new PostgresInstanceEngineProps
            {
                Version = PostgresEngineVersion.VER_16
            }),
            Vpc = vpc,
            VpcSubnets = privateSubnets,
            SecurityGroups = [dbSecurityGroup],
            InstanceType = Amazon.CDK.AWS.EC2.InstanceType.Of(InstanceClass.BURSTABLE4_GRAVITON, InstanceSize.SMALL),
            Credentials = Credentials.FromGeneratedSecret("postgres", new CredentialsBaseOptions
            {
                SecretName = $"ecommerceos/{settings.EnvironmentName}/postgres"
            }),
            AllocatedStorage = 20,
            MaxAllocatedStorage = 100,
            StorageEncrypted = true,
            BackupRetention = Duration.Days(7),
            DeletionProtection = true,
            RemovalPolicy = RemovalPolicy.SNAPSHOT
        });

        // ---------- Redis (ElastiCache) ----------
        var redisSecurityGroup = new SecurityGroup(this, "RedisSg", new SecurityGroupProps { Vpc = vpc });
        redisSecurityGroup.AddIngressRule(_servicesSecurityGroup, Port.Tcp(6379), "Services to Redis");

        var redisSubnets = new CfnSubnetGroup(this, "RedisSubnets", new CfnSubnetGroupProps
        {
            Description = "ECommerceOS Redis",
            SubnetIds = vpc.PrivateSubnets.Select(s => s.SubnetId).ToArray()
        });

        var redis = new CfnCacheCluster(this, "Redis", new CfnCacheClusterProps
        {
            Engine = "redis",
            CacheNodeType = "cache.t4g.micro",
            NumCacheNodes = 1,
            CacheSubnetGroupName = redisSubnets.Ref,
            VpcSecurityGroupIds = [redisSecurityGroup.SecurityGroupId]
        });

        // ---------- Kafka (MSK) ----------
        var kafkaSecurityGroup = new SecurityGroup(this, "KafkaSg", new SecurityGroupProps { Vpc = vpc });
        kafkaSecurityGroup.AddIngressRule(_servicesSecurityGroup, Port.Tcp(9092), "Services to Kafka (plaintext, in-VPC)");

        const string kafkaVersion = "3.6.0";
        var kafkaConfiguration = new CfnConfiguration(this, "KafkaConfiguration", new CfnConfigurationProps
        {
            Name = $"ecommerceos-{settings.EnvironmentName}",
            KafkaVersionsList = [kafkaVersion],
            ServerProperties = string.Join('\n',
                "auto.create.topics.enable=true",
                $"default.replication.factor={KafkaBrokers}",
                "min.insync.replicas=1",
                "num.partitions=1")
        });

        var kafka = new Amazon.CDK.AWS.MSK.CfnCluster(this, "Kafka", new Amazon.CDK.AWS.MSK.CfnClusterProps
        {
            ClusterName = $"ecommerceos-{settings.EnvironmentName}",
            KafkaVersion = kafkaVersion,
            NumberOfBrokerNodes = KafkaBrokers,
            BrokerNodeGroupInfo = new Amazon.CDK.AWS.MSK.CfnCluster.BrokerNodeGroupInfoProperty
            {
                InstanceType = "kafka.t3.small",
                ClientSubnets = vpc.PrivateSubnets.Select(s => s.SubnetId).ToArray(),
                SecurityGroups = [kafkaSecurityGroup.SecurityGroupId],
                StorageInfo = new Amazon.CDK.AWS.MSK.CfnCluster.StorageInfoProperty
                {
                    EbsStorageInfo = new Amazon.CDK.AWS.MSK.CfnCluster.EBSStorageInfoProperty { VolumeSize = 20 }
                }
            },
            ConfigurationInfo = new Amazon.CDK.AWS.MSK.CfnCluster.ConfigurationInfoProperty
            {
                Arn = kafkaConfiguration.AttrArn,
                Revision = kafkaConfiguration.AttrLatestRevisionRevision
            },
            ClientAuthentication = new Amazon.CDK.AWS.MSK.CfnCluster.ClientAuthenticationProperty
            {
                Unauthenticated = new Amazon.CDK.AWS.MSK.CfnCluster.UnauthenticatedProperty { Enabled = true }
            },
            EncryptionInfo = new Amazon.CDK.AWS.MSK.CfnCluster.EncryptionInfoProperty
            {
                EncryptionInTransit = new Amazon.CDK.AWS.MSK.CfnCluster.EncryptionInTransitProperty
                {
                    // The services use plaintext inside the VPC; TLS stays available for other clients.
                    ClientBroker = "TLS_PLAINTEXT",
                    InCluster = true
                }
            }
        });

        // CloudFormation does not expose the broker list, so read it once the cluster exists.
        var bootstrapBrokers = new AwsCustomResource(this, "KafkaBootstrapBrokers", new AwsCustomResourceProps
        {
            OnUpdate = new AwsSdkCall
            {
                Service = "Kafka",
                Action = "getBootstrapBrokers",
                Parameters = new Dictionary<string, object> { ["ClusterArn"] = kafka.AttrArn },
                PhysicalResourceId = PhysicalResourceId.Of(kafka.AttrArn)
            },
            Policy = AwsCustomResourcePolicy.FromSdkCalls(new SdkCallsPolicyOptions
            {
                Resources = [kafka.AttrArn]
            }),
            InstallLatestAwsSdk = false
        });
        var kafkaBrokers = bootstrapBrokers.GetResponseField("BootstrapBrokerString");

        // ---------- S3 + CloudFront (catalog images) ----------
        var imagesBucket = new Bucket(this, "CatalogImages", new BucketProps
        {
            BlockPublicAccess = BlockPublicAccess.BLOCK_ALL,
            Encryption = BucketEncryption.S3_MANAGED,
            EnforceSSL = true,
            RemovalPolicy = RemovalPolicy.RETAIN,
            // Browsers PUT images straight to S3 with presigned URLs.
            Cors =
            [
                new CorsRule
                {
                    AllowedMethods = [HttpMethods.PUT],
                    AllowedOrigins = ["*"],
                    AllowedHeaders = ["*"],
                    MaxAge = 3000
                }
            ]
        });

        var imagesCdn = new Distribution(this, "CatalogImagesCdn", new DistributionProps
        {
            DefaultBehavior = new BehaviorOptions
            {
                Origin = S3BucketOrigin.WithOriginAccessControl(imagesBucket),
                ViewerProtocolPolicy = ViewerProtocolPolicy.REDIRECT_TO_HTTPS,
                CachePolicy = CachePolicy.CACHING_OPTIMIZED
            },
            Comment = "ECommerceOS catalog images"
        });

        // ---------- Cognito (sign-up, login, roles) ----------
        var userPool = new UserPool(this, "UserPool", new UserPoolProps
        {
            UserPoolName = $"ecommerceos-{settings.EnvironmentName}",
            SelfSignUpEnabled = true,
            SignInAliases = new SignInAliases { Email = true },
            SignInCaseSensitive = false,
            AutoVerify = new AutoVerifiedAttrs { Email = true },
            StandardAttributes = new StandardAttributes
            {
                Email = new StandardAttribute { Required = true, Mutable = true },
                Fullname = new StandardAttribute { Required = false, Mutable = true }
            },
            AccountRecovery = AccountRecovery.EMAIL_ONLY,
            // Confirmation and password-reset codes. SES must have verified the address before the deployment.
            Email = UserPoolEmail.WithSES(new UserPoolSESOptions
            {
                FromEmail = settings.SenderEmail,
                FromName = "ECommerceOS",
                SesRegion = Region
            }),
            DeletionProtection = true,
            RemovalPolicy = RemovalPolicy.RETAIN
        });
        // Roles. The payment service adds sellers during onboarding; staff add admins in AWS.
        foreach (var group in new[] { "Seller", "Admin" })
        {
            _ = new CfnUserPoolGroup(this, $"{group}Group", new CfnUserPoolGroupProps
            {
                UserPoolId = userPool.UserPoolId,
                GroupName = group
            });
        }

        var userPoolClient = userPool.AddClient("WebClient", new UserPoolClientOptions
        {
            GenerateSecret = false,
            AuthFlows = new AuthFlow { UserSrp = true, UserPassword = true },
            // No hosted login page: apps call the sign-in API.
            DisableOAuth = true,
            AccessTokenValidity = Duration.Minutes(60),
            IdTokenValidity = Duration.Minutes(60),
            RefreshTokenValidity = Duration.Days(30),
            PreventUserExistenceErrors = true,
            EnableTokenRevocation = true
        });

        // ---------- ECS cluster ----------
        _cluster = new Cluster(this, "Cluster", new ClusterProps
        {
            Vpc = vpc,
            ContainerInsightsV2 = ContainerInsights.ENABLED
        });
        _cluster.AddDefaultCloudMapNamespace(new CloudMapNamespaceOptions
        {
            Name = Namespace,
            UseForServiceConnect = true
        });

        // ---------- Public entry point ----------
        var albSecurityGroup = new SecurityGroup(this, "AlbSg", new SecurityGroupProps { Vpc = vpc });
        var alb = new ApplicationLoadBalancer(this, "Alb", new ApplicationLoadBalancerProps
        {
            Vpc = vpc,
            InternetFacing = true,
            SecurityGroup = albSecurityGroup
        });
        _servicesSecurityGroup.AddIngressRule(albSecurityGroup, Port.Tcp(HttpPort), "Load balancer to gateway");

        var useHttps = !string.IsNullOrWhiteSpace(settings.CertificateArn);
        var publicUrl = settings.PublicUrl ?? $"{(useHttps ? "https" : "http")}://{alb.LoadBalancerDnsName}";

        // ---------- Configuration shared by every service ----------
        var postgresHost = database.DbInstanceEndpointAddress;
        _commonEnvironment = new Dictionary<string, string>
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Production",
            ["ConnectionStrings__kafka"] = kafkaBrokers,
            ["ConnectionStrings__schemaRegistry"] = $"http://schemaregistry:{GrpcPort}",
            ["ConnectionStrings__cache"] = $"{redis.AttrRedisEndpointAddress}:{redis.AttrRedisEndpointPort}",
            ["Kafka__CreateTopics"] = "true",
            // Rate limits key anonymous clients by IP. The gateway only receives traffic from the load
            // balancer and the services only from the gateway (security groups), so the nearest
            // X-Forwarded-For entry can be trusted even though those proxies have no fixed address.
            ["ForwardedHeaders__TrustAllProxies"] = "true",
            ["Kafka__ReplicationFactor"] = KafkaBrokers.ToString(),
            ["Cognito__Authority"] = userPool.UserPoolProviderUrl,
            ["Cognito__ClientId"] = userPoolClient.UserPoolClientId
        };
        _commonSecrets = new Dictionary<string, EcsSecret>
        {
            // Npgsql reads PGPASSWORD when the connection string has no password.
            ["PGPASSWORD"] = EcsSecret.FromSecretsManager(database.Secret!, "password")
        };

        string ConnectionString(string databaseName) =>
            $"Host={postgresHost};Port=5432;Database={databaseName};Username=postgres;SSL Mode=Require";

        // ---------- Confluent Schema Registry ----------
        AddService("schemaregistry", new ServiceSpec
        {
            Image = ContainerImage.FromRegistry("confluentinc/cp-schema-registry:7.9.1"),
            Cpu = 512,
            MemoryMiB = 1024,
            OwnPort = GrpcPort,
            OwnPortProtocol = AppProtocol.Http,
            UseCommonConfiguration = false,
            Environment = new()
            {
                ["SCHEMA_REGISTRY_HOST_NAME"] = "schemaregistry",
                ["SCHEMA_REGISTRY_LISTENERS"] = $"http://0.0.0.0:{GrpcPort}",
                // "b-1...:9092,b-2...:9092" → "PLAINTEXT://b-1...:9092,PLAINTEXT://b-2...:9092", resolved at deploy time.
                ["SCHEMA_REGISTRY_KAFKASTORE_BOOTSTRAP_SERVERS"] =
                    "PLAINTEXT://" + Fn.Join(",PLAINTEXT://", Fn.Split(",", kafkaBrokers)),
                ["SCHEMA_REGISTRY_KAFKASTORE_TOPIC_REPLICATION_FACTOR"] = KafkaBrokers.ToString()
            }
        });

        // ---------- Application services ----------
        var paymentService = AddService("paymentservice", new ServiceSpec
        {
            Project = "ECommerceOS.PaymentService/ECommerceOS.PaymentService.WebApi/ECommerceOS.PaymentService.WebApi.csproj",
            Assembly = "ECommerceOS.PaymentService.WebApi",
            ServesGrpc = true,
            Environment = new()
            {
                ["ConnectionStrings__paymentdb"] = ConnectionString("paymentdb"),
                ["Cognito__UserPoolId"] = userPool.UserPoolId,
                ["Marketplace__PlatformFeePercent"] = settings.PlatformFeePercent,
                ["Marketplace__OnboardingReturnUrl"] = $"{publicUrl}/seller/onboarding/complete",
                ["Marketplace__OnboardingRefreshUrl"] = $"{publicUrl}/seller/onboarding/refresh"
            },
            Secrets = new()
            {
                ["StripeWebhookOptions__ApiKey"] = EcsSecret.FromSecretsManager(appSecret, "StripeApiKey"),
                ["StripeWebhookOptions__WebhookSecret"] = EcsSecret.FromSecretsManager(appSecret, "StripeWebhookSecret"),
                ["StripeWebhookOptions__ConnectWebhookSecret"] =
                    EcsSecret.FromSecretsManager(appSecret, "StripeConnectWebhookSecret")
            }
        });

        // Reads a buyer's email for Stripe, and gives sellers their role.
        userPool.Grant(paymentService.TaskDefinition.TaskRole,
            "cognito-idp:AdminGetUser", "cognito-idp:AdminAddUserToGroup");

        var catalogService = AddService("catalogservice", new ServiceSpec
        {
            Project = "ECommerceOS.CatalogService/ECommerceOS.CatalogService.WebApi/ECommerceOS.CatalogService.WebApi.csproj",
            Assembly = "ECommerceOS.CatalogService.WebApi",
            ServesGrpc = true,
            Environment = new()
            {
                ["ConnectionStrings__catalogdb"] = ConnectionString("catalogdb"),
                ["Storage__S3__BucketName"] = imagesBucket.BucketName,
                ["Storage__S3__PublicBaseUrl"] = $"https://{imagesCdn.DistributionDomainName}",
                // gRPC checkout calls to the payment service (Aspire service discovery syntax).
                ["services__paymentservice__http__0"] = $"http://paymentservice-grpc:{GrpcPort}"
            }
        });
        imagesBucket.GrantReadWrite(catalogService.TaskDefinition.TaskRole);

        AddService("orderservice", new ServiceSpec
        {
            Project = "ECommerceOS.OrderService/ECommerceOS.OrderService.WebApi/ECommerceOS.OrderService.WebApi.csproj",
            Assembly = "ECommerceOS.OrderService.WebApi",
            Environment = new()
            {
                ["ConnectionStrings__orderdb"] = ConnectionString("orderdb"),
                // gRPC inventory reservation calls to the catalog service.
                ["services__catalogservice__http__0"] = $"http://catalogservice-grpc:{GrpcPort}"
            }
        });

        var gateway = AddService("gateway", new ServiceSpec
        {
            Project = "ECommerceOS.OcelotApi/ECommerceOS.OcelotApi.csproj",
            Assembly = "ECommerceOS.OcelotApi",
            // Stateless: can run more than one task and roll without downtime.
            DesiredCount = 2,
            ZeroDowntimeDeploys = true,
            Environment = new()
            {
                ["GlobalConfiguration__BaseUrl"] = publicUrl
            }
        });

        var listener = useHttps
            ? alb.AddListener("Https", new BaseApplicationListenerProps
            {
                Port = 443,
                Certificates = [ListenerCertificate.FromArn(settings.CertificateArn!)]
            })
            : alb.AddListener("Http", new BaseApplicationListenerProps { Port = 80 });

        if (useHttps)
        {
            alb.AddRedirect(new ApplicationLoadBalancerRedirectConfig { SourcePort = 80, TargetPort = 443 });
        }

        listener.AddTargets("Gateway", new AddApplicationTargetsProps
        {
            Port = HttpPort,
            Protocol = ApplicationProtocol.HTTP,
            Targets = [gateway],
            HealthCheck = new HealthCheck
            {
                Path = "/alive",
                Protocol = Protocol.HTTP,
                HealthyHttpCodes = "200"
            },
            DeregistrationDelay = Duration.Seconds(15)
        });

        // ---------- Outputs ----------
        _ = new CfnOutput(this, "PublicUrl", new CfnOutputProps { Value = publicUrl });
        _ = new CfnOutput(this, "UserPoolId", new CfnOutputProps { Value = userPool.UserPoolId });
        _ = new CfnOutput(this, "UserPoolClientId", new CfnOutputProps
        {
            Value = userPoolClient.UserPoolClientId,
            Description = "Apps sign users up and in with this Cognito app client"
        });
        _ = new CfnOutput(this, "StripeWebhookUrl", new CfnOutputProps
        {
            Value = $"{publicUrl}/webhook",
            Description = "Register this URL twice in Stripe: once for account events, once for Connect events"
        });
        _ = new CfnOutput(this, "AppSecretName", new CfnOutputProps
        {
            Value = appSecret.SecretName,
            Description = "Put the Stripe API key and webhook signing secrets here"
        });
        _ = new CfnOutput(this, "ImagesCdnUrl", new CfnOutputProps { Value = $"https://{imagesCdn.DistributionDomainName}" });
        _ = new CfnOutput(this, "ClusterName", new CfnOutputProps { Value = _cluster.ClusterName });
    }

    private sealed class ServiceSpec
    {
        public string? Project { get; init; }
        public string? Assembly { get; init; }
        public ContainerImage? Image { get; init; }
        public int Cpu { get; init; } = 512;
        public int MemoryMiB { get; init; } = 1024;
        public int DesiredCount { get; init; } = 1;

        /// <summary>
        /// Off for the domain services: running two tasks of one service side by side has not been tested,
        /// so deployments stop the old task before starting the new one.
        /// </summary>
        public bool ZeroDowntimeDeploys { get; init; }

        public bool ServesGrpc { get; init; }
        public int OwnPort { get; init; } = HttpPort;
        public AppProtocol OwnPortProtocol { get; init; } = AppProtocol.Http;
        public bool UseCommonConfiguration { get; init; } = true;
        public Dictionary<string, string> Environment { get; init; } = [];
        public Dictionary<string, EcsSecret> Secrets { get; init; } = [];
    }

    private FargateService AddService(string name, ServiceSpec spec)
    {
        var taskDefinition = new FargateTaskDefinition(this, $"{name}-task", new FargateTaskDefinitionProps
        {
            Cpu = spec.Cpu,
            MemoryLimitMiB = spec.MemoryMiB,
            RuntimePlatform = new RuntimePlatform
            {
                CpuArchitecture = CpuArchitecture.ARM64,
                OperatingSystemFamily = OperatingSystemFamily.LINUX
            }
        });

        var image = spec.Image ?? ContainerImage.FromAsset(_settings.RepositoryRoot, new AssetImageProps
        {
            File = "deploy/docker/Dockerfile",
            Platform = Platform_.LINUX_ARM64,
            BuildArgs = new Dictionary<string, string>
            {
                ["PROJECT"] = spec.Project!,
                ["ASSEMBLY"] = spec.Assembly!
            }
        });

        var environment = new Dictionary<string, string>();
        var secrets = new Dictionary<string, EcsSecret>();
        if (spec.UseCommonConfiguration)
        {
            foreach (var (key, value) in _commonEnvironment) environment[key] = value;
            foreach (var (key, value) in _commonSecrets) secrets[key] = value;
        }

        foreach (var (key, value) in spec.Environment) environment[key] = value;
        foreach (var (key, value) in spec.Secrets) secrets[key] = value;

        if (spec.ServesGrpc)
        {
            // REST on 8080 (HTTP/1.1), gRPC on 8081 (HTTP/2 without TLS: Kestrel needs a dedicated endpoint for that).
            environment["Kestrel__Endpoints__Http__Url"] = $"http://+:{HttpPort}";
            environment["Kestrel__Endpoints__Http__Protocols"] = "Http1";
            environment["Kestrel__Endpoints__Grpc__Url"] = $"http://+:{GrpcPort}";
            environment["Kestrel__Endpoints__Grpc__Protocols"] = "Http2";
        }

        var logGroup = new LogGroup(this, $"{name}-logs", new LogGroupProps
        {
            LogGroupName = $"/ecommerceos/{_settings.EnvironmentName}/{name}",
            Retention = RetentionDays.ONE_MONTH,
            RemovalPolicy = RemovalPolicy.DESTROY
        });

        var portMappings = new List<IPortMapping>
        {
            new PortMapping { Name = "http", ContainerPort = spec.OwnPort, AppProtocol = spec.OwnPortProtocol }
        };
        if (spec.ServesGrpc)
        {
            portMappings.Add(new PortMapping { Name = "grpc", ContainerPort = GrpcPort, AppProtocol = AppProtocol.Grpc });
        }

        taskDefinition.AddContainer(name, new ContainerDefinitionOptions
        {
            Image = image,
            Environment = environment,
            Secrets = secrets,
            PortMappings = portMappings.ToArray(),
            Logging = LogDriver.AwsLogs(new AwsLogDriverProps { StreamPrefix = name, LogGroup = logGroup }),
            Essential = true
        });

        // Short Service Connect names match the Aspire resource names the code and ocelot.json already use.
        var connectServices = new List<IServiceConnectService>
        {
            new ServiceConnectService
            {
                PortMappingName = "http",
                DnsName = name,
                Port = spec.OwnPort == HttpPort ? 80 : spec.OwnPort
            }
        };
        if (spec.ServesGrpc)
        {
            connectServices.Add(new ServiceConnectService
            {
                PortMappingName = "grpc",
                DnsName = $"{name}-grpc",
                Port = GrpcPort
            });
        }

        return new FargateService(this, $"{name}-service", new FargateServiceProps
        {
            Cluster = _cluster,
            ServiceName = $"{name}-{_settings.EnvironmentName}",
            TaskDefinition = taskDefinition,
            DesiredCount = spec.DesiredCount,
            MinHealthyPercent = spec.ZeroDowntimeDeploys ? 100 : 0,
            MaxHealthyPercent = spec.ZeroDowntimeDeploys ? 200 : 100,
            SecurityGroups = [_servicesSecurityGroup],
            VpcSubnets = new SubnetSelection { SubnetType = SubnetType.PRIVATE_WITH_EGRESS },
            CircuitBreaker = new DeploymentCircuitBreaker { Rollback = true },
            EnableExecuteCommand = true,
            ServiceConnectConfiguration = new ServiceConnectProps
            {
                Services = connectServices.ToArray(),
                LogDriver = LogDriver.AwsLogs(new AwsLogDriverProps { StreamPrefix = $"{name}-connect", LogGroup = logGroup })
            }
        });
    }
}
