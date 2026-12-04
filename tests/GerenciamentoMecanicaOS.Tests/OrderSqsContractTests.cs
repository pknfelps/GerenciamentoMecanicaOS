using System.Text.Json;
using System.Text.Json.Nodes;
using GerenciamentoMecanicaOS.Domain;
using GerenciamentoMecanicaOS.Infrastructure.Messaging;

namespace GerenciamentoMecanicaOS.Tests;

public sealed class OrderSqsContractTests
{
    private static readonly Guid Order = Guid.Parse("21212121-2121-4121-8121-212121212121");
    private static readonly Guid Operation = Guid.Parse("31313131-3131-4131-8131-313131313131");

    [TestCase("QuoteIssued")]
    [TestCase("QuoteApproved")]
    [TestCase("ReservationReleased")]
    [TestCase("ReservationReopened")]
    [TestCase("PaymentConfirmed")]
    [TestCase("ReservationCompensated")]
    public void ReadsV1FromTheProducerAndIgnoresAdditionalFields(string type)
    {
        var input = JsonNode.Parse(Example(type))!.AsObject();
        input["future_field"] = new JsonObject { ["flag"] = true };
        var received = OrderSqsMessage.Read(input.ToJsonString());
        Assert.That(received.Envelope.MessageId, Is.EqualTo(input["message_id"]!.GetValue<Guid>()));
        Assert.That(received.Envelope.OrderId, Is.EqualTo(Order));
        Assert.That(received.Envelope.MessageType, Is.EqualTo(type));
        Assert.That(received.Envelope.SchemaVersion, Is.EqualTo(1));
        Assert.That(received.Signal.Kind.ToString(), Is.EqualTo(type));
        Assert.That(received.Signal.QuoteVersion, Is.EqualTo(2));
        if (type is "QuoteIssued" or "ReservationReleased" or "ReservationReopened" or "ReservationCompensated")
            Assert.That(received.Signal.OperationId, Is.EqualTo(Operation));
        if (type == "ReservationCompensated")
            Assert.That(received.Signal.CompensationOutcome, Is.EqualTo(ReservationCompensationOutcome.Reopened));
        if (type == "PaymentConfirmed")
            Assert.That(received.Signal.ChargeId, Is.EqualTo(Guid.Parse("41414141-4141-4141-8141-414141414141")));
        Assert.That(received.OccurredAt.HasValue, Is.EqualTo(type is "QuoteIssued" or "QuoteApproved" or "PaymentConfirmed"));
    }

    [Test]
    public void ReportsUnknownVersionBeforeReadingItsBusinessPayload()
    {
        var body = JsonNode.Parse(Example("QuoteIssued"))!.AsObject();
        body["schema_version"] = 2;
        body.Remove("operation_id");
        var error = Assert.Throws<UnsupportedSqsSchemaVersionException>(() => OrderSqsMessage.Read(body.ToJsonString()));
        Assert.That(error!.MessageType, Is.EqualTo("QuoteIssued"));
        Assert.That(error.SchemaVersion, Is.EqualTo(2));
    }

    [TestCase("message_id")]
    [TestCase("order_id")]
    [TestCase("schema_version")]
    [TestCase("operation_id")]
    public void RejectsMissingRequiredFields(string field)
    {
        var body = JsonNode.Parse(Example("QuoteIssued"))!.AsObject();
        body.Remove(field);
        Assert.Throws<JsonException>(() => OrderSqsMessage.Read(body.ToJsonString()));
    }

    [Test]
    public void RejectsDuplicateEnvelopeFieldsAndEmptyIds()
    {
        var original = Example("QuoteIssued");
        var duplicate = original.Insert(1, "\"schema_version\":2,");
        Assert.Throws<JsonException>(() => OrderSqsMessage.Read(duplicate));

        var emptyId = JsonNode.Parse(original)!.AsObject();
        emptyId["order_id"] = Guid.Empty.ToString("D");
        Assert.Throws<JsonException>(() => OrderSqsMessage.Read(emptyId.ToJsonString()));
    }

    [TestCase("2026-11-29T13:10:00")]
    [TestCase("not-a-date")]
    public void TimestampRequiresAnExplicitOffset(string timestamp)
    {
        var body = JsonNode.Parse(Example("QuoteIssued"))!.AsObject();
        body["issued_at"] = timestamp;
        Assert.Throws<JsonException>(() => OrderSqsMessage.Read(body.ToJsonString()));
    }

    [TestCase("OTHER")]
    [TestCase("reopened")]
    [TestCase(null)]
    public void RejectsMissingOrUnknownCompensationOutcome(string? outcome)
    {
        var body = JsonNode.Parse(Example("ReservationCompensated"))!.AsObject();
        body["outcome"] = outcome;
        Assert.Throws<JsonException>(() => OrderSqsMessage.Read(body.ToJsonString()));
    }

    private static string Example(string type) => type switch
    {
        "QuoteIssued" => """{"message_id":"00000007-1111-4111-8111-111111111111","message_type":"QuoteIssued","schema_version":1,"order_id":"21212121-2121-4121-8121-212121212121","operation_id":"31313131-3131-4131-8131-313131313131","quote_version":2,"issued_at":"2026-11-29T13:10:00Z"}""",
        "QuoteApproved" => """{"message_id":"00000008-1111-4111-8111-111111111111","message_type":"QuoteApproved","schema_version":1,"order_id":"21212121-2121-4121-8121-212121212121","quote_version":2,"decided_at":"2026-11-29T13:20:00Z"}""",
        "ReservationReleased" => """{"message_id":"00000004-1111-4111-8111-111111111111","message_type":"ReservationReleased","schema_version":1,"order_id":"21212121-2121-4121-8121-212121212121","quote_version":2,"lock_operation_id":"31313131-3131-4131-8131-313131313131"}""",
        "ReservationReopened" => """{"message_id":"00000005-1111-4111-8111-111111111111","message_type":"ReservationReopened","schema_version":1,"order_id":"21212121-2121-4121-8121-212121212121","quote_version":2,"lock_operation_id":"31313131-3131-4131-8131-313131313131"}""",
        "ReservationCompensated" => """{"message_id":"00000011-1111-4111-8111-111111111111","message_type":"ReservationCompensated","schema_version":1,"order_id":"21212121-2121-4121-8121-212121212121","quote_version":2,"lock_operation_id":"31313131-3131-4131-8131-313131313131","outcome":"REOPENED"}""",
        "PaymentConfirmed" => """{"message_id":"00000011-1111-4111-8111-111111111111","message_type":"PaymentConfirmed","schema_version":1,"order_id":"21212121-2121-4121-8121-212121212121","quote_version":2,"charge_id":"41414141-4141-4141-8141-414141414141","confirmed_at":"2026-11-29T14:30:00Z"}""",
        _ => throw new ArgumentOutOfRangeException(nameof(type))
    };
}
