using Avro;
using Avro.Specific;
using AvroSchemaGenerator.Attributes;
using ECommerceOS.Shared.Contracts.Interfaces;
using ECommerceOS.Shared.DTOs;
using ECommerceOS.Shared.ValueObjects;

namespace ECommerceOS.Shared.Contracts.Messaging.Payment;

public record TransactionConfirmed : ISpecificRecord, IIntegrationEvent
{
    public static readonly Schema _SCHEMA = Avro.Schema.Parse(
        """
        {
          "type": "record",
          "name": "TransactionConfirmed",
          "displayName": "Transaction Confirmed",
          "namespace": "ECommerceOS.Shared.Contracts.Messaging.Payment",
          "fields": [
            { "name": "TransactionId", "type": { "type": "string", "logicalType": "uuid" } },
            { "name": "OrderId", "type": { "type": "string", "logicalType": "uuid" } },
            { "name": "CustomerId", "type": { "type": "string", "logicalType": "uuid" } },
            { "name": "Total", "type": "string" },
            { "name": "Version", "type": "int" },
            { "name": "CreatedAt", "type": { "type": "long", "logicalType": "timestamp-millis" } }
          ]
        }
        """);
    
    public object Get(int fieldPos)
    {
        return fieldPos switch
        {
            0 => TransactionId?.Value.ToString(),
            1 => OrderId?.Value.ToString(),
            2 => CustomerId?.Value.ToString(),
            3 => Total?.ToString(),
            4 => Version,
            5 => CreatedAt,
            _ => throw new AvroRuntimeException("Bad index " + fieldPos + " in Get()")
        };
    }

    public void Put(int fieldPos, object fieldValue)
    {
        switch (fieldPos)
        {
            case 0: TransactionId = new TransactionId(AvroUuid.Read(fieldValue!)); break;
            case 1: OrderId = new OrderId(AvroUuid.Read(fieldValue!)); break;
            case 2: CustomerId = new UserId(AvroUuid.Read(fieldValue!)); break;
            case 3: Total = Money.Create((string)fieldValue); break;
            case 4: Version = (int)fieldValue; break;
            case 5: CreatedAt = AvroTimestamp.Read(fieldValue); break;
            default: throw new AvroRuntimeException("Bad index " + fieldPos + " in Put()");
        }
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public Schema Schema => _SCHEMA;
    public required TransactionId TransactionId { get; set; }
    public required OrderId OrderId { get; set; }
    public required UserId CustomerId { get; set; }
    public required Money Total { get; set; }
    public int Version { get; set; }
    [LogicalType(LogicalTypeKind.Date)]
    public DateTime CreatedAt { get; set; }
    
}