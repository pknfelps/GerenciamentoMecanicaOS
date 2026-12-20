using GerenciamentoMecanica.OutboxTesting;
using GerenciamentoMecanica.Observability;
using Amazon.Runtime;
using Amazon.Runtime.CredentialManagement;
using Amazon.SQS;
using Amazon.SQS.Model;
using Dapper;
using GerenciamentoMecanicaOS.Infrastructure.Messaging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Testcontainers.PostgreSql;

using GerenciamentoMecanica.SignalTesting;
namespace GerenciamentoMecanicaOS.Tests;

[NonParallelizable]
public sealed partial class OutboxPublisherTests
{
    private readonly PostgreSqlContainer postgres = new PostgreSqlBuilder("postgres:16.15")
        .WithDatabase("outbox_tests").Build();
    private NpgsqlDataSource dataSource = null!;
    private readonly PublisherClock clock = new();
    private Guid messageId;
    private const string MessageType = "GenerateQuote";

    [OneTimeSetUp]
    public async Task Initialize()
    {
        await postgres.StartAsync();
        var initializer = postgres.GetConnectionString();
        await using var connection = new NpgsqlConnection(initializer);
        await connection.ExecuteAsync(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Init.sql")));
        await connection.ExecuteAsync("CREATE ROLE mecanica_os_app NOLOGIN;");
        await connection.ExecuteAsync(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "GrantApplicationAccess.sql")));
        var app = new NpgsqlConnectionStringBuilder(initializer) { Options = "-c role=mecanica_os_app" };
        dataSource = NpgsqlDataSource.Create(app.ConnectionString);
    }

    [OneTimeTearDown]
    public async Task DisposeAsync()
    {
        if (dataSource is not null)
            await dataSource.DisposeAsync();
        await postgres.DisposeAsync();
    }

    private async Task SeedAsync(string messageType = MessageType)
    {
        messageId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        var fields = new Dictionary<string, object>
        {
            ["message_id"] = messageId,
            ["message_type"] = messageType,
            ["schema_version"] = 1,
            ["order_id"] = orderId,
            ["quote_version"] = 1
        };
        if (messageType == "RepairCompleted")
        {
            fields["lock_operation_id"] = Guid.NewGuid();
            fields["completed_at"] = DateTimeOffset.UtcNow;
        }
        else
            fields["operation_id"] = Guid.NewGuid();
        var payload = JsonSerializer.Serialize(fields);
        await using var connection = new NpgsqlConnection(postgres.GetConnectionString());
        await connection.ExecuteAsync("""
            DELETE FROM order_outbox;
            INSERT INTO orders (id, customer_id, vehicle_id, status, reservation_confirmed, quote_version)
                VALUES (@OrderId, @CustomerId, @VehicleId, 'Received', false, 0);
            INSERT INTO order_outbox (message_id, order_id, message_type, created_at, trace_parent, payload)
                VALUES (@Id, @OrderId, @Type, CURRENT_TIMESTAMP, @TraceParent, CAST(@Payload AS jsonb));
            """, new { Id = messageId, OrderId = orderId, Type = messageType, Payload = payload, TraceParent = OutboxTelemetry.Capture(), CustomerId = Guid.NewGuid(), VehicleId = Guid.NewGuid() });
        clock.Set(DateTimeOffset.UtcNow.AddSeconds(1));
    }

    [Test]
    public async Task EmptyBrokerConfirmationRetriesFiveTimesAndCanResumeTheSameMessage()
    {
        using var signals = new SignalRecording();
        await SeedAsync();
        using var sqs = new ControlledSqsClient();
        var publisher = Publisher(sqs);
        var original = await ReadAsync();
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            Assert.That(await publisher.PublishNextAsync(default), Is.True);
            var row = await ReadAsync();
            Assert.That((row.Status, row.Attempts, row.Error), Is.EqualTo(
                (attempt == 5 ? "FAILED" : "PENDING", attempt, "SqsSemConfirmacao")));
            Assert.That(row.PublishedAt, Is.Null);
            Assert.That(await publisher.PublishNextAsync(default), Is.False);
            if (attempt < 5)
            {
                var wait = TimeSpan.FromSeconds(Math.Pow(2, attempt - 1));
                Assert.That(row.NextAttemptAt - clock.GetUtcNow().UtcDateTime, Is.EqualTo(wait).Within(TimeSpan.FromMilliseconds(1)));
                clock.Advance(wait);
            }
        }

        Assert.That(signals.Count(OperationSignals.TerminalFailures, "outbox.publish"), Is.EqualTo(1));
        Assert.That(signals.Count(OperationSignals.Events, "outbox.publish", "retry_scheduled"), Is.EqualTo(4));
        signals.Evidence("outbox-exhausted-once");
        Assert.That(await OutboxPublisher.ResumeAsync(dataSource, messageId, clock, default), Is.True);
        var resumed = await ReadAsync();
        Assert.That((resumed.Status, resumed.Attempts, resumed.Error, resumed.Payload),
            Is.EqualTo(("PENDING", 0, (string?)null, original.Payload)));
        Assert.That(await OutboxPublisher.ResumeAsync(dataSource, messageId, clock, default), Is.False);
        sqs.Send = _ => Task.FromResult(new SendMessageResponse { MessageId = "acknowledged" });
        Assert.That(await publisher.PublishNextAsync(default), Is.True);
        var completed = await ReadAsync();
        Assert.That(completed.Status, Is.EqualTo("PUBLISHED"));
        Assert.That(completed.PublishedAt, Is.Not.Null);
        Assert.That(sqs.Bodies, Has.Count.EqualTo(6).And.All.EqualTo(original.Payload));
    }

    [Test]
    public async Task SecondPublisherSkipsTheLockedRecordAndTheFirstWaitsForConfirmation()
    {
        await SeedAsync();
        using var sqs = new ControlledSqsClient();
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acknowledgement = new TaskCompletionSource<SendMessageResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        sqs.Send = async cancellationToken =>
        {
            sent.SetResult();
            return await acknowledgement.Task.WaitAsync(cancellationToken);
        };

        var first = Publisher(sqs).PublishNextAsync(default);
        try
        {
            await sent.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That((await ReadAsync()).Status, Is.EqualTo("PENDING"));
            Assert.That(await Publisher(sqs).PublishNextAsync(default).WaitAsync(TimeSpan.FromSeconds(5)), Is.False);
            Assert.That(sqs.Bodies, Has.Count.EqualTo(1));
        }
        finally
        {
            acknowledgement.TrySetResult(new SendMessageResponse { MessageId = "acknowledged" });
            await first;
        }
        Assert.That((await ReadAsync()).Status, Is.EqualTo("PUBLISHED"));
    }

    [TestCase("GenerateQuote", "pagamento")]
    [TestCase("RepairCompleted", "catalogo-estoque")]
    [TestCase("SendEmail", "email")]
    [Category("AwsEmulator")]
    public async Task MissingLocalDestinationRetriesTheSameMessageAndPublishesToSqs(string messageType, string consumer)
    {
        var manifestFile = Environment.GetEnvironmentVariable("SAGA_SQS_TEST_MANIFEST");
        if (string.IsNullOrWhiteSpace(manifestFile))
            Assert.Ignore("Defina SAGA_SQS_TEST_MANIFEST com o perfil local da Saga.");

        using var data = JsonDocument.Parse(await File.ReadAllTextAsync(manifestFile!));
        var profile = data.RootElement;
        var endpoint = new Uri(profile.GetProperty("endpoint").GetString()!);
        Assert.That(endpoint.GetLeftPart(UriPartial.Authority), Is.EqualTo("https://127.0.0.1:9297"));
        var credentials = new CredentialProfileStoreChain(profile.GetProperty("credentials_file").GetString());
        Assert.That(credentials.TryGetAWSCredentials("default", out var localCredentials), Is.True);

        using var ca = X509CertificateLoader.LoadCertificateFromFile(profile.GetProperty("ca_bundle").GetString()!);
        using var sqs = new AmazonSQSClient(localCredentials, new AmazonSQSConfig
        {
            ServiceURL = endpoint.AbsoluteUri,
            AuthenticationRegion = profile.GetProperty("region").GetString(),
            MaxErrorRetry = 0,
            HttpClientFactory = new LoopbackCertificateFactory(ca)
        });
        if (messageType == "SendEmail")
            await PrepareEmailIntent();
        else
            await SeedAsync(messageType);
        var queueUrl = profile.GetProperty("routes").GetProperty(messageType).GetString()!;
        Assert.That(queueUrl, Is.EqualTo(profile.GetProperty("queues").GetProperty(consumer).GetProperty("queue_url").GetString()));
        var queue = new Uri(queueUrl);
        Assert.That(queue.GetLeftPart(UriPartial.Authority), Is.EqualTo(endpoint.GetLeftPart(UriPartial.Authority)));
        Assert.That(queue.AbsolutePath, Does.StartWith("/000000000000/"));
        var original = await ReadAsync();

        Assert.That(await Publisher(sqs, "mecanica-local-missing-" + Guid.NewGuid().ToString("N"), messageType)
            .PublishNextAsync(default), Is.True);
        var failure = await ReadAsync();
        var expectedPayload = messageType == "SendEmail" ? failure.Payload : original.Payload;
        Assert.That((failure.Status, failure.Attempts, failure.PublishedAt, failure.Payload),
            Is.EqualTo(("PENDING", 1, (DateTime?)null, expectedPayload)));
        Assert.That(failure.Error, Is.Not.Null.And.Not.Empty);

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.That(await Publisher(sqs, queue.Segments[^1], messageType).PublishNextAsync(default), Is.True);
        var published = await ReadAsync();
        Assert.That((published.Status, published.Attempts, published.Payload), Is.EqualTo(("PUBLISHED", 2, expectedPayload)));
        Assert.That(published.PublishedAt, Is.Not.Null);
        var delivered = await sqs.ReceiveMessageAsync(new ReceiveMessageRequest
        {
            QueueUrl = queueUrl, MaxNumberOfMessages = 1, WaitTimeSeconds = 2, MessageAttributeNames = ["All"]
        });
        var body = delivered.Messages.Single();
        Assert.That(body.MessageAttributes.Keys, Is.EquivalentTo(new[] { "traceparent" }));
        Assert.That(body.MessageAttributes["traceparent"].DataType, Is.EqualTo("String"));
        Assert.That(body.MessageAttributes["traceparent"].StringValue, Is.EqualTo(original.TraceParent));
        Assert.That(failure.TraceParent, Is.EqualTo(original.TraceParent));
        Assert.That(published.TraceParent, Is.EqualTo(original.TraceParent));
        TraceEvidence.Write("sqs-" + messageType, new { kind = "observed-local-sqs-receive", message_type = messageType,
            message_id = messageId, traceparent = body.MessageAttributes["traceparent"].StringValue, data_type = body.MessageAttributes["traceparent"].DataType,
            failed_attempt_preserved_context = failure.TraceParent == original.TraceParent, attempts = published.Attempts });
        using var decoded = JsonDocument.Parse(body.Body);
        Assert.That(decoded.RootElement.GetProperty("message_id").GetGuid(), Is.EqualTo(messageId));
        Assert.That(decoded.RootElement.GetProperty("message_type").GetString(), Is.EqualTo(messageType));
        Assert.That(body.Body, Is.EqualTo(expectedPayload));
        await sqs.DeleteMessageAsync(queueUrl, body.ReceiptHandle);
    }

    private OutboxPublisher Publisher(IAmazonSQS client, string queue = "test-queue", string messageType = MessageType) =>
        new(dataSource, client, new OutboxDestinations(new Dictionary<string, string> { [messageType] = queue }),
            clock, NullLogger<OutboxPublisher>.Instance, messageType == "SendEmail" ? new EmailAttendance() : null);

    private async Task<PublicationRow> ReadAsync()
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        return await connection.QuerySingleAsync<PublicationRow>("""
            SELECT status, attempt_count AS "Attempts", next_attempt_at AS "NextAttemptAt",
                published_at AS "PublishedAt", last_error AS "Error", payload::text AS "Payload", trace_parent AS "TraceParent"
            FROM order_outbox WHERE message_id = @Id
            """, new { Id = messageId });
    }

    private sealed record PublicationRow(string Status, int Attempts, DateTime NextAttemptAt, DateTime? PublishedAt,
        string? Error, string Payload, string TraceParent);

    private sealed class PublisherClock : TimeProvider
    {
        private DateTimeOffset now;
        public override DateTimeOffset GetUtcNow() => now;
        public void Set(DateTimeOffset value) => now = value;
        public void Advance(TimeSpan interval) => now += interval;
    }

    private sealed class ControlledSqsClient() : AmazonSQSClient(new BasicAWSCredentials("local", "local"),
        new AmazonSQSConfig { ServiceURL = "https://127.0.0.1:1", AuthenticationRegion = "us-east-1" })
    {
        public List<string> Bodies { get; } = [];
        public List<string> TraceParents { get; } = [];
        public Func<CancellationToken, Task<SendMessageResponse>> Send { get; set; } =
            _ => Task.FromResult(new SendMessageResponse());

        public override Task<GetQueueUrlResponse> GetQueueUrlAsync(GetQueueUrlRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new GetQueueUrlResponse { QueueUrl = Config.ServiceURL + "/" + request.QueueName });

        public override Task<SendMessageResponse> SendMessageAsync(SendMessageRequest request, CancellationToken cancellationToken)
        {
            Bodies.Add(request.MessageBody);
            Assert.That(request.MessageAttributes.Keys, Is.EquivalentTo(new[] { "traceparent" }));
            Assert.That(request.MessageAttributes["traceparent"].DataType, Is.EqualTo("String"));
            TraceParents.Add(request.MessageAttributes["traceparent"].StringValue);
            return Send(cancellationToken);
        }
    }

    private sealed class LoopbackCertificateFactory(X509Certificate2 root) : HttpClientFactory
    {
        public override HttpClient CreateHttpClient(IClientConfig clientConfig) => new(new HttpClientHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            ServerCertificateCustomValidationCallback = (request, certificate, _, errors) =>
            {
                if (request.RequestUri is not { Scheme: "https", Host: "127.0.0.1" } || certificate is null ||
                    (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != SslPolicyErrors.None)
                    return false;

                using var chain = new X509Chain();
                chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                chain.ChainPolicy.CustomTrustStore.Add(root);
                chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                chain.ChainPolicy.ApplicationPolicy.Add(new("1.3.6.1.5.5.7.3.1"));
                return chain.Build(certificate);
            }
        });
    }
}
