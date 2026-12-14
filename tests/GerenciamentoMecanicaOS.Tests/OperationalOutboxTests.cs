using Amazon.SQS;
using Amazon.SQS.Model;
using Dapper;
using GerenciamentoMecanicaOS.Application;
using GerenciamentoMecanicaOS.Domain;
using GerenciamentoMecanicaOS.Infrastructure.Messaging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json;

namespace GerenciamentoMecanicaOS.Tests;

public sealed partial class OutboxPublisherTests
{
    private async Task PrepareEmailIntent(string status = "WaitingForApproval")
    {
        await SeedAsync("SendEmail");
        await using var db = await dataSource.OpenConnectionAsync();
        await db.ExecuteAsync("UPDATE order_outbox SET payload=CAST(@Payload AS jsonb) WHERE message_id=@Id", new
        {
            Id = messageId,
            Payload = JsonSerializer.Serialize(new
            {
                customer_id = Guid.NewGuid(),
                status,
                transition_id = Guid.NewGuid(),
                quote_version = 1
            })
        });
    }

    [Test]
    public async Task EmailPublicationResolvesTheOwnerOnceAndRetriesTheIdenticalPreparedMessage()
    {
        await PrepareEmailIntent();
        var attendance = new EmailAttendance();
        using var sqs = new ControlledSqsClient();
        sqs.Send = _ => Task.FromException<SendMessageResponse>(new AmazonSQSException("unavailable") { ErrorCode = "Unavailable" });
        var publisher = new OutboxPublisher(dataSource, sqs,
            new OutboxDestinations(new Dictionary<string, string> { ["SendEmail"] = "email-queue" }),
            clock, NullLogger<OutboxPublisher>.Instance, attendance);
        Assert.That(await publisher.PublishNextAsync(default), Is.True);
        var first = await ReadAsync();
        Assert.That(first.Status, Is.EqualTo("PENDING"));
        attendance.Address = "changed@example.invalid";
        sqs.Send = _ => Task.FromResult(new SendMessageResponse { MessageId = "accepted" });
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.That(await publisher.PublishNextAsync(default), Is.True);
        Assert.That((await ReadAsync()).Status, Is.EqualTo("PUBLISHED"));
        Assert.That(attendance.Calls, Is.EqualTo(1));
        Assert.That(sqs.Bodies[1], Is.EqualTo(sqs.Bodies[0]));
        using var payload = JsonDocument.Parse(sqs.Bodies[0]);
        Assert.That(payload.RootElement.GetProperty("message_id").GetGuid(), Is.EqualTo(messageId));
        Assert.That(payload.RootElement.GetProperty("email").GetProperty("type").GetString(), Is.EqualTo("budget_available"));
        Assert.That(payload.RootElement.GetProperty("email").GetProperty("toEmail").GetString(), Is.EqualTo("customer@example.invalid"));
        Assert.That(payload.RootElement.TryGetProperty("customer_id", out _), Is.False);
        Assert.That(payload.RootElement.GetProperty("email").GetProperty("textBody").GetString(), Does.Not.Contain("R$"));
    }

    [Test]
    public async Task RecipientFailureIsRetriedThenCanResumeTheOriginalIntentWithoutPublishingInvalidEmail()
    {
        await PrepareEmailIntent();
        var attendance = new EmailAttendance { Available = false };
        using var sqs = new ControlledSqsClient { Send = _ => Task.FromResult(new SendMessageResponse { MessageId = "accepted" }) };
        var publisher = new OutboxPublisher(dataSource, sqs,
            new OutboxDestinations(new Dictionary<string, string> { ["SendEmail"] = "email-queue" }),
            clock, NullLogger<OutboxPublisher>.Instance, attendance);
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            Assert.That(await publisher.PublishNextAsync(default), Is.True);
            if (attempt < 5) clock.Advance(TimeSpan.FromSeconds(1 << (attempt - 1)));
        }
        var failed = await ReadAsync();
        Assert.That((failed.Status, failed.Error), Is.EqualTo(("FAILED", "DestinatarioOperacionalIndisponivel")));
        Assert.That(sqs.Bodies, Is.Empty);
        attendance.Available = true;
        Assert.That(await OutboxPublisher.ResumeAsync(dataSource, messageId, clock, default), Is.True);
        Assert.That(await publisher.PublishNextAsync(default), Is.True);
        Assert.That((await ReadAsync()).Status, Is.EqualTo("PUBLISHED"));
        Assert.That(sqs.Bodies, Has.Count.EqualTo(1));
        using var payload = JsonDocument.Parse(sqs.Bodies.Single());
        Assert.That(payload.RootElement.GetProperty("message_id").GetGuid(), Is.EqualTo(messageId));
    }

    [TestCase("Received", "recebida")]
    [TestCase("InDiagnosis", "em diagnóstico")]
    [TestCase("WaitingForQuote", "aguardando orçamento")]
    [TestCase("WaitingForExecution", "aguardando execução")]
    [TestCase("InExecution", "em execução")]
    [TestCase("WaitingForPayment", "aguardando pagamento")]
    [TestCase("WaitingForDelivery", "aguardando entrega")]
    [TestCase("Finished", "encerrada")]
    [TestCase("Delivered", "entregue")]
    public async Task StatusNotificationDescribesTheCommittedTransition(string status, string description)
    {
        await PrepareEmailIntent(status);
        using var sqs = new ControlledSqsClient { Send = _ => Task.FromResult(new SendMessageResponse { MessageId = "accepted" }) };
        Assert.That(await Publisher(sqs, messageType: "SendEmail").PublishNextAsync(default), Is.True);
        using var payload = JsonDocument.Parse(sqs.Bodies.Single());
        var email = payload.RootElement.GetProperty("email");
        Assert.That(email.GetProperty("type").GetString(), Is.EqualTo("status_changed"));
        Assert.That(email.GetProperty("textBody").GetString(), Does.EndWith($"status: {description}."));
    }

    [TestCase("Customer\r\nBcc: injected@example.invalid", "customer@example.invalid")]
    [TestCase("Customer\u2028Injected", "customer@example.invalid")]
    [TestCase(" ", "customer@example.invalid")]
    [TestCase("Customer", "invalid-address")]
    [TestCase("Customer", "Alias <customer@example.invalid>")]
    [TestCase("Customer", "customer@example.invalid\r\nBcc: injected@example.invalid")]
    public async Task InvalidContactNeverReachesTheQueue(string name, string address)
    {
        await PrepareEmailIntent();
        using var sqs = new ControlledSqsClient();
        var publisher = new OutboxPublisher(dataSource, sqs,
            new OutboxDestinations(new Dictionary<string, string> { ["SendEmail"] = "email-queue" }),
            clock, NullLogger<OutboxPublisher>.Instance, new EmailAttendance { Name = name, Address = address });
        Assert.That(await publisher.PublishNextAsync(default), Is.True);
        Assert.That(sqs.Bodies, Is.Empty);
        var row = await ReadAsync();
        Assert.That((row.Status, row.Error), Is.EqualTo(("PENDING", "DestinatarioOperacionalIndisponivel")));
        Assert.That(row.Payload, Does.Not.Contain("toEmail"));
    }

    private sealed class EmailAttendance : IAttendance
    {
        public int Calls { get; private set; }
        public bool Available { get; set; } = true;
        public string Address { get; set; } = "customer@example.invalid";
        public string Name { get; set; } = "Customer";
        public Task<CustomerReference?> GetCustomerAsync(Guid id, CancellationToken token)
        {
            Calls++;
            if (!Available) throw new OrderFailure(OrderFailureKind.Unavailable, "Contact lookup unavailable");
            return Task.FromResult<CustomerReference?>(new(id, "test-document", "Active", Name, Address));
        }
        public Task<VehicleReference?> GetVehicleAsync(Guid id, CancellationToken token) => throw new NotSupportedException();
    }
}
