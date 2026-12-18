// -----------------------------------------------------------------------------
// This file was adapted from 'Implementing the Outbox Pattern',
// part of Milan Jovanović's Blog.
//
//   Author:  Milan Jovanović, aka "m-jovanovic",
//   Source:  https://milanjovanovic.tech/blog/implementing-the-outbox-pattern
//
// -----------------------------------------------------------------------------

using System.Collections.Concurrent;
using Confluent.Kafka;
using Confluent.Kafka.SyncOverAsync;
using Dapper;
using ECommerceOS.Shared.Contracts.Interfaces;
using ECommerceOS.Shared.Contracts.Messaging;
using ECommerceOS.Shared.Contracts.Messaging.Payment;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Quartz;

namespace ECommerceOS.PaymentService.Infrastructure.Background;

/// <summary>
/// Publishes outbox messages to Kafka. A message that fails waits exponentially longer before its next
/// attempt (see <see cref="OutboxRetryPolicy"/>) and is left for manual handling after the last attempt.
/// </summary>
public class OutBoxPublisher(
    ILogger<OutBoxPublisher> logger,
    NpgsqlDataSource dataSource,
    IProducer<string, PaymentEvent> producer,
    IAsyncDeserializer<IIntegrationEvent> deserializer,
    IOptions<OutboxRetryOptions> retryOptions)
    : IJob
{
    private const int BatchSize = 20;
    private const string Topic = "payment-event";
    private readonly SerializationContext _context = new();
    private readonly OutboxRetryPolicy _retryPolicy = new(retryOptions.Value);

    public async Task Execute(IJobExecutionContext context)
    {
        await using var connection = await dataSource.OpenConnectionAsync(context.CancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(context.CancellationToken);

        var messages = (await connection.QueryAsync<OutboxMessage>(
                OutboxRetryPolicy.SelectDueSql,
                new { Now = DateTime.UtcNow, _retryPolicy.Options.MaxAttempts, BatchSize },
                transaction))
            .AsList();

        if (messages.Count == 0)
        {
            await transaction.CommitAsync(context.CancellationToken);
            return;
        }

        var updateQueue = new ConcurrentQueue<OutboxUpdate>();
        var publishTasks = messages.Select(async outbox =>
        {
            var attempts = (short)(outbox.Attempts + 1);
            try
            {
                var envelope = new PaymentEvent
                {
                    MessageId = outbox.MessageId,
                    Type = outbox.Type,
                    Attempts = outbox.Attempts,
                    CreatedAt = outbox.CreatedAt,
                    IntegrationEvent = await deserializer.DeserializeAsync(outbox.IntegrationEvent, false, _context)
                };

                await producer.ProduceAsync(Topic, new Message<string, PaymentEvent>
                {
                    Key = Topic,
                    Value = envelope
                }, context.CancellationToken);

                logger.LogInformation("Outbox message {MessageId} ({Type}) published", outbox.MessageId, outbox.Type);

                updateQueue.Enqueue(new OutboxUpdate(outbox.MessageId, attempts, DateTime.UtcNow, null, null));
            }
            catch (Exception ex)
            {
                updateQueue.Enqueue(Failure(outbox, attempts, ex));
            }
        });

        await Task.WhenAll(publishTasks);

        if (!updateQueue.IsEmpty)
        {
            await connection.ExecuteAsync(OutboxRetryPolicy.RecordResultSql, updateQueue.ToList(), transaction);
        }

        await transaction.CommitAsync(context.CancellationToken);
    }

    private OutboxUpdate Failure(OutboxMessage outbox, short attempts, Exception exception)
    {
        if (_retryPolicy.IsExhausted(attempts))
        {
            logger.LogError(exception,
                "Outbox message {MessageId} ({Type}) failed {Attempts} times and will not be retried automatically; " +
                "reset its attempts to publish it again",
                outbox.MessageId, outbox.Type, attempts);
            return new OutboxUpdate(outbox.MessageId, attempts, null, exception.Message, null);
        }

        var nextAttemptAt = _retryPolicy.NextAttemptAt(DateTime.UtcNow, attempts);
        logger.LogWarning(exception,
            "Outbox message {MessageId} ({Type}) failed on attempt {Attempts}; retrying at {NextAttemptAt:O}",
            outbox.MessageId, outbox.Type, attempts, nextAttemptAt);
        return new OutboxUpdate(outbox.MessageId, attempts, null, exception.Message, nextAttemptAt);
    }

    private sealed record OutboxUpdate(
        Guid Id,
        short Attempts,
        DateTime? ProcessedOn,
        string? Error,
        DateTime? NextAttemptAt);
}
