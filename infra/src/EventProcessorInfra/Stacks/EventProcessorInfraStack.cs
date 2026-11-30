using Amazon.CDK;
using Amazon.CDK.AWS.EC2;
using Amazon.CDK.AWS.Events;
using Amazon.CDK.AWS.Events.Targets;
using Amazon.CDK.AWS.IAM;
using Amazon.CDK.AWS.Lambda.EventSources;
using Amazon.CDK.AWS.SSM;
using Amazon.CDK.AWS.S3;
using Amazon.SimpleSystemsManagement;
using Amazon.SimpleSystemsManagement.Model;
using Constructs;
using UM.Infra.Base;
using UM.Infra.Base.Config;
using UM.Infra.EventProcessors.Constructs;
using Policy = Amazon.CDK.AWS.IAM.Policy;

namespace UM.Infra.EventProcessors;

public class EventProcessorInfraStackProps : StackProps
{
    public string ApiVersion { get; set; } = default!;
}

public class EventProcessorInfraStack : BaseStack
{
    internal EventProcessorInfraStack(Construct scope, string id, EventProcessorInfraStackProps props)
        : base(scope, id, props, forceDisableNagPack: true)
    {
        var ssmPathRoot = $"/{AppRoot}/api/{props.ApiVersion}";
        var infraConfig = InfraConfigHelper.GetCurrentInfraEnvironment(CurrentEnvironment.Name);
        var isSandbox = CurrentEnvironment.Type.Equals(EnvironmentType.Sandbox);
        var source = $"com.navitus.{AppRoot}";

        var apiNetworkingSSMPathRoot = "/um/api/networking";
        var umLambdasSG = SecurityGroup.FromSecurityGroupId(
            this,
            "UMLambdasSG",
            StringParameter.ValueForStringParameter(this, $"{apiNetworkingSSMPathRoot}/UMLambdasSGId")
        );

        var umEventBus = Amazon.CDK.AWS.Events.EventBus.FromEventBusArn(
            this,
            "UMEventBus",
            StringParameter.FromStringParameterName(this, "UMEventBusArn", "/um/core/UMEventBusArn").StringValue
        );

        var umApiCustomBaseURL = StringParameter
            .FromStringParameterName(this, "UMApiCustomBaseURLParam", $"{ssmPathRoot}/UMApiCustomBaseURL")
            .StringValue;

        var tcnEnabled = GetTcnEnabledValue(ssmPathRoot);

        var databaseCredentialSet = new HashSet<string>();
        foreach (var clientConfiguration in infraConfig.ClientConfigurations)
            databaseCredentialSet.Add(clientConfiguration.SecretNameUtilizationManagementDatabase);

        AddTemplatedNoteProcessor(id, infraConfig, isSandbox, source, umEventBus, umApiCustomBaseURL, databaseCredentialSet, [umLambdasSG]);
        AddEmailProcessor(id, infraConfig, isSandbox, umEventBus, umApiCustomBaseURL, databaseCredentialSet, [umLambdasSG]);
        AddSendEmailProcessor(id, infraConfig, isSandbox, source, umEventBus, umApiCustomBaseURL, databaseCredentialSet, [umLambdasSG]);
        AddTcnOralNotificationProcessor(id, infraConfig, isSandbox, source, umEventBus, umApiCustomBaseURL, tcnEnabled, [umLambdasSG]);
        AddTcnPollingProcessor(id, infraConfig, isSandbox, umApiCustomBaseURL, tcnEnabled, [umLambdasSG]);
        AddRtpbReceiveProcessor(id, infraConfig, isSandbox, source, umEventBus, [umLambdasSG]);

        _ = new EventProcessor(
            this,
            "DocumentMetadataProcessor",
            new EventProcessorProps()
            {
                UMApiCustomBaseURL = umApiCustomBaseURL,
                AppRoot = AppRoot,
                DatabaseCredentialSet = databaseCredentialSet,
                InfraConfig = infraConfig,
                IsSandbox = isSandbox,
                LambdaAssetPath = "../dist/event-processors/DocumentMetadataProcessor/release/publish/",
                LambdaHandlerName = "DocumentMetadataProcessor::DocumentMetadataProcessor.Function::FunctionHandler",
                Source = "com.navitus.integration.priorauth",
                SourceEventNames = ["OutboundMailReceived", "OutboundFaxReceived"],
                UMEventBus = umEventBus,
                SecurityGroups = [umLambdasSG]
            }
        );
    }

    /// <summary>
    /// Resolves TCN enablement directly via the AWS SDK (not a CDK token/dynamic reference), so that a
    /// missing parameter; e.g. before um-api has ever deployed this value in a new account/environment,
    /// safely defaults to "false" instead of failing this stack's deploy.
    /// </summary>
    private static string GetTcnEnabledValue(string ssmPathRoot)
    {
        try
        {
            using var ssmClient = new AmazonSimpleSystemsManagementClient();
            var response = ssmClient
                .GetParameterAsync(new GetParameterRequest { Name = $"{ssmPathRoot}/TcnEnabled" })
                .GetAwaiter()
                .GetResult();
            return response.Parameter.Value;
        }
        catch (ParameterNotFoundException)
        {
            return "false";
        }
    }

    private void AddTemplatedNoteProcessor(
        string id,
        Environment infraConfig,
        bool isSandbox,
        string source,
        IEventBus umEventBus,
        string umApiCustomBaseURL,
        HashSet<string> databaseCredentialSet,
        ISecurityGroup[]? securityGroups
    )
    {
        var lambda = new FunctionWithRole(
            this,
            "templatedNoteHandlerLambda",
            new FunctionWithRoleProps()
            {
                IsSandbox = isSandbox,
                AssetPath = "../dist/event-processors/TemplatedNoteProcessor/release/publish/",
                Handler = "TemplatedNoteProcessor::TemplatedNoteProcessor.Function::FunctionHandler",
                Environment = new Dictionary<string, string>()
                {
                    { "NavitusUtilizationManagementBaseURL", umApiCustomBaseURL },
                    { "SECRET_NAME_UM_APP_CLIENT", infraConfig.UMAppClientSecretArn },
                    { "NavitusCognitoDomainURL", infraConfig.CognitoDomainURL }
                },
                MemorySize = 256,
                VpcId = infraConfig.VpcId,
                Timeout = 120,
                AllowAppClientAccess = true,
                AppRoot = AppRoot,
                SecurityGroups = securityGroups,
            }
        );

        var queue = new QueueWithDLQ(
            this,
            "templatedNoteHandlerQueue",
            new QueueWithDLQProps()
            {
                Fifo = false,
                MaxReceiveCount = isSandbox ? 1 : 10,
                VisibilityTimeoutSeconds = isSandbox ? 120 : 900,
                RetentionPeriodDays = 14,
            }
        );

        queue.MainQueue.GrantConsumeMessages(lambda.Role);

        lambda.LambdaFunction.AddEventSource(
            new SqsEventSource(
                queue.MainQueue,
                new SqsEventSourceProps()
                {
                    BatchSize = 10,
                    ReportBatchItemFailures = true,
                    MaxBatchingWindow = Duration.Seconds(1),
                    MaxConcurrency = 50,
                }
            )
        );

        lambda.Role.AddToPolicy(
            new PolicyStatement(
                new PolicyStatementProps()
                {
                    Sid = "AllowSSMGetAppParameters",
                    Effect = Effect.ALLOW,
                    Actions = ["ssm:GetParameter", "ssm:GetParametersByPath"],
                    Resources =
                    [
                        $"arn:{Aws.PARTITION}:ssm:{Aws.REGION}:{Aws.ACCOUNT_ID}:parameter/{AppRoot}/api*",
                        $"arn:{Aws.PARTITION}:ssm:{Aws.REGION}:{Aws.ACCOUNT_ID}:parameter/um/db*",
                        $"arn:{Aws.PARTITION}:ssm:{Aws.REGION}:{Aws.ACCOUNT_ID}:parameter/um/core*",
                        .. databaseCredentialSet.Select(secret =>
                            $"arn:{Aws.PARTITION}:ssm:{Aws.REGION}:{Aws.ACCOUNT_ID}:parameter/aws/reference/secretsmanager/{secret}"
                        ),
                    ]
                }
            )
        );

        _ = new Rule(
            this,
            "TemplatedNoteCreatedEventRule",
            new RuleProps()
            {
                Enabled = true,
                EventBus = umEventBus,
                Targets =
                [
                    new SqsQueue(
                        queue.MainQueue,
                        new SqsQueueProps() { MessageGroupId = queue.MainQueue.Fifo ? id : null }
                    ),
                ],
                Description = "Rule to handle Templated Note Created Notifications",
                EventPattern = new EventPattern
                {
                    Source = [source],
                    DetailType = ["EpisodeCreated", "EpisodeUpdatedV2", "GrievanceAndAppealsEpisodeCreated", "GrievanceAndAppealsEpisodeUpdated"]
                }
            }
        );
    }

    private void AddEmailProcessor(
        string id,
        Environment infraConfig,
        bool isSandbox,
        IEventBus umEventBus,
        string umApiCustomBaseURL,
        HashSet<string> databaseCredentialSet,
        ISecurityGroup[]? securityGroups
    )
    {
        var lambda = new FunctionWithRole(
            this,
            "emailHandlerLambda",
            new FunctionWithRoleProps()
            {
                IsSandbox = isSandbox,
                AssetPath = "../dist/event-processors/EmailProcessor/release/publish/",
                Handler = "EmailProcessor::EmailProcessor.Function::FunctionHandler",
                Environment = new Dictionary<string, string>()
                {
                    { "NavitusUtilizationManagementBaseURL", umApiCustomBaseURL },
                    { "SECRET_NAME_UM_APP_CLIENT", infraConfig.UMAppClientSecretArn },
                    { "NavitusCognitoDomainURL", infraConfig.CognitoDomainURL }
                },
                MemorySize = 256,
                VpcId = infraConfig.VpcId,
                Timeout = 120,
                AllowAppClientAccess = true,
                AppRoot = AppRoot,
                SecurityGroups = securityGroups,
            }
        );

        var queue = new QueueWithDLQ(
            this,
            "emailHandlerQueue",
            new QueueWithDLQProps()
            {
                Fifo = false,
                MaxReceiveCount = isSandbox ? 1 : 10,
                VisibilityTimeoutSeconds = isSandbox ? 120 : 900,
                RetentionPeriodDays = 14,
            }
        );

        queue.MainQueue.GrantConsumeMessages(lambda.Role);

        lambda.LambdaFunction.AddEventSource(
            new SqsEventSource(
                queue.MainQueue,
                new SqsEventSourceProps()
                {
                    BatchSize = 10,
                    ReportBatchItemFailures = true,
                    MaxBatchingWindow = Duration.Seconds(1),
                    MaxConcurrency = 50,
                }
            )
        );

        lambda.Role.AddToPolicy(
            new PolicyStatement(
                new PolicyStatementProps()
                {
                    Sid = "AllowSSMGetAppParameters",
                    Effect = Effect.ALLOW,
                    Actions = ["ssm:GetParameter", "ssm:GetParametersByPath"],
                    Resources =
                    [
                        $"arn:{Aws.PARTITION}:ssm:{Aws.REGION}:{Aws.ACCOUNT_ID}:parameter/{AppRoot}/api*",
                        $"arn:{Aws.PARTITION}:ssm:{Aws.REGION}:{Aws.ACCOUNT_ID}:parameter/um/db*",
                        $"arn:{Aws.PARTITION}:ssm:{Aws.REGION}:{Aws.ACCOUNT_ID}:parameter/um/core*",
                        .. databaseCredentialSet.Select(secret =>
                            $"arn:{Aws.PARTITION}:ssm:{Aws.REGION}:{Aws.ACCOUNT_ID}:parameter/aws/reference/secretsmanager/{secret}"
                        ),
                    ]
                }
            )
        );

        _ = new Rule(
            this,
            "OutboundEmailReceivedEventRule",
            new RuleProps()
            {
                Enabled = true,
                EventBus = umEventBus,
                Targets =
                [
                    new SqsQueue(queue.MainQueue, new SqsQueueProps() { MessageGroupId = queue.MainQueue.Fifo ? id : null }),
                ],
                Description = "Rule to handle Outbound Email Received Notifications",
                EventPattern = new EventPattern { Source = ["com.navitus.integration.priorauth"], DetailType = ["OutboundEmailReceived"] }
            }
        );
    }

    private void AddSendEmailProcessor(
        string id,
        Environment infraConfig,
        bool isSandbox,
        string source,
        IEventBus umEventBus,
        string umApiCustomBaseURL,
        HashSet<string> databaseCredentialSet,
        ISecurityGroup[]? securityGroups
    )
    {
        var lambda = new FunctionWithRole(
            this,
            "SendEmailHandlerLambda",
            new FunctionWithRoleProps()
            {
                IsSandbox = isSandbox,
                AssetPath = "../dist/event-processors/SendEmailProcessor/release/publish/",
                Handler = "SendEmailProcessor::SendEmailProcessor.Function::FunctionHandler",
                Environment = new Dictionary<string, string>()
                {
                    { "NavitusUtilizationManagementBaseURL", umApiCustomBaseURL },
                    { "SECRET_NAME_UM_APP_CLIENT", infraConfig.UMAppClientSecretArn },
                    { "SECRET_NAME_UM_GRAPH_CLIENT", infraConfig.UMGraphClientSecretArn },
                    { "GRAPH_CLIENT_FROM_ADDRESS", infraConfig.UMGraphClientFromAddress },
                    { "GRAPH_CLIENT_USER", infraConfig.UMGraphClientUser },
                    { "NavitusCognitoDomainURL", infraConfig.CognitoDomainURL }
                },
                MemorySize = 256,
                VpcId = infraConfig.VpcId,
                Timeout = 120,
                AllowAppClientAccess = true,
                AppRoot = AppRoot,
                SecurityGroups = securityGroups,
            }
        );

        var queue = new QueueWithDLQ(
            this,
            "SendEmailHandlerQueue",
            new QueueWithDLQProps()
            {
                Fifo = false,
                MaxReceiveCount = isSandbox ? 1 : 10,
                VisibilityTimeoutSeconds = isSandbox ? 120 : 900,
                RetentionPeriodDays = 14,
            }
        );

        queue.MainQueue.GrantConsumeMessages(lambda.Role);

        lambda.LambdaFunction.AddEventSource(
            new SqsEventSource(
                queue.MainQueue,
                new SqsEventSourceProps()
                {
                    BatchSize = 10,
                    ReportBatchItemFailures = true,
                    MaxBatchingWindow = Duration.Seconds(1),
                    MaxConcurrency = 50,
                }
            )
        );

        lambda.Role.AddToPolicy(
            new PolicyStatement(
                new PolicyStatementProps()
                {
                    Sid = "AllowSSMGetAppParameters",
                    Effect = Effect.ALLOW,
                    Actions = ["ssm:GetParameter", "ssm:GetParametersByPath"],
                    Resources =
                    [
                        $"arn:{Aws.PARTITION}:ssm:{Aws.REGION}:{Aws.ACCOUNT_ID}:parameter/{AppRoot}/api*",
                        $"arn:{Aws.PARTITION}:ssm:{Aws.REGION}:{Aws.ACCOUNT_ID}:parameter/um/db*",
                        $"arn:{Aws.PARTITION}:ssm:{Aws.REGION}:{Aws.ACCOUNT_ID}:parameter/um/core*",
                        .. databaseCredentialSet.Select(secret =>
                            $"arn:{Aws.PARTITION}:ssm:{Aws.REGION}:{Aws.ACCOUNT_ID}:parameter/aws/reference/secretsmanager/{secret}"
                        ),
                    ]
                }
            )
        );

        lambda.Role.AddToPolicy(
            new PolicyStatement(
                new PolicyStatementProps
                {
                    Sid = "AllowGraphSecretRead",
                    Effect = Effect.ALLOW,
                    Actions = ["secretsmanager:GetSecretValue", "secretsmanager:DescribeSecret"],
                    Resources = [infraConfig.UMGraphClientSecretArn]
                }
            )
        );

        _ = new Rule(
            this,
            "SendEmailCreatedEventRule",
            new RuleProps()
            {
                Enabled = true,
                EventBus = umEventBus,
                Targets =
                [
                    new SqsQueue(
                        queue.MainQueue,
                        new SqsQueueProps() { MessageGroupId = queue.MainQueue.Fifo ? id : null }
                    ),
                ],
                Description = "Rule to handle sending outbound email Notifications",
                EventPattern = new EventPattern { Source = [source], DetailType = ["SendEmail"] }
            }
        );
    }

    private void AddTcnOralNotificationProcessor(
        string id,
        Environment infraConfig,
        bool isSandbox,
        string source,
        IEventBus umEventBus,
        string umApiCustomBaseURL,
        string tcnEnabled,
        ISecurityGroup[]? securityGroups
    )
    {
        var lambda = new FunctionWithRole(
            this,
            "TcnOralNotificationLambda",
            new FunctionWithRoleProps()
            {
                IsSandbox = isSandbox,
                AssetPath = "../dist/event-processors/TcnOralNotificationProcessor/release/publish/",
                Handler = "TcnOralNotificationProcessor::TcnOralNotificationProcessor.Function::FunctionHandler",
                Environment = new Dictionary<string, string>()
                {
                    { "NavitusUtilizationManagementBaseURL", umApiCustomBaseURL },
                    { "IntegrationPriorAuthBaseURL", infraConfig.IntegrationPriorAuthBaseURL },
                    { "SECRET_NAME_UM_APP_CLIENT", infraConfig.UMAppClientSecretArn },
                    { "NavitusCognitoDomainURL", infraConfig.CognitoDomainURL },
                    { "TCN_SCHEDULE_TEMPLATE", infraConfig.TcnScheduleTemplateNumber },
                    { "TCN_IMPORT_TEMPLATE", infraConfig.TcnImportTemplateNumber },
                    { "TCN_DESCRIPTION", infraConfig.TcnDescription },
                    { "TCN_TIMEZONE", infraConfig.TcnTimezone },
                    { "TCN_DIAL_ORDER", infraConfig.TcnDialOrder },
                    { "MedicationHistory__BaseUrl", infraConfig.MedicationHistoryBaseUrl ?? string.Empty },
                    { "MedicationHistory__EntraTokenUrl", infraConfig.MedicationHistoryEntraTokenUrl ?? string.Empty },
                    { "MedicationHistory__MsAuthEnv", infraConfig.MedicationHistoryMsAuthEnv },
                    { "SECRET_NAME_RXHISTORY_ENTRA", infraConfig.RxHistoryEntraCredentialsSecretName ?? string.Empty },
                    { "NavitusCaCertSecretName", infraConfig.NavitusCaCertSecretName ?? string.Empty },
                    { "TcnFailureNotificationDistributionList", infraConfig.TcnFailureNotificationDistributionList },
                },
                SecretsToGrantRead = new[] { infraConfig.RxHistoryEntraCredentialsSecretName, infraConfig.NavitusCaCertSecretName }
                    .OfType<string>()
                    .Where(secret => !string.IsNullOrEmpty(secret))
                    .ToArray(),
                MemorySize = 256,
                VpcId = infraConfig.VpcId,
                Timeout = 120,
                AllowAppClientAccess = true,
                AppRoot = AppRoot,
                SecurityGroups = securityGroups,
            }
        );

        var queue = new QueueWithDLQ(
            this,
            "TcnOralNotificationQueue",
            new QueueWithDLQProps()
            {
                Fifo = false,
                MaxReceiveCount = isSandbox ? 1 : 10,
                VisibilityTimeoutSeconds = isSandbox ? 120 : 900,
                RetentionPeriodDays = 14,
            }
        );

        queue.MainQueue.GrantConsumeMessages(lambda.Role);

        lambda.LambdaFunction.AddEventSource(
            new SqsEventSource(
                queue.MainQueue,
                new SqsEventSourceProps()
                {
                    BatchSize = 10,
                    ReportBatchItemFailures = true,
                    MaxBatchingWindow = Duration.Seconds(1),
                    MaxConcurrency = 50,
                }
            )
        );

        lambda.Role.AddToPolicy(
            new PolicyStatement(
                new PolicyStatementProps()
                {
                    Sid = "AllowSSMGetAppParameters",
                    Effect = Effect.ALLOW,
                    Actions = ["ssm:GetParameter", "ssm:GetParametersByPath"],
                    Resources =
                    [
                        $"arn:{Aws.PARTITION}:ssm:{Aws.REGION}:{Aws.ACCOUNT_ID}:parameter/{AppRoot}/api*",
                        $"arn:{Aws.PARTITION}:ssm:{Aws.REGION}:{Aws.ACCOUNT_ID}:parameter/um/core*",
                    ]
                }
            )
        );

        _ = new Rule(
            this,
            "TcnOralNotificationEventRule",
            new RuleProps()
            {
                Enabled = bool.Parse(tcnEnabled),
                EventBus = umEventBus,
                Targets =
                [
                    new SqsQueue(
                        queue.MainQueue,
                        new SqsQueueProps() { MessageGroupId = queue.MainQueue.Fifo ? id : null }
                    ),
                ],
                Description = "Rule to route TcnInformationEvent events to TcnOralNotificationProcessor",
                EventPattern = new EventPattern { Source = [source], DetailType = ["TcnInformationEvent"] }
            }
        );
    }

    private void AddTcnPollingProcessor(
        string id,
        Environment infraConfig,
        bool isSandbox,
        string umApiCustomBaseURL,
        string tcnEnabled,
        ISecurityGroup[]? securityGroups
    )
    {
        var lambda = new FunctionWithRole(
            this,
            "TcnPollingLambda",
            new FunctionWithRoleProps()
            {
                IsSandbox = isSandbox,
                AssetPath = "../dist/event-processors/TcnPollingProcessor/release/publish/",
                Handler = "TcnPollingProcessor::TcnPollingProcessor.Function::FunctionHandler",
                Environment = new Dictionary<string, string>()
                {
                    { "NavitusUtilizationManagementBaseURL", umApiCustomBaseURL },
                    { "IntegrationPriorAuthBaseURL", infraConfig.IntegrationPriorAuthBaseURL },
                    { "SECRET_NAME_UM_APP_CLIENT", infraConfig.UMAppClientSecretArn },
                    { "NavitusCognitoDomainURL", infraConfig.CognitoDomainURL },
                    { "UMEventBusArn", infraConfig.UMEventBusArn },
                    { "TcnFailureNotificationDistributionList", infraConfig.TcnFailureNotificationDistributionList },
                },
                MemorySize = 256,
                VpcId = infraConfig.VpcId,
                Timeout = 300,
                AllowAppClientAccess = true,
                AppRoot = AppRoot,
                SecurityGroups = securityGroups,
            }
        );

        lambda.Role.AddToPolicy(
            new PolicyStatement(
                new PolicyStatementProps()
                {
                    Sid = "AllowSSMGetAppParameters",
                    Effect = Effect.ALLOW,
                    Actions = ["ssm:GetParameter", "ssm:GetParametersByPath"],
                    Resources =
                    [
                        $"arn:{Aws.PARTITION}:ssm:{Aws.REGION}:{Aws.ACCOUNT_ID}:parameter/{AppRoot}/api*",
                        $"arn:{Aws.PARTITION}:ssm:{Aws.REGION}:{Aws.ACCOUNT_ID}:parameter/um/core*",
                    ]
                }
            )
        );

        lambda.Role.AddToPolicy(
            new PolicyStatement(
                new PolicyStatementProps()
                {
                    Sid = "AllowEventBridgePutEvents",
                    Effect = Effect.ALLOW,
                    Actions = ["events:PutEvents"],
                    Resources = [infraConfig.UMEventBusArn]
                }
            )
        );

        _ = new Rule(
            this,
            "TcnPollingScheduleRule",
            new RuleProps()
            {
                Enabled = bool.Parse(tcnEnabled),
                Schedule = Schedule.Rate(Duration.Minutes(15)),
                Description = "Triggers TcnPollingProcessor every 15 minutes to poll for TCN call results",
                Targets =
                [
                    new LambdaFunction(lambda.LambdaFunction, new LambdaFunctionProps()
                    {
                        RetryAttempts = 0,
                    })
                ]
            }
        );
    }

    /// <summary>
    /// RTPB Receive Processor (PBI 292733): consumes RTPBReceiveEvents from the UM event bus and
    /// writes a single JSON object per transaction to the RTPB reporting S3 bucket for the Data Lakehouse.
    /// S3-write only — no UM API / app-client access required.
    /// </summary>
    private void AddRtpbReceiveProcessor(
        string id,
        Environment infraConfig,
        bool isSandbox,
        string source,
        IEventBus umEventBus,
        ISecurityGroup[]? securityGroups
    )
    {
        var reportingBucket = new ReportingBucket(
            this,
            "RtpbReportingBucket",
            new ReportingBucketProps()
            {
                IsSandbox = isSandbox,
                BucketName = $"{AppRoot}-{CurrentEnvironment.Name}-rtpb-event-store-{Aws.ACCOUNT_ID}-{Aws.REGION}",
                ReaderRoleArns = infraConfig.RtpbEventStoreReaderRoleArns,
            }
        );

        var lambda = new FunctionWithRole(
            this,
            "RtpbReceiveLambda",
            new FunctionWithRoleProps()
            {
                IsSandbox = isSandbox,
                AssetPath = "../dist/event-processors/RtpbReceiveProcessor/release/publish/",
                Handler = "RtpbReceiveProcessor::RtpbReceiveProcessor.Function::FunctionHandler",
                Environment = new Dictionary<string, string>()
                {
                    { "RTPB_REPORTING_BUCKET_NAME", reportingBucket.Bucket.BucketName },
                },
                MemorySize = 256,
                VpcId = infraConfig.VpcId,
                Timeout = 120,
                AllowAppClientAccess = false,
                AppRoot = AppRoot,
                SecurityGroups = securityGroups,
            }
        );

        var queue = new QueueWithDLQ(
            this,
            "RtpbReceiveQueue",
            new QueueWithDLQProps()
            {
                Fifo = false,
                MaxReceiveCount = isSandbox ? 1 : 10,
                VisibilityTimeoutSeconds = isSandbox ? 120 : 900,
                RetentionPeriodDays = 14,
            }
        );

        queue.MainQueue.GrantConsumeMessages(lambda.Role);

        // Allow the processor to write RTPB transaction objects (and use the bucket's KMS key).
        reportingBucket.Bucket.GrantPut(lambda.Role);

        Amazon.CDK.Tags.Of(reportingBucket).Add("navitus:dr", "yes");

        reportingBucket.Bucket.AddLifecycleRule(
            new LifecycleRule
            {
                Id = "RtpbReceiveLifecycleRule",
                Enabled = true,
                Transitions =
                [
                    new Transition { StorageClass = StorageClass.INTELLIGENT_TIERING, TransitionAfter = Duration.Days(30) },
                    new Transition { StorageClass = StorageClass.GLACIER_INSTANT_RETRIEVAL, TransitionAfter = Duration.Days(365) }
                ],
                NoncurrentVersionTransitions =
                [
                    new NoncurrentVersionTransition
                    {
                        StorageClass = StorageClass.GLACIER_INSTANT_RETRIEVAL,
                        TransitionAfter = Duration.Days(30),
                        NoncurrentVersionsToRetain = 10,
                    },
                    new NoncurrentVersionTransition
                    {
                        StorageClass = StorageClass.DEEP_ARCHIVE,
                        TransitionAfter = Duration.Days(365),
                        NoncurrentVersionsToRetain = 10,
                    }
                ]
            }
        );

        lambda.LambdaFunction.AddEventSource(
            new SqsEventSource(
                queue.MainQueue,
                new SqsEventSourceProps()
                {
                    BatchSize = 10,
                    ReportBatchItemFailures = true,
                    MaxBatchingWindow = Duration.Seconds(1),
                    MaxConcurrency = 50,
                }
            )
        );

        _ = new Rule(
            this,
            "RtpbReceiveEventRule",
            new RuleProps()
            {
                Enabled = true,
                EventBus = umEventBus,
                Targets =
                [
                    new SqsQueue(queue.MainQueue, new SqsQueueProps() { MessageGroupId = queue.MainQueue.Fifo ? id : null }),
                ],
                Description = "Rule to route RTPBReceiveEvent events to RtpbReceiveProcessor",
                EventPattern = new EventPattern { Source = [source], DetailType = ["RtpbReceiveEvent"] }
            }
        );
    }
}
