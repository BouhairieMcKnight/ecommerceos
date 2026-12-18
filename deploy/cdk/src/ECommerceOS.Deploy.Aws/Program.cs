using Amazon.CDK;
using ECommerceOS.Deploy.Aws;

var app = new App();

string? Context(string key) => app.Node.TryGetContext(key) as string;

var settings = new DeploymentSettings
{
    EnvironmentName = Context("environmentName") ?? "prod",
    SenderEmail = Context("senderEmail")
                  ?? throw new ArgumentException(
                      "Pass the SES sender address: cdk deploy -c senderEmail=no-reply@your-domain.com"),
    CertificateArn = Context("certificateArn"),
    PublicUrl = Context("publicUrl"),
    PlatformFeePercent = Context("platformFeePercent") ?? "10",
    RepositoryRoot = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "..", ".."))
};

_ = new ECommerceOsStack(app, $"ECommerceOS-{settings.EnvironmentName}", settings, new StackProps
{
    Env = new Amazon.CDK.Environment
    {
        Account = System.Environment.GetEnvironmentVariable("CDK_DEFAULT_ACCOUNT"),
        Region = System.Environment.GetEnvironmentVariable("CDK_DEFAULT_REGION")
    },
    Description = "ECommerceOS microservices on ECS Fargate with RDS, MSK, ElastiCache, S3/CloudFront, Cognito and SES"
});

app.Synth();
