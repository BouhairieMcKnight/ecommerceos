using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ECommerceOS.ServiceDefaults;

/// <summary>
/// Creates the integration-event topics before the service's consumers start.
/// Locally the AppHost creates them; on Amazon MSK each service does it at startup
/// (enabled with Kafka:CreateTopics=true). "Already exists" is not an error, so every service can run it.
/// </summary>
internal sealed class KafkaTopicInitializer(
    IConfiguration configuration,
    ILogger<KafkaTopicInitializer> logger) : IHostedService
{
    private static readonly string[] DefaultTopics = ["catalog-event", "payment-event", "order-event"];

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var bootstrapServers = configuration.GetConnectionString("kafka");
        if (string.IsNullOrWhiteSpace(bootstrapServers))
        {
            return;
        }

        var topics = configuration.GetSection("Kafka:Topics").Get<string[]>() is { Length: > 0 } configured
            ? configured
            : DefaultTopics;
        var partitions = configuration.GetValue("Kafka:Partitions", 1);
        var replicationFactor = configuration.GetValue<short>("Kafka:ReplicationFactor", 1);

        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrapServers }).Build();

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await admin.CreateTopicsAsync(topics.Select(name => new TopicSpecification
                {
                    Name = name,
                    NumPartitions = partitions,
                    ReplicationFactor = replicationFactor
                }));
                logger.LogInformation("Created Kafka topics {Topics}", string.Join(", ", topics));
                return;
            }
            catch (CreateTopicsException ex) when (ex.Results.All(r =>
                           r.Error.Code is ErrorCode.NoError or ErrorCode.TopicAlreadyExists))
            {
                return;
            }
            catch (KafkaException ex) when (attempt < 5)
            {
                logger.LogWarning(ex, "Kafka not reachable yet (attempt {Attempt}); retrying", attempt);
                await Task.Delay(TimeSpan.FromSeconds(attempt * 3), cancellationToken);
            }
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
