using ECommerceOS.Shared.ValueObjects;

namespace ECommerceOS.Shared.DTOs.Command;

/// <summary>A command that does its work once per key, however often it is sent. See <c>IdempotencyBehavior</c>.</summary>
public interface IIdempotentCommand
{
    public Guid IdempotentCommandId { get; init; }

    /// <summary>Who is asking. Keys are chosen by clients, so one user must never get an answer saved for another.</summary>
    public UserId? IdempotencyOwner { get; }
}
