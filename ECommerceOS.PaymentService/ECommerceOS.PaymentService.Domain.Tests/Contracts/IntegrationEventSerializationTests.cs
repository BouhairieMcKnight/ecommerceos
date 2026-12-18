using System.Collections;
using Avro;
using Avro.IO;
using Avro.Specific;
using ECommerceOS.Shared.Contracts.Interfaces;
using ECommerceOS.Shared.DTOs;
using ECommerceOS.Shared.ValueObjects;
using Xunit;

namespace ECommerceOS.PaymentService.Domain.Tests.Contracts;

/// <summary>
/// Every Kafka contract must survive an Avro write/read with the same values, alone and inside its envelope
/// (PaymentEvent, OrderEvent, CatalogEvent). Guards against hand-written Get/Put drifting
/// from the schema (logical types, field positions, duplicate named types in unions).
/// </summary>
public class IntegrationEventSerializationTests
{
    private static readonly IReadOnlyList<Type> RecordTypes = typeof(CheckoutDto).Assembly.GetTypes()
        .Where(t => typeof(ISpecificRecord).IsAssignableFrom(t) && !t.IsAbstract && t.GetField("_SCHEMA") != null)
        .OrderBy(t => t.FullName)
        .ToList();

    private static bool IsEnvelope(Type type) => type.GetProperty("IntegrationEvent") != null;

    public static TheoryData<string> Events()
    {
        var data = new TheoryData<string>();
        foreach (var type in RecordTypes.Where(t => !IsEnvelope(t))) data.Add(type.FullName!);
        return data;
    }

    public static TheoryData<string, string> EnvelopeBranches()
    {
        var data = new TheoryData<string, string>();
        foreach (var envelope in RecordTypes.Where(IsEnvelope))
        {
            foreach (var branch in UnionOf(envelope).Schemas.OfType<NamedSchema>())
            {
                data.Add(envelope.FullName!, branch.Fullname);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Events))]
    public void Event_RoundTripsThroughItsOwnSchema(string typeName)
    {
        var original = (ISpecificRecord)Build(Type(typeName));

        var copy = RoundTrip(original);

        AssertSameFields(original, copy);
    }

    [Theory]
    [MemberData(nameof(EnvelopeBranches))]
    public void Envelope_RoundTripsEachUnionBranch(string envelopeName, string memberName)
    {
        var envelopeType = Type(envelopeName);
        var memberType = Type(memberName);
        var envelope = (ISpecificRecord)Build(envelopeType);
        var member = (ISpecificRecord)Build(memberType);
        envelopeType.GetProperty("IntegrationEvent")!.SetValue(envelope, member);

        var copy = RoundTrip(envelope);

        AssertSameFields(envelope, copy);
        var copiedMember = envelopeType.GetProperty("IntegrationEvent")!.GetValue(copy);
        Assert.IsType(memberType, copiedMember);
        AssertSameFields(member, (ISpecificRecord)copiedMember!);
    }

    [Fact]
    public void PaymentEnvelope_CarriesEveryEventTheOrderSagaWaitsFor()
    {
        var branches = UnionOf(Type("ECommerceOS.Shared.Contracts.Messaging.Payment.PaymentEvent"))
            .Schemas.OfType<NamedSchema>().Select(s => s.Name).ToList();

        Assert.Contains("TransactionConfirmed", branches);
        Assert.Contains("TransactionCancelled", branches);
        Assert.Contains("TransactionRefunded", branches);
    }

    private static Type Type(string fullName) => RecordTypes.Single(t => t.FullName == fullName);

    private static UnionSchema UnionOf(Type envelope) =>
        (UnionSchema)((RecordSchema)((ISpecificRecord)Activator.CreateInstance(envelope)!).Schema)["IntegrationEvent"].Schema;

    private static ISpecificRecord RoundTrip(ISpecificRecord value)
    {
        var type = value.GetType();
        using var stream = new MemoryStream();
        dynamic writer = Activator.CreateInstance(typeof(SpecificDatumWriter<>).MakeGenericType(type), value.Schema)!;
        writer.Write((dynamic)value, new BinaryEncoder(stream));
        stream.Position = 0;
        dynamic reader = Activator.CreateInstance(typeof(SpecificDatumReader<>).MakeGenericType(type), value.Schema, value.Schema)!;
        return (ISpecificRecord)reader.Read(null, new BinaryDecoder(stream));
    }

    private static void AssertSameFields(ISpecificRecord expected, ISpecificRecord actual)
    {
        foreach (var field in ((RecordSchema)expected.Schema).Fields)
        {
            var left = expected.Get(field.Pos);
            if (left is IIntegrationEvent or IList) continue; // compared separately / by element below

            Assert.True(Equals(left?.ToString(), actual.Get(field.Pos)?.ToString()),
                $"{expected.GetType().Name}.{field.Name}: {left} != {actual.Get(field.Pos)}");
        }

        foreach (var property in expected.GetType().GetProperties().Where(p => typeof(IList).IsAssignableFrom(p.PropertyType)))
        {
            var left = (IList)property.GetValue(expected)!;
            var right = (IList)property.GetValue(actual)!;
            Assert.Equal(left.Count, right.Count);
            for (var i = 0; i < left.Count; i++)
            {
                if (left[i] is ISpecificRecord record) AssertSameFields(record, (ISpecificRecord)right[i]!);
            }
        }
    }

    private static object Build(Type type)
    {
        var instance = Activator.CreateInstance(type)!;
        foreach (var property in type.GetProperties().Where(p => p.CanWrite && p.Name != "Schema"))
        {
            property.SetValue(instance, Sample(property.PropertyType, property.Name));
        }

        return instance;
    }

    private static object? Sample(Type type, string name)
    {
        var t = Nullable.GetUnderlyingType(type) ?? type;
        if (t == typeof(string)) return "sample-" + name;
        if (t == typeof(int)) return 3;
        if (t == typeof(short)) return (short)2;
        if (t == typeof(long)) return 42L;
        if (t == typeof(decimal)) return 1999m;
        if (t == typeof(bool)) return true;
        if (t == typeof(Guid)) return Guid.NewGuid();
        // Avro timestamp-millis keeps millisecond precision, so use whole seconds.
        if (t == typeof(DateTime)) return new DateTime(2026, 12, 17, 10, 30, 0, DateTimeKind.Utc);
        if (t == typeof(DateTimeOffset)) return new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero);
        if (t == typeof(Money)) return Money.Create("usd", 1999);
        if (t == typeof(Address)) return Address.Create("1 Main St,Springfield,IL,US,62701");
        if (t == typeof(IIntegrationEvent)) return null;
        if (t.IsEnum) return Enum.GetValues(t).GetValue(0);
        if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(List<>))
        {
            var list = (IList)Activator.CreateInstance(t)!;
            list.Add(Build(t.GetGenericArguments()[0]));
            return list;
        }

        var idConstructor = t.GetConstructor([typeof(Guid)]);
        if (idConstructor != null) return idConstructor.Invoke([Guid.NewGuid()]);
        if (typeof(ISpecificRecord).IsAssignableFrom(t)) return Build(t);

        throw new NotSupportedException($"No sample value for {t.Name} ({name})");
    }
}
