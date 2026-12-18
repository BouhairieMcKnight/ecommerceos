using Avro.Specific;
using Confluent.Kafka;
using Confluent.Kafka.SyncOverAsync;
using Confluent.SchemaRegistry;
using Confluent.SchemaRegistry.Serdes;
using ECommerceOS.Shared.Contracts.Messaging;
using MassTransit;
using MassTransit.Configuration;
using MassTransit.Context;
using Microsoft.Extensions.Options;

namespace ECommerceOS.Shared.Resilience;

public static class AvroEnvelopeExtensions
{
    /// <summary>
    /// Reads Avro envelopes such as <c>OrderEvent</c> and hands the event inside to the consumers. While the Schema
    /// Registry is unreachable, the message and its partition wait until it is back.
    /// </summary>
    public static void UseAvroEnvelope<TEnvelope>(
        this IKafkaTopicReceiveEndpointConfigurator<string, TEnvelope> endpoint,
        IServiceProvider services,
        Func<TEnvelope, object?> content)
        where TEnvelope : class, ISpecificRecord
    {
        var deserializer = new AvroDeserializer<TEnvelope>(services.GetRequiredService<ISchemaRegistryClient>());
        endpoint.SetValueDeserializer(deserializer.AsSyncOverAsync());
        endpoint.AddPrePipeSpecification(new AvroEnvelopeFilter<TEnvelope>(
            deserializer,
            content,
            TimeSpan.FromSeconds(services.GetRequiredService<IOptions<ConsumerRetryOptions>>().Value.OutageMaxIntervalSeconds),
            services.GetRequiredService<ILogger<AvroEnvelopeFilter<TEnvelope>>>()));
    }
}

/// <summary>
/// Decodes the message before anything else asks for it. MassTransit would decode it once, on first use, and keep
/// the error when that fails, so retrying later in the pipeline could never succeed.
/// </summary>
internal sealed class AvroEnvelopeFilter<TEnvelope>(
    IAsyncDeserializer<TEnvelope> deserializer,
    Func<TEnvelope, object?> content,
    TimeSpan maxInterval,
    ILogger<AvroEnvelopeFilter<TEnvelope>> logger)
    : IFilter<ConsumeContext>, IPipeSpecification<ConsumeContext>
    where TEnvelope : class, ISpecificRecord
{
    public async Task Send(ConsumeContext context, IPipe<ConsumeContext> next)
    {
        var envelope = await DecodeAsync(context);
        await next.Send(new AvroEnvelopeContext(context, envelope, envelope is null ? null : content(envelope)));
    }

    private async Task<TEnvelope?> DecodeAsync(ConsumeContext context)
    {
        var bytes = context.ReceiveContext.Body.GetBytes();
        if (bytes is not { Length: > 0 })
        {
            return null;
        }

        var kafka = context.GetPayload<KafkaConsumeContext>();
        // The schema id is in the first bytes of the value, so no Kafka headers are needed.
        var source = new SerializationContext(MessageComponentType.Value, kafka.Topic, new Confluent.Kafka.Headers());

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await deserializer.DeserializeAsync(bytes, false, source);
            }
            catch (Exception ex) when (IsRegistryUnreachable(ex))
            {
                var delay = WaitForDatabaseRetryPolicy.OutageDelay(attempt, maxInterval);
                logger.LogWarning(ex,
                    "Schema Registry is unreachable; {Topic} [{Partition}] waits at offset {Offset} and tries again in {Delay}",
                    kafka.Topic, kafka.Partition, kafka.Offset, delay);
                // Cancelled when the consumer stops: the message is not committed, so Kafka delivers it again.
                await Task.Delay(delay, context.CancellationToken);
            }
        }
    }

    /// <summary>
    /// The client reports failed connections and 408, 429 and 5xx answers as a plain HttpRequestException, and timeouts as
    /// a cancelled task. Any other answer, such as "schema not found", is a SchemaRegistryException: waiting does not help.
    /// </summary>
    private static bool IsRegistryUnreachable(Exception? exception)
    {
        for (; exception is not null; exception = exception.InnerException)
        {
            switch (exception)
            {
                case SchemaRegistryException: return false;
                case HttpRequestException or TaskCanceledException: return true;
            }
        }

        return false;
    }

    public void Probe(ProbeContext context) => context.CreateFilterScope("avroEnvelope");

    public void Apply(IPipeBuilder<ConsumeContext> builder) => builder.AddFilter(this);

    public IEnumerable<ValidationResult> Validate() => [];

    private sealed class AvroEnvelopeContext(ConsumeContext context, TEnvelope? envelope, object? content)
        : ConsumeContextProxy(context)
    {
        public override bool TryGetMessage<T>(out ConsumeContext<T> consumeContext)
        {
            var message = envelope as T ?? content as T;
            consumeContext = message is null ? null! : new MessageConsumeContext<T>(this, message);
            return message is not null;
        }
    }
}
