namespace ECommerceOS.Shared.Contracts.Messaging;

public record OutboxMessage
{
    public Guid MessageId { get; set; }
    public required string Type { get; set; }
    public required byte[] IntegrationEvent { get; set; } = [];
    public short Attempts { get; set; }
    public string? Error { get; set; }
    public DateTime? ProcessedOn { get; set; }
    /// <summary>Earliest time to retry after a failed publish; null means "as soon as possible".</summary>
    public DateTime? NextAttemptAt { get; set; }
    public DateTime CreatedAt { get; set; }
}