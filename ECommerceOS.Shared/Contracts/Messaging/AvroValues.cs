namespace ECommerceOS.Shared.Contracts.Messaging;

/// <summary>
/// Avro "timestamp-millis" fields: Apache.Avro converts between DateTime and epoch milliseconds itself,
/// so ISpecificRecord.Get must hand it a DateTime and Put receives a DateTime back.
/// </summary>
public static class AvroTimestamp
{
    public static DateTime Read(object value) => value switch
    {
        DateTime dateTime => DateTime.SpecifyKind(dateTime, DateTimeKind.Utc),
        long milliseconds => DateTimeOffset.FromUnixTimeMilliseconds(milliseconds).UtcDateTime,
        _ => throw new Avro.AvroRuntimeException($"Unexpected timestamp value of type {value.GetType().Name}")
    };

    public static DateTime? ReadNullable(object? value) => value is null ? null : Read(value);
}

/// <summary>Avro "uuid" fields: the reader produces a Guid; plain string fields produce a string.</summary>
public static class AvroUuid
{
    public static Guid Read(object value) => value switch
    {
        Guid guid => guid,
        string text => Guid.Parse(text),
        _ => throw new Avro.AvroRuntimeException($"Unexpected uuid value of type {value.GetType().Name}")
    };
}
